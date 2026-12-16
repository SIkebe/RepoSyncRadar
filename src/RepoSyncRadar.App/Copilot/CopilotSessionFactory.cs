using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RepoSyncRadar.App.Auth;
using RepoSyncRadar.App.Copilot.Audit;
using RepoSyncRadar.App.Copilot.Tools;
using RepoSyncRadar.Core.Auth;
using RepoSyncRadar.Core.Options;

namespace RepoSyncRadar.App.Copilot;

/// <summary>
/// Production <see cref="ICopilotSessionFactory"/> backed by <see cref="CopilotClient"/>.
/// The client is created lazily on first use so that tests / DI graph validation never
/// initialize the Copilot runtime. The GitHub user token comes from
/// <see cref="IGitHubAccessTokenProvider"/> (env override → cached → DPAPI store →
/// OAuth Device Flow) and we set <c>UseLoggedInUser = false</c> so the runtime
/// never falls back to a different account signed in on the machine.
/// </summary>
public sealed partial class CopilotSessionFactory : ICopilotSessionFactory
{
    internal const string DefaultFallbackModel = "gpt-5-mini";

    private static readonly string[] _preferredFallbackModels =
    [
        "gpt-6.2-astra",
        "gpt-6.2-sol",
        "gpt-5.3-codex",
        DefaultFallbackModel,
        "gpt-5.5",
        "gpt-5.4-mini",
        "claude-sonnet-4.6",
        "claude-haiku-4.5",
    ];

    private static readonly HashSet<string> _retiringFallbackModels = new(StringComparer.OrdinalIgnoreCase)
    {
        "gpt-4.1",
        "gpt-5",
        "gpt-5.2",
        "gpt-5.2-codex",
    };

    private readonly IOptions<CopilotOptions> _options;
    private readonly RadarPermissionPolicy _permissionPolicy;
    private readonly IGitHubAccessTokenProvider _tokenProvider;
    private readonly ToolAuditHook? _auditHook;
    private readonly RadarTools _radarTools;
    private readonly RadarWriteTools _radarWriteTools;
    private readonly ICopilotUsageTracker? _usageTracker;
    private readonly ICopilotModelFallbackTracker? _modelFallbackTracker;
    private readonly IAppVersionProvider _appVersionProvider;
    private readonly ILogger<CopilotSessionFactory> _logger;
    private readonly SemaphoreSlim _clientGate = new(1, 1);
    private CopilotClient? _client;
    private string? _modelOverride;
    private bool _disposed;

    public CopilotSessionFactory(
        IOptions<CopilotOptions> options,
        RadarPermissionPolicy permissionPolicy,
        IGitHubAccessTokenProvider tokenProvider,
        ILogger<CopilotSessionFactory> logger,
        RadarTools radarTools,
        RadarWriteTools radarWriteTools,
        IAppVersionProvider appVersionProvider,
        ICopilotUsageTracker? usageTracker = null,
        ToolAuditHook? auditHook = null,
        ICopilotModelFallbackTracker? modelFallbackTracker = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(permissionPolicy);
        ArgumentNullException.ThrowIfNull(tokenProvider);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(radarTools);
        ArgumentNullException.ThrowIfNull(radarWriteTools);
        ArgumentNullException.ThrowIfNull(appVersionProvider);

        _options = options;
        _permissionPolicy = permissionPolicy;
        _tokenProvider = tokenProvider;
        _logger = logger;
        _radarTools = radarTools;
        _radarWriteTools = radarWriteTools;
        _appVersionProvider = appVersionProvider;
        _usageTracker = usageTracker;
        _auditHook = auditHook;
        _modelFallbackTracker = modelFallbackTracker;
    }

