using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RepoSyncRadar.App.Copilot;
using RepoSyncRadar.Core.Options;
using Xunit;

namespace RepoSyncRadar.App.Tests.Copilot;

public sealed class CopilotInProcessRuntimeTests
{
    private static readonly string[] HookCommandArgs = ["/d", "/c", "echo invoked > hook-invoked.txt"];

    [Fact]
    public void Native_Library_Matches_The_Bundled_Runtime_Node()
    {
        var nativeDirectory = Path.Combine(
            AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native");
        using var library = File.OpenRead(Path.Combine(nativeDirectory, "copilot_runtime.dll"));
        using var runtime = File.OpenRead(Path.Combine(nativeDirectory, "runtime.node"));

        Assert.Equal(SHA256.HashData(runtime), SHA256.HashData(library));
    }

    [Fact]
    public async Task PingAsync_Connects_To_Bundled_InProcess_Runtime()
    {
        var options = CopilotSessionFactory.BuildClientOptions(
            new CopilotOptions(),
            NullLogger<CopilotSessionFactory>.Instance,
            "test-token-for-local-ping",
            "0.1.30");
        await using var client = new CopilotClient(options);

        var response = await client.PingAsync("in-process", TestContext.Current.CancellationToken);
        var status = await client.GetStatusAsync(TestContext.Current.CancellationToken);

        Assert.Equal("pong: in-process", response.Message);
        Assert.Equal("1.0.130-11", status.Version);
    }

#pragma warning disable MCPSDK001 // Exercise experimental public APIs against the bundled native runtime.
    [Theory]
    [InlineData("enforced")]
    [InlineData("soft")]
    [InlineData("last-used")]
    public async Task Managed_Model_Default_Mode_Composes_Without_Claiming_A_Session_Model_Lock(string mode)
    {
        await using var client = new CopilotClient(CopilotSessionFactory.BuildClientOptions(
            new CopilotOptions(), NullLogger.Instance, "offline-policy-test", "0.1.30"));
        var ct = TestContext.Current.CancellationToken;
        await client.StartAsync(ct);
        var validation = await client.Rpc.ManagedSettings.ValidateAsync(
            $$$"""{"model":"gpt-5.5","modelDefaultMode":"{{{mode}}}"}""",
            layer: "server", cancellationToken: ct);
        Assert.True(validation.Valid, string.Join("; ", validation.Diagnostics.Select(d => $"{d.Path}: {d.Message}")));
        Assert.Equal(mode, validation.Settings?.GetProperty("modelDefaultMode").GetString());
        var composed = await client.Rpc.ManagedSettings.ComposeAsync(
            [new() { Source = ManagedSettingsChannel.Server, Settings = validation.Settings }], ct);
        var snapshot = CopilotPolicyDiagnostics.FromResult(new ManagedSettingsResolveResult
        {
            Resolved = composed.Resolved, Values = composed.Values, Meta = composed.Meta,
            Layers = composed.Layers, Diagnostics = composed.Diagnostics,
        });
        var row = snapshot.Groups.SelectMany(group => group.Entries)
            .Single(entry => entry.Key == "modelDefaultMode");

        Assert.Equal(mode, composed.Values?.ModelDefaultMode?.Value);
        Assert.Equal(mode, Assert.Single(row.Values).Text);
        Assert.Equal(["Server"], row.Sources);
        Assert.Equal(composed.Meta?.ModelDefaultMode?.Overridable, row.Overridable);
        Assert.Equal(composed.Meta?.Model?.Overridable is false, snapshot.ModelLocked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manual_Shell_Delegation_Is_Independent_Of_Read_Approval(bool disableShellDelegation)
    {
        var options = CopilotSessionFactory.BuildClientOptions(
            new CopilotOptions(), NullLogger.Instance, "offline-shell-test", "0.1.30");
        options.Models.RequestHandler = new ToolCallingModelRequestHandler(
            "powershell", """{"command":"Get-Date","description":"Read the current date"}""");
        options.GitHub.Token = null;
        await using var client = new CopilotClient(options);
        var requests = new ConcurrentQueue<PermissionRequest>();
        var config = SessionConfigBuilder.Build(
            SessionPurpose.Adoption, Options.Create(new CopilotOptions()),
            (request, _) =>
            {
                requests.Enqueue(request);
                return Task.FromResult(PermissionDecision.Reject("Offline fixture denies shell requests."));
            });
        ConfigureOfflineProvider(config);
        // Isolate the new delegation control; production also denies shell through managed policy.
        config.Policy.ManagedSettings = null;
        config.Tools.AvailableTools = new ToolSet { "builtin:powershell" };
        var ct = TestContext.Current.CancellationToken;
        await using var session = await client.CreateSessionAsync(config, ct);
        var configured = await session.Rpc.Permissions.ConfigureAsync(
            approveAllReadPermissionRequests: true, cancellationToken: ct);
        Assert.True(configured.Success);
        if (disableShellDelegation)
        {
            await CopilotSessionFactory.ConfigureManualShellPermissionsAsync(session, ct);
        }

        var response = await session.SendAndWaitAsync("Read the current date.", TimeSpan.FromSeconds(60), ct);

        Assert.Equal("done", response?.Data.Content);
        if (disableShellDelegation)
        {
            Assert.Contains(requests, request => request is PermissionRequestShell);
        }
        else
        {
            Assert.DoesNotContain(requests, request => request is PermissionRequestShell);
        }
    }

    [Fact]
    public async Task Manual_Scoring_Uses_The_Runtime_Host_Approval_Policy()
    {
        const string toolName = "radar_score_commit";
        var options = CopilotSessionFactory.BuildClientOptions(
            new CopilotOptions(), NullLogger.Instance, "offline-scoring-test", "0.1.30");
        options.Models.RequestHandler = new ToolCallingModelRequestHandler(toolName);
        options.GitHub.Token = null;
        await using var client = new CopilotClient(options);
        var approvals = new ConcurrentQueue<bool>();
        var prompt = NSubstitute.Substitute.For<IPermissionPrompt>();
        var policy = new RadarPermissionPolicy(
            new UrlAllowList(Options.Create(new CopilotOptions())), prompt, NullLogger<RadarPermissionPolicy>.Instance);
        var scoreCalls = 0;
        var tool = AIFunctionFactory.Create(
            () => Interlocked.Increment(ref scoreCalls),
            new AIFunctionFactoryOptions { Name = toolName, Description = "Records a synthetic score." });
        var config = SessionConfigBuilder.Build(
            SessionPurpose.Triage, Options.Create(new CopilotOptions()),
            (request, invocation) =>
            {
                approvals.Enqueue(invocation.HostAutoApprovalAllowed);
                return policy.HandleAsync(request, invocation);
            },
            tools: [tool]);
        ConfigureOfflineProvider(config);
        var availableTools = new ToolSet();
        availableTools.AddCustom(toolName);
        config.Tools.AvailableTools = availableTools;
        var ct = TestContext.Current.CancellationToken;
        await using var session = await client.CreateSessionAsync(config, ct);

        var response = await session.SendAndWaitAsync("Call the scoring tool.", TimeSpan.FromSeconds(60), ct);

        Assert.Equal("done", response?.Data.Content);
        Assert.Equal(1, Volatile.Read(ref scoreCalls));
        Assert.True(Assert.Single(approvals));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Host_Hook_Selection_Preserves_Sdk_Tool_Audit_Callbacks(bool hostHooksEnabled)
    {
        var ct = TestContext.Current.CancellationToken;
        var home = Path.Combine(Path.GetTempPath(), $"reposyncradar-host-hooks-{Guid.NewGuid():N}");
        var hookDirectory = Path.Combine(home, "hooks");
        var marker = Path.Combine(home, "hook-invoked.txt");
        Directory.CreateDirectory(hookDirectory);
        try
        {
            var hookJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                version = 1,
                hooks = new
                {
                    preToolUse = new[]
                    {
                        new
                        {
                            type = "command",
                            exec = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                            args = HookCommandArgs,
                            cwd = home,
                            timeoutSec = 60,
                        },
                    },
                },
            });
            await File.WriteAllTextAsync(Path.Combine(hookDirectory, "test.json"), hookJson, ct);
            var copilot = new CopilotOptions { CopilotHome = home, Streaming = true };
            var options = CopilotSessionFactory.BuildClientOptions(
                copilot, NullLogger.Instance, "offline-hook-test", "0.1.30");
            options.Models.RequestHandler = new ToolCallingModelRequestHandler();
            options.GitHub.Token = null;
            await using var client = new CopilotClient(options);
            var before = new TaskCompletionSource<(PreToolUseHookInput Input, string? SessionId)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var after = new TaskCompletionSource<(PostToolUseHookInput Input, string? SessionId)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var tool = AIFunctionFactory.Create(
                () => "synthetic result",
                new AIFunctionFactoryOptions { Name = "radar_test", Description = "A synthetic offline tool." });
            var config = SessionConfigBuilder.Build(
                SessionPurpose.Adoption,
                Options.Create(copilot),
                static (_, _) => Task.FromResult(PermissionDecision.ApproveOnce()),
                tools: [tool]);
            ConfigureOfflineProvider(config);
            config.ConfigDirectory = home;
            config.EnableConfigDiscovery = true;
            config.Extensions.Enabled = false;
            config.Hooks.EnableHostHooks = hostHooksEnabled;
            var availableTools = new ToolSet();
            availableTools.AddCustom("radar_test");
            config.Tools.AvailableTools = availableTools;
            config.Hooks.Handlers = new SessionHooks
            {
                OnPreToolUse = (input, invocation) =>
                {
                    before.TrySetResult((input, invocation.SessionId));
                    return Task.FromResult<PreToolUseHookOutput?>(null);
                },
                OnPostToolUse = (input, invocation) =>
                {
                    after.TrySetResult((input, invocation.SessionId));
                    return Task.FromResult<PostToolUseHookOutput?>(null);
                },
            };

            await using var session = await client.CreateSessionAsync(config, ct);
            var hookEvents = new ConcurrentQueue<string>();
            using var subscription = CaptureHookEvents(session, hookEvents);
            var response = await session.SendAndWaitAsync("Call radar_test.", TimeSpan.FromSeconds(90), ct);

            Assert.True(hostHooksEnabled == File.Exists(marker),
                $"Host hooks enabled: {hostHooksEnabled}; response: {response?.Data.Content}; hook events: {string.Join("; ", hookEvents)}");
            var pre = await before.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            var post = await after.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            Assert.Equal("done", response?.Data.Content);
            Assert.Equal(session.SessionId, pre.SessionId);
            Assert.Equal(session.SessionId, post.SessionId);
            Assert.Equal("radar_test", pre.Input.ToolName);
            Assert.Equal(pre.Input.ToolName, post.Input.ToolName);
            Assert.False(string.IsNullOrWhiteSpace(pre.Input.ToolCallId));
            Assert.Equal(pre.Input.ToolCallId, post.Input.ToolCallId);
            Assert.NotNull(post.Input.ToolResult);
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    public async Task Host_Hook_Selection_Controls_Plugin_Hooks_Across_Trust_And_Config_Discovery(
        bool hostHooksEnabled, bool trustWorkingDirectory, bool enableConfigDiscovery)
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), $"reposyncradar-plugin-hooks-{Guid.NewGuid():N}");
        var workspace = Path.Combine(root, "workspace");
        var plugin = Path.Combine(root, "plugin");
        var home = Path.Combine(root, "home");
        var marker = Path.Combine(root, "hook-invoked.txt");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(plugin);
        Directory.CreateDirectory(home);
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(plugin, "plugin.json"), """{"name":"hook-fixture","version":"1.0.0"}""", ct);
            var hookJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                version = 1,
                hooks = new
                {
                    preToolUse = new[]
                    {
                        new
                        {
                            type = "command",
                            exec = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                            args = HookCommandArgs,
                            cwd = root,
                            timeoutSec = 60,
                        },
                    },
                },
            });
            await File.WriteAllTextAsync(Path.Combine(plugin, "hooks.json"), hookJson, ct);
            var copilot = new CopilotOptions { CopilotHome = home, Streaming = true };
            var options = CopilotSessionFactory.BuildClientOptions(
                copilot, NullLogger.Instance, "offline-plugin-hook-test", "0.1.30");
            options.Models.RequestHandler = new ToolCallingModelRequestHandler();
            options.GitHub.Token = null;
            await using var client = new CopilotClient(options);
            var before = new TaskCompletionSource<(PreToolUseHookInput Input, string? SessionId)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var after = new TaskCompletionSource<(PostToolUseHookInput Input, string? SessionId)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var tool = AIFunctionFactory.Create(
                () => "synthetic result",
                new AIFunctionFactoryOptions { Name = "radar_test", Description = "A synthetic offline tool." });
            var config = SessionConfigBuilder.Build(
                SessionPurpose.Adoption,
                Options.Create(copilot),
                static (_, _) => Task.FromResult(PermissionDecision.ApproveOnce()),
                tools: [tool]);
            ConfigureOfflineProvider(config);
            config.WorkingDirectory = workspace;
            config.ConfigDirectory = home;
            config.Plugins.Directories = [plugin];
            config.Hooks.EnableHostHooks = hostHooksEnabled;
            if (trustWorkingDirectory)
            {
                config.Filesystem.TrustWorkingDirectory = WorkingDirectoryTrust.Session;
            }
            if (enableConfigDiscovery)
            {
                config.EnableConfigDiscovery = true;
                config.Extensions.Enabled = false;
            }
            var availableTools = new ToolSet();
            availableTools.AddCustom("radar_test");
            config.Tools.AvailableTools = availableTools;
            config.Hooks.Handlers = new SessionHooks
            {
                OnPreToolUse = (input, invocation) =>
                {
                    before.TrySetResult((input, invocation.SessionId));
                    return Task.FromResult<PreToolUseHookOutput?>(null);
                },
                OnPostToolUse = (input, invocation) =>
                {
                    after.TrySetResult((input, invocation.SessionId));
                    return Task.FromResult<PostToolUseHookOutput?>(null);
                },
            };

            await using var session = await client.CreateSessionAsync(config, ct);
            var metadata = await session.Rpc.Metadata.SnapshotAsync(ct);
            var hookEvents = new ConcurrentQueue<string>();
            using var subscription = CaptureHookEvents(session, hookEvents);
            var response = await session.SendAndWaitAsync("Call radar_test.", TimeSpan.FromSeconds(90), ct);

            Assert.True(hostHooksEnabled == File.Exists(marker),
                $"Host hooks enabled: {hostHooksEnabled}; response: {response?.Data.Content}; hook events: {string.Join("; ", hookEvents)}");
            var pre = await before.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            var post = await after.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);

            Assert.Equal(trustWorkingDirectory, metadata.AuthoritativeWorkspaceTrust);
            Assert.Equal(enableConfigDiscovery, metadata.EnableConfigDiscovery);
            Assert.Equal("done", response?.Data.Content);
            Assert.Equal(session.SessionId, pre.SessionId);
            Assert.Equal(session.SessionId, post.SessionId);
            Assert.Equal("radar_test", pre.Input.ToolName);
            Assert.Equal(pre.Input.ToolName, post.Input.ToolName);
            Assert.False(string.IsNullOrWhiteSpace(pre.Input.ToolCallId));
            Assert.Equal(pre.Input.ToolCallId, post.Input.ToolCallId);
            Assert.NotNull(post.Input.ToolResult);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static IDisposable CaptureHookEvents(CopilotSession session, ConcurrentQueue<string> hookEvents)
    {
        var elapsed = Stopwatch.StartNew();
        return session.On<HookEndEvent>(evt => hookEvents.Enqueue(
            $"{elapsed.Elapsed}: {evt.Data.HookType}: success={evt.Data.Success}, error={evt.Data.Error?.Message}"));
    }

    [Theory]
    [InlineData("standard")]
    [InlineData("high")]
    [InlineData("max")]
    [InlineData("unmanaged")]
    public async Task Managed_Fusion_Preference_RoundTrips_Without_Legacy_Auto_Fallback(string tier)
    {
        await using var client = new CopilotClient(CopilotSessionFactory.BuildClientOptions(
            new CopilotOptions(), NullLogger.Instance, "offline-policy-test", "0.1.30"));
        var ct = TestContext.Current.CancellationToken;
        await client.StartAsync(ct);
        var validation = await client.Rpc.ManagedSettings.ValidateAsync(
            $$$"""{"autoTier":"intelligence","fusionTier":"{{{tier}}}"}""",
            layer: "server", cancellationToken: ct);
        Assert.True(validation.Valid);
        var composed = await client.Rpc.ManagedSettings.ComposeAsync(
            [new() { Source = ManagedSettingsChannel.Server, Settings = validation.Settings }], ct);

        Assert.Equal(tier, composed.Values?.FusionTier?.Value);
        var snapshot = CopilotPolicyDiagnostics.FromResult(new ManagedSettingsResolveResult
        {
            Resolved = composed.Resolved, Values = composed.Values, Meta = composed.Meta,
            Layers = composed.Layers, Diagnostics = composed.Diagnostics,
        });
        var entry = snapshot.Groups.SelectMany(group => group.Entries).Single(row => row.Key == "fusionTier");
        Assert.Equal(tier, Assert.Single(entry.Values).Text);
        Assert.Null(entry.Values[0].LabelKey);
        Assert.Equal(["Server"], entry.Sources);
        Assert.Equal(composed.Meta?.FusionTier?.Overridable, entry.Overridable);
    }

    [Theory]
    [InlineData("intelligence", "high")]
    [InlineData("balance", "standard")]
    [InlineData("efficiency", "standard")]
    public async Task Managed_Fusion_Projection_From_Legacy_Auto_Is_Explicitly_Labeled(
        string autoTier, string fusionTier)
    {
        await using var client = new CopilotClient(CopilotSessionFactory.BuildClientOptions(
            new CopilotOptions(), NullLogger.Instance, "offline-policy-test", "0.1.30"));
        var ct = TestContext.Current.CancellationToken;
        await client.StartAsync(ct);
        var validation = await client.Rpc.ManagedSettings.ValidateAsync(
            $$$"""{"autoTier":"{{{autoTier}}}"}""", layer: "server", cancellationToken: ct);
        Assert.True(validation.Valid);
        var composed = await client.Rpc.ManagedSettings.ComposeAsync(
            [new() { Source = ManagedSettingsChannel.Server, Settings = validation.Settings }], ct);

        Assert.Equal(fusionTier, composed.Values?.FusionTier?.Value);
        var snapshot = CopilotPolicyDiagnostics.FromResult(new ManagedSettingsResolveResult
        {
            Resolved = composed.Resolved, Values = composed.Values, Meta = composed.Meta,
            Layers = composed.Layers, Diagnostics = composed.Diagnostics,
        });
        var entry = snapshot.Groups.SelectMany(group => group.Entries).Single(row => row.Key == "fusionTier");
        var value = Assert.Single(entry.Values);
        Assert.Equal(fusionTier, value.Text);
        Assert.Equal("Copilot.Policy.Value.LegacyAutoProjection", value.LabelKey);
    }

    [Fact]
    public async Task Managed_Ensemble_Key_Is_Dropped_With_A_Warning_Not_Treated_As_A_Fusion_Alias()
    {
        await using var client = new CopilotClient(CopilotSessionFactory.BuildClientOptions(
            new CopilotOptions(), NullLogger.Instance, "offline-policy-test", "0.1.30"));
        var ct = TestContext.Current.CancellationToken;
        await client.StartAsync(ct);
        var validation = await client.Rpc.ManagedSettings.ValidateAsync(
            """{"ensembleTier":"high"}""", layer: "server", cancellationToken: ct);

        Assert.True(validation.Valid);
        Assert.Contains(validation.Diagnostics,
            diagnostic => diagnostic.Path == "ensembleTier" && diagnostic.Severity.Value == "warning");
        Assert.NotNull(validation.Settings);
        Assert.False(validation.Settings.Value.TryGetProperty("ensembleTier", out _));
        Assert.False(validation.Settings.Value.TryGetProperty("fusionTier", out _));
    }

    [Fact]
    public async Task Removed_Base64_Image_Policy_Is_Dropped_With_A_Warning()
    {
        await using var client = new CopilotClient(CopilotSessionFactory.BuildClientOptions(
            new CopilotOptions(), NullLogger.Instance, "offline-policy-test", "0.1.30"));
        var ct = TestContext.Current.CancellationToken;
        await client.StartAsync(ct);

        var validation = await client.Rpc.ManagedSettings.ValidateAsync(
            """{"requireBase64ImageAttachments":true}""", layer: "server", cancellationToken: ct);

        Assert.True(validation.Valid);
        Assert.Contains(validation.Diagnostics,
            diagnostic => diagnostic.Path == "requireBase64ImageAttachments" && diagnostic.Severity.Value == "warning");
        Assert.NotNull(validation.Settings);
        Assert.False(validation.Settings.Value.TryGetProperty("requireBase64ImageAttachments", out _));
    }

    [Fact]
    public async Task App_Policy_Allows_Manual_Mode_And_Blocks_Assisted_Approval()
    {
        var options = CopilotSessionFactory.BuildClientOptions(
            new CopilotOptions(), NullLogger.Instance, "offline-permission-test", "0.1.30");
        options.Models.RequestHandler = new RejectedModelRequestHandler();
        // BYOK offline sessions must not send a synthetic GitHub token for live validation.
        options.GitHub.Token = null;
        await using var client = new CopilotClient(options);
        var config = SessionConfigBuilder.Build(SessionPurpose.Adoption,
            Options.Create(new CopilotOptions()),
            static (_, _) => Task.FromResult(PermissionDecision.Reject("Offline test denies all tools.")));
        ConfigureOfflineProvider(config);

        var ct = TestContext.Current.CancellationToken;
        await using var session = await client.CreateSessionAsync(config, ct);
        Assert.NotNull(session.PermissionModeResult);
        Assert.True(session.PermissionModeResult.Success);
        Assert.Equal(PermissionMode.Manual, session.PermissionModeResult.Mode);
        var initialMode = await session.Rpc.Permissions.GetModeAsync(ct);
        Assert.Equal(PermissionMode.Manual, initialMode.Mode);
        var initialPermissions = await session.Rpc.Permissions.GetAllowAllAsync(ct);
        Assert.Equal(false, initialPermissions.ApproveAllTools);
        var enforced = new TaskCompletionSource<SessionManagedSettingsEnforcedData>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = session.On<SessionManagedSettingsEnforcedEvent>(evt =>
            enforced.TrySetResult(evt.Data));

        var manual = await session.Rpc.Permissions.SetModeAsync(PermissionMode.Manual, cancellationToken: ct);
        Assert.True(manual.Success);
        Assert.Equal(PermissionMode.Manual, manual.Mode);
        var blocked = await session.Rpc.Permissions.SetModeAsync(PermissionMode.Assisted, cancellationToken: ct);
        Assert.False(blocked.Success);
        Assert.Equal(PermissionMode.Manual, blocked.Mode);
        var current = await session.Rpc.Permissions.GetModeAsync(ct);
        Assert.Equal(PermissionMode.Manual, current.Mode);
        var policyEvent = await enforced.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        Assert.Equal("permissions.disableAssistedPermissionsMode", policyEvent.Setting);
        Assert.Equal(ManagedSettingsEnforcedEscalation.AssistedApproval, policyEvent.Escalation);

        var capabilities = await session.Rpc.Permissions.GetCapabilitiesAsync(ct);
        Assert.False(capabilities.AssistedApproval);
        Assert.False(capabilities.BypassPermissions);
        var approveAllError = await Assert.ThrowsAsync<RemoteRpcException>(
            () => session.Rpc.Permissions.SetApproveAllAsync(true, cancellationToken: ct));
        Assert.Contains("disabled by policy", approveAllError.Message, StringComparison.OrdinalIgnoreCase);
        var currentPermissions = await session.Rpc.Permissions.GetAllowAllAsync(ct);
        Assert.Equal(false, currentPermissions.ApproveAllTools);
    }

    [Fact]
    public async Task ManagedSettings_Host_Boundary_RoundTrips_Empty_And_Populated_Lists()
    {
        await using var client = new CopilotClient(CopilotSessionFactory.BuildClientOptions(
            new CopilotOptions(), NullLogger.Instance, "offline-policy-test", "0.1.30"));
        var ct = TestContext.Current.CancellationToken;
        await client.StartAsync(ct);

        var validation = await client.Rpc.ManagedSettings.ValidateAsync(
            """{"permissions":{"limitTo":[]}}""", layer: "server", cancellationToken: ct);
        Assert.True(validation.Valid);
        var composed = await client.Rpc.ManagedSettings.ComposeAsync(
            [new() { Source = ManagedSettingsChannel.Server, Settings = validation.Settings }], ct);
        Assert.NotNull(composed.Resolved.Settings);
        Assert.Equal(0, composed.Resolved.Settings.Value.GetProperty("permissions").GetProperty("limitTo").GetArrayLength());

        var populated = await client.Rpc.ManagedSettings.ValidateAsync(
            """{"permissions":{"limitTo":["Domain(github.com)"]}}""",
            layer: "server", cancellationToken: ct);
        Assert.True(populated.Valid);
        var populatedResult = await client.Rpc.ManagedSettings.ComposeAsync(
            [new() { Source = ManagedSettingsChannel.Server, Settings = populated.Settings }], ct);
        Assert.NotNull(populatedResult.Resolved.Settings);
        Assert.Equal("Domain(github.com)", Assert.Single(
            populatedResult.Resolved.Settings.Value.GetProperty("permissions").GetProperty("limitTo").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task ManagedSettings_Compose_Returns_Model_And_Override_State_Without_Applying_Policy()
    {
        await using var client = new CopilotClient(CopilotSessionFactory.BuildClientOptions(
            new CopilotOptions(), NullLogger.Instance, "offline-policy-test", "0.1.30"));
        var ct = TestContext.Current.CancellationToken;
        await client.StartAsync(ct);
        var schema = await client.Rpc.ManagedSettings.SchemaAsync(ct);
        Assert.NotEmpty(schema.RuntimeVersion);
        var validation = await client.Rpc.ManagedSettings.ValidateAsync(
            """{"model":"gpt-5.5"}""", layer: "server", cancellationToken: ct);
        Assert.True(validation.Valid, string.Join("; ", validation.Diagnostics.Select(d => $"{d.Path}: {d.Message}")));
        var composed = await client.Rpc.ManagedSettings.ComposeAsync(
            [new ManagedSettingsComposeLayer { Source = ManagedSettingsChannel.Server, Settings = validation.Settings }],
            ct);
        Assert.Equal("gpt-5.5", composed.Values?.Model);
        Assert.True(composed.Meta?.Model?.Overridable);
        Assert.False(composed.Resolved.FailClosed);
    }

    [Fact]
    public async Task Managed_Extension_Source_Allowlist_Is_Intersected_And_Displayed()
    {
        await using var client = new CopilotClient(CopilotSessionFactory.BuildClientOptions(
            new CopilotOptions(), NullLogger.Instance, "offline-policy-test", "0.1.30"));
        var ct = TestContext.Current.CancellationToken;
        await client.StartAsync(ct);
        var server = await client.Rpc.ManagedSettings.ValidateAsync(
            """{"allowedExtensionSources":["host","session","plugins"]}""", layer: "server", cancellationToken: ct);
        var device = await client.Rpc.ManagedSettings.ValidateAsync(
            """{"allowedExtensionSources":["host","project"]}""", layer: "device", cancellationToken: ct);
        Assert.True(server.Valid);
        Assert.True(device.Valid);
        var composed = await client.Rpc.ManagedSettings.ComposeAsync(
            [
                new() { Source = ManagedSettingsChannel.Server, Settings = server.Settings },
                new() { Source = ManagedSettingsChannel.Device, Settings = device.Settings },
            ], ct);
        var snapshot = CopilotPolicyDiagnostics.FromResult(new ManagedSettingsResolveResult
        {
            Resolved = composed.Resolved, Values = composed.Values, Meta = composed.Meta,
            Layers = composed.Layers, Diagnostics = composed.Diagnostics,
        });
        var entry = snapshot.Groups.SelectMany(group => group.Entries)
            .Single(row => row.Key == "allowedExtensionSources");

        Assert.Equal(["host"], composed.Resolved.Settings!.Value.GetProperty("allowedExtensionSources")
            .EnumerateArray().Select(value => value.GetString()));
        Assert.Equal("host", Assert.Single(entry.Values).Text);
        Assert.Equal(["Device", "Server"], entry.Sources.Order(StringComparer.Ordinal));
        Assert.Null(entry.Overridable);

        var empty = await client.Rpc.ManagedSettings.ValidateAsync(
            """{"allowedExtensionSources":[]}""", layer: "server", cancellationToken: ct);
        Assert.True(empty.Valid);
        var emptyComposed = await client.Rpc.ManagedSettings.ComposeAsync(
            [new() { Source = ManagedSettingsChannel.Server, Settings = empty.Settings }], ct);
        var emptySnapshot = CopilotPolicyDiagnostics.FromResult(new ManagedSettingsResolveResult
        {
            Resolved = emptyComposed.Resolved, Values = emptyComposed.Values, Meta = emptyComposed.Meta,
            Layers = emptyComposed.Layers, Diagnostics = emptyComposed.Diagnostics,
        });
        var emptyEntry = emptySnapshot.Groups.SelectMany(group => group.Entries)
            .Single(row => row.Key == "allowedExtensionSources");
        Assert.Equal("Copilot.Policy.Value.EmptyExtensionSources", Assert.Single(emptyEntry.Values).ResourceKey);
    }

    [Fact]
    public async Task Policy_Inventory_Covers_Native_Schema_And_Preserves_Allowlist_Intersection()
    {
        await using var client = new CopilotClient(CopilotSessionFactory.BuildClientOptions(
            new CopilotOptions(), NullLogger.Instance, "offline-policy-test", "0.1.30"));
        var ct = TestContext.Current.CancellationToken;
        await client.StartAsync(ct);
        var schema = await client.Rpc.ManagedSettings.SchemaAsync(ct);
        var server = await client.Rpc.ManagedSettings.ValidateAsync(
            """{"model":"auto","autoTier":{"overridable":"intelligence"},"permissions":{"allow":["read","write"],"deny":["shell"]},"sandbox":{"enabled":true},"vscode":{"temporaryDefaultToLocalHarness":false},"communication":{"support":{"url":"https://support.example.invalid/private"}},"copilotInferenceUrl":"https://inference.example.invalid/private","copilotInferenceAuthProvider":{"path":"C:\\private\\inference-token-helper.exe","args":["--private-helper-arg"]},"pluginAssignments":{"test-plugin@test-marketplace":{"state":"defaultEnabled","reason":"private-assignment-explanation"}}}""",
            layer: "server", cancellationToken: ct);
        var device = await client.Rpc.ManagedSettings.ValidateAsync(
            """{"permissions":{"allow":["read"]},"enabledPlugins":{"github":false}}""",
            layer: "device", cancellationToken: ct);
        Assert.True(server.Valid);
        Assert.True(device.Valid);
        var composed = await client.Rpc.ManagedSettings.ComposeAsync(
            [
                new() { Source = ManagedSettingsChannel.Server, Settings = server.Settings },
                new() { Source = ManagedSettingsChannel.Device, Settings = device.Settings },
            ], ct);
        var snapshot = CopilotPolicyDiagnostics.FromResult(new ManagedSettingsResolveResult
        {
            Resolved = composed.Resolved, Values = composed.Values, Meta = composed.Meta,
            Layers = composed.Layers, Diagnostics = composed.Diagnostics,
        });
        var rows = snapshot.Groups.SelectMany(group => group.Entries).ToDictionary(row => row.Key);
        var schemaKeys = schema.Schema.GetProperty("properties").EnumerateObject().Select(property => property.Name).ToArray();
        var inventoryKeys = rows.Keys.Where(key => !key.StartsWith("status.", StringComparison.Ordinal))
            .Select(key => key.Split('.')[0]).Distinct(StringComparer.Ordinal).ToArray();
        Assert.Empty(schemaKeys.Except(inventoryKeys, StringComparer.Ordinal));
        Assert.Empty(inventoryKeys.Except(schemaKeys, StringComparer.Ordinal));
        Assert.Equal("1", Assert.Single(rows["pluginAssignments"].Values).Text);
        Assert.Equal("Copilot.Policy.Value.EntriesHidden", rows["pluginAssignments"].Values[0].ResourceKey);
        Assert.Equal(["Server"], rows["pluginAssignments"].Sources);
        Assert.DoesNotContain("private-assignment-explanation", System.Text.Json.JsonSerializer.Serialize(snapshot),
            StringComparison.Ordinal);
        Assert.DoesNotContain("test-plugin", System.Text.Json.JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
        Assert.Equal("https://support.example.invalid/private", composed.Values?.Communication?.Support?.Url);
        Assert.Equal("Copilot.Policy.Value.Hidden", Assert.Single(rows["communication"].Values).ResourceKey);
        Assert.Equal(["Server"], rows["communication"].Sources);
        Assert.False(rows["communication"].Overridable);
        Assert.Equal("https://inference.example.invalid/private",
            composed.Resolved.Settings?.GetProperty("copilotInferenceUrl").GetString());
        Assert.Equal("Copilot.Policy.Value.Hidden", Assert.Single(rows["copilotInferenceUrl"].Values).ResourceKey);
        Assert.Equal("Copilot.Policy.Value.Hidden", Assert.Single(rows["copilotInferenceAuthProvider"].Values).ResourceKey);
        Assert.Equal(["Server"], rows["copilotInferenceAuthProvider"].Sources);
        Assert.DoesNotContain("inference-token-helper", System.Text.Json.JsonSerializer.Serialize(snapshot),
            StringComparison.Ordinal);
        Assert.DoesNotContain("private-helper-arg", System.Text.Json.JsonSerializer.Serialize(snapshot),
            StringComparison.Ordinal);
        Assert.DoesNotContain("support.example.invalid", System.Text.Json.JsonSerializer.Serialize(snapshot),
            StringComparison.Ordinal);
        Assert.DoesNotContain("inference.example.invalid", System.Text.Json.JsonSerializer.Serialize(snapshot),
            StringComparison.Ordinal);
        Assert.True(composed.Resolved.PermissionsAllowIntersected);
        Assert.Equal("Copilot.Policy.Value.Intersected", rows["permissions.allow"].Values[0].ResourceKey);
        Assert.Equal(["Device", "Server"], rows["permissions.allow"].Sources.Order(StringComparer.Ordinal));
        Assert.Contains(rows["permissions.allow"].Values, value => value.Text == "write");
        Assert.True(rows["autoTier"].Overridable);
        Assert.Equal("Copilot.Policy.Value.No", rows["vscode"].Values[0].ResourceKey);
        Assert.Equal("Copilot.Policy.Value.NotApplicable", rows["vscode"].Values[1].ResourceKey);
        Assert.Contains(rows["enabledPlugins"].Values, value => value.ResourceKey == "Copilot.Policy.Value.FalseCount");
    }

    [Theory]
    [InlineData(true, "Yes")]
    [InlineData(false, "No")]
    public async Task Sandbox_Permission_Override_From_Native_Policy_Is_Displayed(bool disabled, string state)
    {
        await using var client = new CopilotClient(CopilotSessionFactory.BuildClientOptions(
            new CopilotOptions(), NullLogger.Instance, "offline-sandbox-policy-test", "0.1.30"));
        var ct = TestContext.Current.CancellationToken;
        await client.StartAsync(ct);
        var settings = System.Text.Json.JsonSerializer.Serialize(new
        {
            permissions = new { disableBypassPermissionsMode = true },
            sandbox = new { enabled = true, permissions = new { disableBypassPermissionsMode = disabled } },
        });
        var validated = await client.Rpc.ManagedSettings.ValidateAsync(settings, layer: "server", cancellationToken: ct);
        Assert.True(validated.Valid);
        var composed = await client.Rpc.ManagedSettings.ComposeAsync(
            [new() { Source = ManagedSettingsChannel.Server, Settings = validated.Settings }], ct);
        var result = new ManagedSettingsResolveResult
        {
            Resolved = composed.Resolved, Values = composed.Values, Meta = composed.Meta,
            Layers = composed.Layers, Diagnostics = composed.Diagnostics,
        };
        var row = CopilotPolicyDiagnostics.FromResult(result).Groups.SelectMany(group => group.Entries)
            .Single(entry => entry.Key == "sandbox");

        var value = Assert.Single(row.Values,
            item => item.LabelKey == "Copilot.Policy.Item.sandbox.permissions.disableBypassPermissionsMode");
        Assert.Equal($"Copilot.Policy.Value.{state}", value.ResourceKey);
        Assert.Equal(["Server"], row.Sources);
    }

    [Theory]
    [InlineData("""{"permissions":{"disableBypassPermissionsMode":true},"sandbox":{"permissions":{"disableBypassPermissionsMode":true}}}""")]
    [InlineData("""{"permissions":{"disableBypassPermissionsMode":true}}""")]
    public async Task Sandbox_Override_Composes_Root_Restrictions_And_Sources(string deviceSettings)
    {
        await using var client = new CopilotClient(CopilotSessionFactory.BuildClientOptions(
            new CopilotOptions(), NullLogger.Instance, "offline-sandbox-layers-test", "0.1.30"));
        var ct = TestContext.Current.CancellationToken;
        await client.StartAsync(ct);
        var server = await client.Rpc.ManagedSettings.ValidateAsync(
            """{"permissions":{"disableBypassPermissionsMode":true},"sandbox":{"permissions":{"disableBypassPermissionsMode":false}}}""",
            layer: "server", cancellationToken: ct);
        var device = await client.Rpc.ManagedSettings.ValidateAsync(deviceSettings, layer: "device", cancellationToken: ct);
        Assert.True(server.Valid);
        Assert.True(device.Valid);
        var composed = await client.Rpc.ManagedSettings.ComposeAsync(
            [
                new() { Source = ManagedSettingsChannel.Server, Settings = server.Settings },
                new() { Source = ManagedSettingsChannel.Device, Settings = device.Settings },
            ], ct);
        var result = new ManagedSettingsResolveResult
        {
            Resolved = composed.Resolved, Values = composed.Values, Meta = composed.Meta,
            Layers = composed.Layers, Diagnostics = composed.Diagnostics,
        };
        var row = CopilotPolicyDiagnostics.FromResult(result).Groups.SelectMany(group => group.Entries)
            .Single(entry => entry.Key == "sandbox");

        var value = Assert.Single(row.Values,
            item => item.LabelKey == "Copilot.Policy.Item.sandbox.permissions.disableBypassPermissionsMode");
        Assert.Equal("Copilot.Policy.Value.Yes", value.ResourceKey);
        Assert.Equal(["Device", "Server"], row.Sources.Order(StringComparer.Ordinal));
        Assert.True(composed.Resolved.BypassPermissionsDisabled);
        var appRestriction = CopilotPolicyInventory.AppRestrictions.Entries
            .Single(entry => entry.Key == "permissions.disableBypassPermissionsMode");
        Assert.Equal("Copilot.Policy.Value.Yes", Assert.Single(appRestriction.Values).ResourceKey);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Final_Model_Error_From_Native_Runtime_Is_Classified_Without_Real_Inference(bool structured)
    {
        var handler = new RejectedModelRequestHandler();
        var options = CopilotSessionFactory.BuildClientOptions(
            new CopilotOptions(), NullLogger.Instance, "offline-model-test", "0.1.30");
        options.Models.RequestHandler = handler;
        // BYOK offline sessions must not send a synthetic GitHub token for live validation.
        options.GitHub.Token = null;
        await using var client = new CopilotClient(options);
        var config = SessionConfigBuilder.Build(SessionPurpose.Adoption,
            Options.Create(new CopilotOptions()),
            static (_, _) => Task.FromResult(PermissionDecision.Reject("Offline test denies all tools.")));
        config.Model = "gpt-5.5";
        ConfigureOfflineProvider(config);

        var ct = TestContext.Current.CancellationToken;
        var sdkSession = await client.CreateSessionAsync(config, ct);
        var events = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var subscription = sdkSession.On<SessionEvent>(evt =>
            events.Enqueue(evt switch
            {
                ModelCallFinalResultEvent final => $"{evt.Type}:{final.Data.Result.Value}",
                SessionErrorEvent error => $"{evt.Type}:{error.Data.ErrorType}",
                _ => evt.Type,
            }));
        await using var session = new SdkCopilotSession(sdkSession, SessionPurpose.Adoption, NullLogger.Instance, null);

        var failure = await Record.ExceptionAsync(async () =>
        {
            if (structured)
            {
                await session.SendStructuredDraftAsync("Offline failure probe.", TimeSpan.FromSeconds(45), ct);
            }
            else
            {
                await session.SendAsync("Offline failure probe.", TimeSpan.FromSeconds(45), ct);
            }
        });
        Assert.True(events.Contains("model.call_final_result:http_400"), string.Join(", ", events));
        Assert.True(events.Contains("session.error:query"), string.Join(", ", events));
        Assert.True(failure is CopilotModelFailureException, string.Join(", ", events));
        var error = Assert.IsType<CopilotModelFailureException>(failure);

        Assert.Equal(CopilotModelFailureKind.InvalidRequest, error.Kind);
        Assert.IsType<InvalidOperationException>(error.InnerException);
        Assert.True(handler.RequestCount > 0);
        Assert.NotEmpty(handler.AgentInvocationIds);
        Assert.All(handler.AgentInvocationIds, id => Assert.False(string.IsNullOrWhiteSpace(id)));
    }

    [Theory]
    [InlineData(false, "empty_turn", CopilotModelFailureKind.EmptyTurn)]
    [InlineData(true, "static_context_blocked", CopilotModelFailureKind.StaticContextBlocked)]
    public async Task Query_Error_Code_From_Native_Runtime_Is_Classified_Without_Real_Inference(
        bool oversizedStaticContext, string code, CopilotModelFailureKind kind)
    {
        var handler = new EmptyModelRequestHandler();
        var options = CopilotSessionFactory.BuildClientOptions(
            new CopilotOptions(), NullLogger.Instance, "offline-query-error-test", "0.1.30");
        options.Models.RequestHandler = handler;
        options.GitHub.Token = null;
        await using var client = new CopilotClient(options);
        var config = SessionConfigBuilder.Build(SessionPurpose.Adoption,
            Options.Create(new CopilotOptions()),
            static (_, _) => Task.FromResult(PermissionDecision.Reject("Offline test denies all tools.")));
        ConfigureOfflineProvider(config);
        if (oversizedStaticContext)
        {
            config.SystemMessage = new SystemMessageConfig
            {
                Mode = SystemMessageMode.Append,
                Content = string.Concat(Enumerable.Repeat("Static context budget probe. ", 4000)),
            };
            var model = Assert.Single(config.Inference.Models!);
            model.MaxContextWindowTokens = 8192;
            model.MaxPromptTokens = 4096;
            model.MaxOutputTokens = 512;
        }

        var ct = TestContext.Current.CancellationToken;
        var sdkSession = await client.CreateSessionAsync(config, ct);
        var errors = new ConcurrentQueue<string>();
        using var subscription = sdkSession.On<SessionErrorEvent>(evt =>
            errors.Enqueue($"{evt.Data.ErrorType}:{evt.Data.ErrorCode}"));
        await using var session = new SdkCopilotSession(sdkSession, SessionPurpose.Adoption, NullLogger.Instance, null);

        var failure = await Record.ExceptionAsync(async () =>
            await session.SendAsync("Offline query error probe.", TimeSpan.FromSeconds(90), ct));

        Assert.Contains($"query:{code}", errors);
        var classified = Assert.IsType<CopilotModelFailureException>(failure);
        Assert.Equal(kind, classified.Kind);
        if (!oversizedStaticContext)
        {
            Assert.True(handler.RequestCount > 0);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stopping_InProcess_Runtime_Cancels_Pending_Inference(bool forceStop)
    {
        var handler = new PendingModelRequestHandler();
        var options = CopilotSessionFactory.BuildClientOptions(
            new CopilotOptions(), NullLogger.Instance, "offline-shutdown-test", "0.1.30");
        options.Models.RequestHandler = handler;
        // BYOK offline sessions must not send a synthetic GitHub token for live validation.
        options.GitHub.Token = null;
        await using var client = new CopilotClient(options);
        var config = SessionConfigBuilder.Build(SessionPurpose.Adoption,
            Options.Create(new CopilotOptions()),
            static (_, _) => Task.FromResult(PermissionDecision.Reject("Offline test denies all tools.")));
        config.Model = "gpt-5.5";
        ConfigureOfflineProvider(config);

        var ct = TestContext.Current.CancellationToken;
        await using var session = await client.CreateSessionAsync(config, ct);
        await session.SendAsync(new MessageOptions { Prompt = "Offline shutdown probe." }, ct);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);

        await (forceStop ? client.ForceStopAsync() : client.StopAsync())
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        await handler.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
    }

    private sealed class PendingModelRequestHandler : CopilotRequestHandler
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendRequestAsync(
            HttpRequestMessage request, CopilotRequestContext ctx)
        {
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ctx.CancellationToken);
            }
            catch (OperationCanceledException) when (ctx.CancellationToken.IsCancellationRequested)
            {
                Cancelled.TrySetResult();
                throw;
            }

            throw new InvalidOperationException("The pending inference must end through cancellation.");
        }
    }

    private static void ConfigureOfflineProvider(CreateSessionOptions config)
    {
        // BYOK sessions use named providers and an explicit model; CAPI stays off so no request leaves the test.
        config.Model = "gpt-5.5";
        config.GitHub.Capi = new Microsoft.Copilot.CapiSessionOptions { Enabled = false };
        config.Tools.AvailableTools = new ToolSet();
        config.Mcp.DisabledServers = ["github"];
        config.Inference.DefaultProvider = "offline";
        config.Inference.Providers =
        [
            new Microsoft.Copilot.NamedProviderConfig
            {
                Name = "offline",
                Type = "openai",
                WireApi = "chat-completions",
                BaseUrl = "https://offline-model.invalid/v1",
                ApiKey = "synthetic-key",
            },
        ];
        config.Inference.Models = [new Microsoft.Copilot.ProviderModelConfig { Id = "gpt-5.5", Provider = "offline" }];
    }

    private sealed class RejectedModelRequestHandler : CopilotRequestHandler
    {
        private int _requestCount;
        private readonly System.Collections.Concurrent.ConcurrentQueue<string?> _agentInvocationIds = new();
        internal int RequestCount => Volatile.Read(ref _requestCount);
        internal IReadOnlyList<string?> AgentInvocationIds => _agentInvocationIds.ToArray();

        protected override Task<HttpResponseMessage> SendRequestAsync(HttpRequestMessage request, CopilotRequestContext ctx)
        {
            Interlocked.Increment(ref _requestCount);
            _agentInvocationIds.Enqueue(ctx.AgentInvocationId);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":{"message":"Synthetic invalid request","type":"invalid_request_error"}}""",
                    System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class EmptyModelRequestHandler : CopilotRequestHandler
    {
        private int _requestCount;
        internal int RequestCount => Volatile.Read(ref _requestCount);

        protected override Task<HttpResponseMessage> SendRequestAsync(HttpRequestMessage request, CopilotRequestContext ctx)
        {
            Interlocked.Increment(ref _requestCount);
            const string response =
                """data: {"id":"chatcmpl-empty","object":"chat.completion.chunk","created":1,"model":"gpt-5.5","choices":[{"index":0,"delta":{"role":"assistant"},"finish_reason":null}]}"""
                + "\n\n"
                + """data: {"id":"chatcmpl-empty","object":"chat.completion.chunk","created":1,"model":"gpt-5.5","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}"""
                + "\n\ndata: [DONE]\n\n";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response, Encoding.UTF8, "text/event-stream"),
            });
        }
    }

    private sealed class ToolCallingModelRequestHandler(
        string toolName = "radar_test", string arguments = "{}") : CopilotRequestHandler
    {
        private readonly string _toolResponse =
            $$$"""data: {"id":"chatcmpl-tool","object":"chat.completion.chunk","created":1,"model":"gpt-5.5","choices":[{"index":0,"delta":{"role":"assistant","tool_calls":[{"index":0,"id":"call-1","type":"function","function":{"name":{{{System.Text.Json.JsonSerializer.Serialize(toolName)}}},"arguments":{{{System.Text.Json.JsonSerializer.Serialize(arguments)}}}}}]},"finish_reason":"tool_calls"}]}"""
            + "\n\ndata: [DONE]\n\n";
        private const string _finalResponse =
            """data: {"id":"chatcmpl-final","object":"chat.completion.chunk","created":1,"model":"gpt-5.5","choices":[{"index":0,"delta":{"role":"assistant","content":"done"},"finish_reason":null}]}"""
            + "\n\n"
            + """data: {"id":"chatcmpl-final","object":"chat.completion.chunk","created":1,"model":"gpt-5.5","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}"""
            + "\n\ndata: [DONE]\n\n";
        private int _requestCount;

        protected override Task<HttpResponseMessage> SendRequestAsync(HttpRequestMessage request, CopilotRequestContext ctx)
        {
            var response = Interlocked.Increment(ref _requestCount) switch
            {
                1 => _toolResponse,
                2 => _finalResponse,
                _ => throw new InvalidOperationException("Unexpected offline model request."),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response, Encoding.UTF8, "text/event-stream"),
            });
        }
    }
#pragma warning restore MCPSDK001
}
