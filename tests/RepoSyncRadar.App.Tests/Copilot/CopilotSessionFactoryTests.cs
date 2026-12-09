using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RepoSyncRadar.App.Copilot;
using RepoSyncRadar.App.Copilot.Tools;
using RepoSyncRadar.Core.Auth;
using RepoSyncRadar.Core.Data;
using RepoSyncRadar.Core.Options;
using RepoSyncRadar.Core.Services;
using Xunit;

namespace RepoSyncRadar.App.Tests.Copilot;

public sealed class CopilotSessionFactoryTests
{
#pragma warning disable MCPSDK001 // Exercise fail-closed handling of the experimental startup permission result.
    [Fact]
    public void ValidatePermissionMode_Accepts_Confirmed_Manual_Mode()
    {
        CopilotSessionFactory.ValidatePermissionMode(new PermissionsSetModeResult
        {
            Success = true,
            Mode = PermissionMode.Manual,
        });
    }

    [Theory]
    [InlineData(true, "assisted")]
    [InlineData(true, "allow-all")]
    [InlineData(true, "unknown-mode")]
    [InlineData(false, "manual")]
    public void ValidatePermissionMode_Rejects_Unconfirmed_Or_NonManual_Mode(bool success, string mode)
    {
        var result = new PermissionsSetModeResult { Success = success, Mode = new PermissionMode(mode) };

        var exception = Assert.Throws<InvalidOperationException>(
            () => CopilotSessionFactory.ValidatePermissionMode(result));

        Assert.Equal("Copilot did not confirm manual permission mode for the session.", exception.Message);
    }

    [Fact]
    public void ValidatePermissionMode_Rejects_Missing_Result()
    {
        Assert.Throws<InvalidOperationException>(() => CopilotSessionFactory.ValidatePermissionMode(null));
    }

    [Fact]
    public void ValidateNoBlanketToolApproval_Accepts_Confirmed_False()
    {
        CopilotSessionFactory.ValidateNoBlanketToolApproval(false);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void ValidateNoBlanketToolApproval_Rejects_Enabled_Or_Unreported(bool? approveAllTools)
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => CopilotSessionFactory.ValidateNoBlanketToolApproval(approveAllTools));

        Assert.Equal("Copilot did not confirm that blanket tool approval is disabled for the session.", exception.Message);
    }