    public async Task<ICopilotSession> CreateSessionAsync(
        SessionPurpose purpose,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var client = await GetOrCreateClientAsync(cancellationToken).ConfigureAwait(false);
        var configuredModel = NormalizeModel(_options.Value.DefaultModel);
        var model = _modelOverride ?? configuredModel;
        var config = SessionConfigBuilder.Build(
            purpose,
            _options,
            _permissionPolicy.HandleAsync,
            _auditHook,
            CreateToolsFor(purpose));
        if (_modelOverride is null)
        {
            config.Model = model;
        }
        else
        {
            ConfigureFallbackModel(config, model);
        }

        CopilotSession session;
        try
        {
            session = await client.CreateSessionAsync(config, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsModelUnavailableException(ex) && _modelOverride is null)
        {
            var fallbackModel = await ResolveFallbackModelAsync(client, configuredModel, cancellationToken).ConfigureAwait(false);
            if (fallbackModel is null)
            {
                throw;
            }

            LogRetryingWithFallbackModel(_logger, ex, model, fallbackModel);
            ActivateFallbackModel(config, purpose, configuredModel, fallbackModel);
            session = await client.CreateSessionAsync(config, cancellationToken).ConfigureAwait(false);
        }

#pragma warning disable MCPSDK001 // Verify the experimental startup permission result before exposing the session.
        try
        {
            ValidatePermissionMode(session.PermissionModeResult);
            await ConfigureManualShellPermissionsAsync(session, cancellationToken).ConfigureAwait(false);
            var permissions = await session.Rpc.Permissions.GetAllowAllAsync(cancellationToken).ConfigureAwait(false);
            ValidateNoBlanketToolApproval(permissions.ApproveAllTools);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
#pragma warning restore MCPSDK001

        return new SdkCopilotSession(session, purpose, _logger, _usageTracker);
    }

#pragma warning disable MCPSDK001 // Validate the public experimental startup permission contract.
    internal static async Task ConfigureManualShellPermissionsAsync(
        CopilotSession session, CancellationToken cancellationToken)
    {
        var result = await session.Rpc.Permissions.ConfigureAsync(
            approveReadOnlyShellPermissionRequests: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException("Copilot did not confirm that read-only shell delegation is disabled.");
        }
    }

    internal static void ValidatePermissionMode(PermissionsSetModeResult? result)
    {
        if (result is not { Success: true } || result.Mode != PermissionMode.Manual)
        {
            throw new InvalidOperationException("Copilot did not confirm manual permission mode for the session.");
        }
    }

    internal static void ValidateNoBlanketToolApproval(bool? approveAllTools)
    {
        if (approveAllTools is not false)
        {
            throw new InvalidOperationException("Copilot did not confirm that blanket tool approval is disabled for the session.");
        }
    }
#pragma warning restore MCPSDK001

    /// <summary>
    /// Switches this process to <paramref name="fallbackModel"/> for the current and all
    /// later sessions, and publishes the switch so the UI can warn the user.
    /// </summary>
    internal void ActivateFallbackModel(
        CreateSessionOptions config,
        SessionPurpose purpose,
        string configuredModel,
        string fallbackModel)
    {
        _modelOverride = fallbackModel;
        ConfigureFallbackModel(config, fallbackModel);
        _modelFallbackTracker?.RecordFallback(purpose, configuredModel, fallbackModel);
    }

    internal static void ConfigureFallbackModel(CreateSessionOptions config, string fallbackModel)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(fallbackModel);

        config.Model = fallbackModel;
        config.Inference.ReasoningEffort = null;
    }

    internal static string? ResolveFallbackModel(string? configuredModel, IReadOnlyList<string> availableModelIds)
    {
        var requested = NormalizeModel(configuredModel);
        if (availableModelIds.Count == 0)
        {
            return string.Equals(requested, DefaultFallbackModel, StringComparison.OrdinalIgnoreCase)
                ? null
                : DefaultFallbackModel;
        }

        var available = new HashSet<string>(availableModelIds, StringComparer.OrdinalIgnoreCase);
        foreach (var fallback in _preferredFallbackModels)
        {
            if (!string.Equals(fallback, requested, StringComparison.OrdinalIgnoreCase)
                && available.Contains(fallback))
            {
                return fallback;
            }
        }

        var nonRetiringFallback = availableModelIds.FirstOrDefault(id =>
            !string.Equals(id, requested, StringComparison.OrdinalIgnoreCase)
            && !_retiringFallbackModels.Contains(id));
        if (nonRetiringFallback is not null)
        {
            return nonRetiringFallback;
        }

        return availableModelIds.FirstOrDefault(id =>
            !string.Equals(id, requested, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<string?> ResolveFallbackModelAsync(
        CopilotClient client,
        string configuredModel,
        CancellationToken cancellationToken)
    {
        try
        {
            var models = await client.ListModelsAsync(cancellationToken).ConfigureAwait(false);
            var availableModelIds = SelectFallbackCandidateIds(models);
            if (models.Count > 0 && availableModelIds.Count == 0)
            {
                // The catalog answered but every model is policy-disabled or cannot call radar tools.
                return null;
            }

            return ResolveFallbackModel(configuredModel, availableModelIds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var fallback = ResolveFallbackModel(configuredModel, []);
            LogModelCatalogUnavailable(_logger, ex, configuredModel, fallback ?? "<none>");
            return fallback;
        }
    }

    /// <summary>
    /// Keeps catalog models that every radar session can use: not disabled by policy,
    /// not reported as unable to call tools, and without service-reported issues.
    /// Unreported capabilities stay eligible because older catalogs omit them.
    /// </summary>
    internal static List<string> SelectFallbackCandidateIds(IEnumerable<Model> models)
    {
        ArgumentNullException.ThrowIfNull(models);

        return models
            .Where(static model => !string.IsNullOrWhiteSpace(model.Id)
                && model.Policy?.State != ModelPolicyState.Disabled
                && model.Capabilities.Supports?.ToolCalls is not false
                && model.Issues is not { Count: > 0 })
            .Select(static model => model.Id)
            .ToList();
    }

    private static string NormalizeModel(string? model)
    {
        return string.IsNullOrWhiteSpace(model)
            ? DefaultFallbackModel
            : model.Trim();
    }

    private static bool IsModelUnavailableException(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current.Message.Contains("Model", StringComparison.OrdinalIgnoreCase)
                && current.Message.Contains("not available", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private List<AIFunction> CreateToolsFor(SessionPurpose purpose)
    {
        return SelectToolsForPurpose(
            purpose,
            _radarTools.CreateAll(),
            _radarWriteTools.CreateAll());
    }

    internal static List<AIFunction> SelectToolsForPurpose(
        SessionPurpose purpose,
        IReadOnlyList<AIFunction> readOnlyTools,
        IReadOnlyList<AIFunction> writeTools)
    {
        ArgumentNullException.ThrowIfNull(readOnlyTools);
        ArgumentNullException.ThrowIfNull(writeTools);

        return purpose switch
        {
            SessionPurpose.Adoption => [.. readOnlyTools],
            SessionPurpose.Triage or SessionPurpose.Maintenance => [.. readOnlyTools, .. writeTools],
            _ => [],
        };
    }

    /// <summary>
    /// Lightweight liveness probe against the Copilot runtime, allowing startup
    /// to report a missing runtime before the first session is created.
    /// </summary>
    public async Task EnsureReadyAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var client = await GetOrCreateClientAsync(cancellationToken).ConfigureAwait(false);
        await client.PingAsync("startup", cancellationToken).ConfigureAwait(false);
    }

    private async Task<CopilotClient> GetOrCreateClientAsync(CancellationToken cancellationToken)
    {
        if (_client is not null)
        {
            return _client;
        }

        await _clientGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_client is not null)
            {
                return _client;
            }

            var copilot = _options.Value;
            var token = await _tokenProvider.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
            var clientOptions = BuildClientOptions(
                copilot,
                _logger,
                token,
                _appVersionProvider.DisplayVersion);
            LogForwardingToken(_logger);

            _client = new CopilotClient(clientOptions);
            return _client;
        }
        finally
        {
            _clientGate.Release();
        }
    }

    internal static CopilotClientOptions BuildClientOptions(
        CopilotOptions copilot,
        ILogger logger,
        string token,
        string applicationVersion)
    {
        ArgumentNullException.ThrowIfNull(copilot);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationVersion);

#pragma warning disable MCPSDK001 // The in-process runtime is an experimental SDK transport.
        var clientOptions = new CopilotClientOptions
        {
            // CodingAgent preserves the v1 runtime defaults; Empty changes persistence and auth.
            Mode = CopilotClientMode.CodingAgent,
            Runtime = RuntimeConnection.ForInProcess(
                string.IsNullOrWhiteSpace(copilot.CopilotHome) ? null : copilot.CopilotHome.Trim(),
                copilot.SessionIdleTimeoutSeconds is > 0 ? copilot.SessionIdleTimeoutSeconds : null),
            ClientInfo = new CopilotClientInfo
            {
                ApplicationName = "RepoSyncRadar",
                ApplicationVersion = applicationVersion,
            },
        };
#pragma warning restore MCPSDK001

        clientOptions.Observability.Logger = logger;
        clientOptions.Observability.LogLevel = string.IsNullOrWhiteSpace(copilot.LogLevel)
            ? CopilotLogLevel.Info
            : new CopilotLogLevel(copilot.LogLevel.Trim());
        clientOptions.GitHub.Token = token;
        // Force the SDK to use the token we hand it instead of falling back to
        // the account already signed in on the machine.
        clientOptions.GitHub.UseLoggedInUser = false;

        return clientOptions;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_client is not null)
        {
            await _client.DisposeAsync().ConfigureAwait(false);
            _client = null;
        }

        _clientGate.Dispose();
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Debug,
        Message = "Forwarding GitHub user token to Copilot runtime.")]
    private static partial void LogForwardingToken(ILogger logger);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning,
        Message = "Could not list Copilot models after {ConfiguredModel} failed; fallback candidate is {FallbackModel}.")]
    private static partial void LogModelCatalogUnavailable(
        ILogger logger,
        Exception ex,
        string configuredModel,
        string fallbackModel);

    [LoggerMessage(EventId = 4, Level = LogLevel.Warning,
        Message = "Copilot model {Model} failed during session creation; retrying with {FallbackModel}.")]
    private static partial void LogRetryingWithFallbackModel(
        ILogger logger,
        Exception ex,
        string model,
        string fallbackModel);
}