#pragma warning restore MCPSDK001

    [Fact]
    public void ResolveFallbackModel_When_Configured_Model_Fails_Prefers_Current_Base_Model()
    {
        var fallback = CopilotSessionFactory.ResolveFallbackModel(
            "gpt-4.1",
            ["gpt-4.1", "gpt-5-mini", "gpt-5.3-codex", "claude-sonnet-4.6"]);

        Assert.Equal("gpt-5.3-codex", fallback);
    }

    [Fact]
    public void ResolveFallbackModel_Prefers_Advertised_Gpt62_Models()
    {
        var fallback = CopilotSessionFactory.ResolveFallbackModel(
            "gpt-6-luna",
            ["gpt-6.2-sol", "gpt-6.2-astra", "gpt-5.3-codex"]);

        Assert.Equal("gpt-6.2-astra", fallback);
    }

    [Fact]
    public void ResolveFallbackModel_Uses_Advertised_Gpt62_Sol_When_Astra_Is_Unavailable()
    {
        var fallback = CopilotSessionFactory.ResolveFallbackModel(
            "gpt-6-luna",
            ["gpt-6.2-sol", "gpt-5.3-codex"]);

        Assert.Equal("gpt-6.2-sol", fallback);
    }

    [Fact]
    public void ResolveFallbackModel_When_Base_Model_Is_Missing_Prefers_Broadly_Available_Gpt5Mini()
    {
        var fallback = CopilotSessionFactory.ResolveFallbackModel(
            "gpt-4.1",
            ["gpt-4.1", "gpt-5-mini", "claude-haiku-4.5"]);

        Assert.Equal("gpt-5-mini", fallback);
    }

    [Fact]
    public void ResolveFallbackModel_Avoids_Retiring_Models_When_Alternatives_Exist()
    {
        var fallback = CopilotSessionFactory.ResolveFallbackModel(
            "gpt-5.5",
            ["gpt-4.1", "gpt-5.2", "custom-current"]);

        Assert.Equal("custom-current", fallback);
    }

    [Fact]
    public void ResolveFallbackModel_When_Preferred_Models_Are_Missing_Uses_First_Alternative()
    {
        var fallback = CopilotSessionFactory.ResolveFallbackModel(
            "gpt-5.5",
            ["custom-a", "custom-b"]);

        Assert.Equal("custom-a", fallback);
    }

    [Fact]
    public void ResolveFallbackModel_When_Model_Catalog_Is_Unavailable_Uses_Default_Fallback()
    {
        var fallback = CopilotSessionFactory.ResolveFallbackModel("gpt-5.5", []);

        Assert.Equal("gpt-5-mini", fallback);
    }

    [Fact]
    public void SelectFallbackCandidateIds_Excludes_Disabled_ToolLess_And_Issue_Models()
    {
        Model[] models =
        [
            new() { Id = "usable-unreported" },
            new() { Id = "usable-enabled", Policy = new ModelPolicy { State = ModelPolicyState.Enabled },
                Capabilities = new ModelCapabilities { Supports = new ModelCapabilitiesSupports { ToolCalls = true } },
                InfoMessages = [new ModelMessage { Code = "upcoming_change", Message = "Advisory only." }] },
            new() { Id = "policy-disabled", Policy = new ModelPolicy { State = ModelPolicyState.Disabled } },
            new() { Id = "no-tool-calls",
                Capabilities = new ModelCapabilities { Supports = new ModelCapabilitiesSupports { ToolCalls = false } } },
            new() { Id = "custom-with-issue",
                Issues = [new ModelMessage { Code = "missing_tool_calls", Message = "Custom model lacks tool calling." }] },
            new() { Id = " " },
        ];

        Assert.Equal(["usable-unreported", "usable-enabled"], CopilotSessionFactory.SelectFallbackCandidateIds(models));
    }

    [Fact]
    public void ResolveFallbackModel_When_No_Alternative_Remains_Returns_Null()
    {
        var fallback = CopilotSessionFactory.ResolveFallbackModel("gpt-5-mini", ["gpt-5-mini"]);

        Assert.Null(fallback);
    }

    [Fact]
    public void ConfigureFallbackModel_Clears_ModelSpecific_ReasoningEffort()
    {
        var config = new CreateSessionOptions { Model = "gpt-6-luna" };
        config.Inference.ReasoningEffort = "max";

        CopilotSessionFactory.ConfigureFallbackModel(config, "gpt-5-mini");

        Assert.Equal("gpt-5-mini", config.Model);
        Assert.Null(config.Inference.ReasoningEffort);
    }

    [Fact]
    public async Task ActivateFallbackModel_Overrides_Model_And_Publishes_Fallback()
    {
        var options = Options.Create(new CopilotOptions
        {
            DefaultModel = "gpt-5.6-luna",
            ReasoningEffort = "high",
        });
        var tracker = new CopilotModelFallbackTracker();
        await using var factory = new CopilotSessionFactory(
            options,
            new RadarPermissionPolicy(
                new RepoSyncRadar.App.Copilot.UrlAllowList(options),
                Substitute.For<IPermissionPrompt>(),
                NullLogger<RadarPermissionPolicy>.Instance),
            Substitute.For<IGitHubAccessTokenProvider>(),
            NullLogger<CopilotSessionFactory>.Instance,
            new RadarTools(
                Substitute.For<IRadarRepository>(),
                Substitute.For<IDocsGitHubClient>(),
                Substitute.For<IDocsApiClient>()),
            new RadarWriteTools(Substitute.For<IDbContextFactory<RadarDbContext>>()),
            Substitute.For<IAppVersionProvider>(),
            modelFallbackTracker: tracker);
        var config = new CreateSessionOptions { Model = "gpt-5.6-luna" };
        config.Inference.ReasoningEffort = "high";

        factory.ActivateFallbackModel(config, SessionPurpose.Adoption, "gpt-5.6-luna", "claude-sonnet-5");

        Assert.Equal("claude-sonnet-5", config.Model);
        Assert.Null(config.Inference.ReasoningEffort);
        var fallback = Assert.IsType<CopilotModelFallback>(tracker.Current);
        Assert.Equal(SessionPurpose.Adoption, fallback.Purpose);
        Assert.Equal("gpt-5.6-luna", fallback.ConfiguredModel);
        Assert.Equal("claude-sonnet-5", fallback.FallbackModel);
    }

    [Fact]
    public void SelectToolsForPurpose_Adoption_Uses_Only_ReadOnly_Radar_Tools()
    {
        var readOnlyTool = CreateTool("radar_fetch_rendered");
        var writeTool = CreateTool("radar_save_review");

        var tools = CopilotSessionFactory.SelectToolsForPurpose(
            SessionPurpose.Adoption,
            [readOnlyTool],
            [writeTool]);

        Assert.Equal(["radar_fetch_rendered"], tools.Select(static tool => tool.Name));
    }

    [Fact]
    public void BuildClientOptions_Wires_InProcess_Runtime_Diagnostics_And_Auth()
    {
        var copilot = new CopilotOptions
        {
            CopilotHome = " C:/data/copilot ",
            LogLevel = " debug ",
            SessionIdleTimeoutSeconds = 120,
        };

        var logger = NullLogger<CopilotSessionFactory>.Instance;
        var options = CopilotSessionFactory.BuildClientOptions(copilot, logger, "token-123", "0.1.30");

        Assert.Equal(CopilotClientMode.CodingAgent, options.Mode);
        Assert.False(options.GitHub.UseLoggedInUser);
        Assert.Same(logger, options.Observability.Logger);
        Assert.Equal("token-123", options.GitHub.Token);
        Assert.NotNull(options.ClientInfo);
        Assert.Equal("RepoSyncRadar", options.ClientInfo!.ApplicationName);
        Assert.Equal("0.1.30", options.ClientInfo.ApplicationVersion);
        Assert.Null(options.ClientInfo.IntegrationName);
        Assert.Null(options.ClientInfo.IntegrationVersion);
        Assert.Equal("debug", options.Observability.LogLevel?.Value);
#pragma warning disable MCPSDK001 // Verifies the experimental SDK transport.
        var runtime = Assert.IsType<InProcessRuntimeConnection>(options.Runtime);
#pragma warning restore MCPSDK001
        Assert.Equal("C:/data/copilot", runtime.BaseDirectory);
        Assert.Equal(120, runtime.SessionIdleTimeoutSeconds);
        Assert.Null(options.Observability.Telemetry);
    }

    [Fact]
    public void BuildClientOptions_Leaves_IdleTimeout_Unset_When_Not_Configured()
    {
        var options = CopilotSessionFactory.BuildClientOptions(
            new CopilotOptions(),
            NullLogger<CopilotSessionFactory>.Instance,
            "token-123",
            "0.1.30");

        Assert.Null(options.Observability.Telemetry);
#pragma warning disable MCPSDK001 // Verifies the experimental SDK transport.
        var runtime = Assert.IsType<InProcessRuntimeConnection>(options.Runtime);
#pragma warning restore MCPSDK001
        Assert.Null(runtime.BaseDirectory);
        Assert.Null(runtime.SessionIdleTimeoutSeconds);
    }

    private static AIFunction CreateTool(string name)
        => AIFunctionFactory.Create(
            () => "ok",
            new AIFunctionFactoryOptions
            {
                Name = name,
                Description = "test tool",
            });
}
