using System.Text.Json;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RepoSyncRadar.App.Copilot;
using RepoSyncRadar.Core.Options;
using Xunit;

namespace RepoSyncRadar.App.Tests.Copilot;

#pragma warning disable MCPSDK001 // Copilot SDK permission decisions remain experimental.

public class RadarPermissionPolicyTests
{
    [Theory]
    [InlineData(null, "", true)]
    [InlineData(null, "", false)]
    [InlineData("", null, true)]
    [InlineData("", null, false)]
    [InlineData("", "new contents", true)]
    [InlineData("", "new contents", false)]
    public async Task Complete_File_Previews_Preserve_Empty_And_Missing_Sides_Without_AutoApproval(
        string? before, string? after, bool approved)
    {
        var request = NewWrite("tc-preview", "C:\\repo\\new.md");
        request.FileEdits =
        [
            new()
            {
                Before = before is null ? null : new() { Path = "C:\\repo\\old.md", Content = before },
                After = after is null ? null : new() { Path = "C:\\repo\\new.md", Content = after },
            },
        ];
        var json = JsonSerializer.Serialize<PermissionRequest>(request);
        var restored = Assert.IsType<PermissionRequestWrite>(JsonSerializer.Deserialize<PermissionRequest>(json));
        var edit = Assert.Single(restored.FileEdits!);
        Assert.Equal(before, edit.Before?.Content);
        Assert.Equal(after, edit.After?.Content);
        Assert.Equal(before is null ? null : "C:\\repo\\old.md", edit.Before?.Path);
        Assert.Equal(after is null ? null : "C:\\repo\\new.md", edit.After?.Path);
        var prompt = Substitute.For<IPermissionPrompt>();
        prompt.ConfirmAsync(restored, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(approved);
        var policy = CreatePolicy(prompt);

        var result = await policy.HandleAsync(restored, _invocation);

        Assert.Equal(approved ? _approveOnceKind : _rejectKind, result.Kind);
        AssertDecisionContext(result, PermissionDecisionOutcome.PromptedUser, PermissionDecisionSource.HumanResponse);
        await prompt.Received(1).ConfirmAsync(restored, Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    private static readonly PermissionApprovalPolicy _hostApproval = new()
    {
        HostAutoApprovalAllowed = true,
        CanAcceptAssistedApproval = false,
    };
    private static readonly PermissionInvocation _invocation = new()
    {
        SessionId = "session-1",
        ApprovalPolicy = _hostApproval,
    };

    [Theory]
    [InlineData(true, "request-a")]
    [InlineData(false, "request-b")]
    [InlineData(true, null)]
    [InlineData(false, " ")]
    public async Task Permission_Decisions_Are_Correlated_Only_When_Request_Id_Is_Available(
        bool approved, string? requestId)
    {
        var request = NewWrite("tool-call", "secret-file-name");
        var prompt = Substitute.For<IPermissionPrompt>();
        prompt.ConfirmAsync(request, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(approved);
        var logger = new CapturingLogger();
        var policy = new RadarPermissionPolicy(
            new UrlAllowList(Options.Create(new CopilotOptions())), prompt, logger);

        var decision = await policy.HandleAsync(request, new PermissionInvocation
        {
            SessionId = "session-test",
            RequestId = requestId,
        });

        Assert.Equal(approved ? _approveOnceKind : _rejectKind, decision.Kind);
        var entries = logger.Entries.Where(entry => entry.EventId.Id == 10).ToArray();
        if (string.IsNullOrWhiteSpace(requestId))
        {
            Assert.Empty(entries);
        }
        else
        {
            var entry = Assert.Single(entries);
            Assert.Equal(LogLevel.Debug, entry.Level);
            Assert.Contains("session-test", entry.Message);
            Assert.Contains(requestId, entry.Message);
            Assert.Contains(decision.Kind, entry.Message);
            Assert.DoesNotContain("secret-file-name", entry.Message);
        }
    }

    private sealed class CapturingLogger : ILogger<RadarPermissionPolicy>
    {
        public List<(LogLevel Level, EventId EventId, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, eventId, formatter(state, exception)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Derived_Assisted_Prompt_Does_Not_Bypass_Raw_Managed_Approval(
        bool customTool, bool approved)
    {
        PermissionRequest request = customTool
            ? NewCustomTool("managed-derived-tool", "radar_score_commit", managedApprovalRequired: true)
            : NewRead("managed-derived-read", "C:\\repo\\file.md", managedApprovalRequired: true);
        var prompt = Substitute.For<IPermissionPrompt>();
        prompt.ConfirmAsync(request, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(approved);
        var invocation = new PermissionInvocation
        {
            SessionId = "session-managed-derived",
            ManagedSettingsEnabled = true,
            ApprovalPolicy = _hostApproval,
            PromptRequest = new PermissionPromptRequestRead
            {
                Path = "C:\\repo\\file.md",
                Intention = "Read the fixture.",
                ManagedApprovalRequired = false,
                AssistedApproval = new PermissionAssistedApproval
                {
                    Recommendation = AssistedApprovalRecommendation.Approve,
                },
            },
        };

        var result = await CreatePolicy(prompt).HandleAsync(request, invocation);

        Assert.Equal(approved ? _approveOnceKind : _rejectKind, result.Kind);
        AssertDecisionContext(result, PermissionDecisionOutcome.PromptedUser, PermissionDecisionSource.HumanResponse);
        await prompt.Received(1).ConfirmAsync(request, Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    private static readonly string _approveOnceKind = PermissionDecision.ApproveOnce().Kind;
    private static readonly string _rejectKind = PermissionDecision.Reject("test").Kind;
    private static readonly string _userNotAvailableKind = PermissionDecision.UserNotAvailable().Kind;

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Url_Requires_One_Time_Human_Approval_Without_Host_Auto_Approval(bool? assistedApproval)
    {
        var request = NewUrl("tc-runtime-policy", "https://docs.github.com/en/copilot");
        var prompt = Substitute.For<IPermissionPrompt>();
        prompt.ConfirmAsync(request, false, Arg.Any<CancellationToken>()).Returns(true);
        var invocation = new PermissionInvocation
        {
            SessionId = "session-runtime-policy",
            ApprovalPolicy = assistedApproval is { } canAccept
                ? new PermissionApprovalPolicy { HostAutoApprovalAllowed = false, CanAcceptAssistedApproval = canAccept }
                : null,
        };

        var result = await CreatePolicy(prompt).HandleAsync(request, invocation);

        Assert.Equal(_approveOnceKind, result.Kind);
        AssertDecisionContext(result, PermissionDecisionOutcome.PromptedUser, PermissionDecisionSource.HumanResponse);
        await prompt.Received(1).ConfirmAsync(request, false, Arg.Any<CancellationToken>());
    }

    private static RadarPermissionPolicy CreatePolicy(IPermissionPrompt prompt)
    {
        var options = Options.Create(new CopilotOptions
        {
            AllowedUrlHosts = ["docs.github.com", "api.github.com"],
        });
        var allowList = new UrlAllowList(options);
        return new RadarPermissionPolicy(allowList, prompt, NullLogger<RadarPermissionPolicy>.Instance);
    }

    private static PermissionRequestCustomTool NewCustomTool(
        string id,
        string name,
        bool? managedApprovalRequired = null) => new()
    {
        ToolCallId = id,
        ToolName = name,
        ToolDescription = "Tool description for test.",
        ManagedApprovalRequired = managedApprovalRequired,
    };

    private static PermissionRequestRead NewRead(string id, string path, bool? managedApprovalRequired = null) => new()
    {
        ToolCallId = id,
        Path = path,
        Intention = "Reading a fixture file for the test.",
        ManagedApprovalRequired = managedApprovalRequired,
    };

    private static PermissionRequestUrl NewUrl(string id, string url, bool? managedApprovalRequired = null) => new()
    {
        ToolCallId = id,
        Url = url,
        Intention = "Fetching the URL for the test.",
        ManagedApprovalRequired = managedApprovalRequired,
    };

    private static PermissionRequestWrite NewWrite(string id, string fileName) => new()
    {
        ToolCallId = id,
        FileName = fileName,
        Intention = "Writing a file for the test.",
        Diff = "--- a\n+++ b\n",
        CanOfferSessionApproval = false,
    };

    private static PermissionRequestShell NewShell(
        string id,
        string command,
        bool? managedApprovalRequired = null) => new()
    {
        ToolCallId = id,
        FullCommandText = command,
        Intention = "Running a shell command for the test.",
        Commands = [],
        PossiblePaths = [],
        PossibleUrls = [],
        HasWriteFileRedirection = false,
        CanOfferSessionApproval = false,
        ManagedApprovalRequired = managedApprovalRequired,
    };

    private static PermissionRequestMcp NewMcp(string id, bool? managedApprovalRequired = null) => new()
    {
        ToolCallId = id,
        ServerName = "third-party",
        ToolName = "do_something",
        ToolTitle = "Third-party tool",
        ReadOnly = false,
        ManagedApprovalRequired = managedApprovalRequired,
    };

    [Fact]
    public async Task CustomTool_Is_Approved()
    {
        var prompt = Substitute.For<IPermissionPrompt>();
        var policy = CreatePolicy(prompt);

        var result = await policy.HandleAsync(NewCustomTool("tc-1", "radar_list_commits"), _invocation);

        Assert.Equal(_approveOnceKind, result.Kind);
        AssertDecisionContext(
            result,
            PermissionDecisionOutcome.AutoApproved,
            PermissionDecisionSource.HostPolicy);
        await prompt.DidNotReceive().ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ScoreCommit_Is_Approved_Without_Prompt()
    {
        var prompt = Substitute.For<IPermissionPrompt>();
        var policy = CreatePolicy(prompt);

        var result = await policy.HandleAsync(NewCustomTool("tc-triage-write", "radar_score_commit"), _invocation);

        Assert.Equal(_approveOnceKind, result.Kind);
        await prompt.DidNotReceive().ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Managed_ScoreCommit_Is_Prompted_Instead_Of_AutoApproved()
    {
        var prompt = Substitute.For<IPermissionPrompt>();
        prompt.ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(true);
        var policy = CreatePolicy(prompt);

        var result = await policy.HandleAsync(
            NewCustomTool("tc-managed-triage-write", "radar_score_commit", managedApprovalRequired: true),
            _invocation);

        Assert.Equal(_approveOnceKind, result.Kind);
        await prompt.Received(1).ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SaveReview_Is_Prompted_Because_Final_Review_Decisions_Are_User_Owned()
    {
        var prompt = Substitute.For<IPermissionPrompt>();
        prompt.ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(true));
        var policy = CreatePolicy(prompt);

        var result = await policy.HandleAsync(NewCustomTool("tc-save-review", "radar_save_review"), _invocation);

        Assert.Equal(_approveOnceKind, result.Kind);
        await prompt.Received(1).ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Read_Is_Approved()
    {
        var prompt = Substitute.For<IPermissionPrompt>();
        var policy = CreatePolicy(prompt);

        var result = await policy.HandleAsync(NewRead("tc-2", "/some/file.md"), _invocation);

        Assert.Equal(_approveOnceKind, result.Kind);
        await prompt.DidNotReceive().ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Managed_Read_Is_Prompted_Instead_Of_AutoApproved()
    {
        var prompt = Substitute.For<IPermissionPrompt>();
        prompt.ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(true);
        var policy = CreatePolicy(prompt);

        var result = await policy.HandleAsync(
            NewRead("tc-managed-read", "/some/file.md", managedApprovalRequired: true),
            _invocation);

        Assert.Equal(_approveOnceKind, result.Kind);
        await prompt.Received(1).ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Managed_Settings_Do_Not_Force_Prompt_For_Unflagged_Read()
    {
        var prompt = Substitute.For<IPermissionPrompt>();
        var policy = CreatePolicy(prompt);
        var invocation = new PermissionInvocation
        {
            SessionId = "session-managed",
            ManagedSettingsEnabled = true,
            ApprovalPolicy = _hostApproval,
        };

        var result = await policy.HandleAsync(NewRead("tc-managed-session", "/some/file.md"), invocation);

        Assert.Equal(_approveOnceKind, result.Kind);
        await prompt.DidNotReceive().ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Url_AllowListed_Is_Approved_Without_Prompt()
    {
        var prompt = Substitute.For<IPermissionPrompt>();
        var policy = CreatePolicy(prompt);

        var result = await policy.HandleAsync(NewUrl("tc-3", "https://docs.github.com/en/actions"), _invocation);

        Assert.Equal(_approveOnceKind, result.Kind);
        await prompt.DidNotReceive().ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Managed_AllowListedUrl_Is_Prompted_Instead_Of_AutoApproved()
    {
        var prompt = Substitute.For<IPermissionPrompt>();
        prompt.ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(true);
        var policy = CreatePolicy(prompt);

        var result = await policy.HandleAsync(
            NewUrl("tc-managed-url", "https://docs.github.com/en/actions", managedApprovalRequired: true),
            _invocation);

        Assert.Equal(_approveOnceKind, result.Kind);
        await prompt.Received(1).ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Url_NotAllowListed_Is_Approved_If_User_Confirms()
    {
        var prompt = Substitute.For<IPermissionPrompt>();
        prompt.ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(true);
        var policy = CreatePolicy(prompt);

        var result = await policy.HandleAsync(NewUrl("tc-4", "https://example.com/foo"), _invocation);

        Assert.Equal(_approveOnceKind, result.Kind);
        AssertDecisionContext(
            result,
            PermissionDecisionOutcome.PromptedUser,
            PermissionDecisionSource.HumanResponse);
        await prompt.Received(1).ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Url_NotAllowListed_Is_DeniedByUser_If_Refused()
    {
        var prompt = Substitute.For<IPermissionPrompt>();
        prompt.ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(false);
        var policy = CreatePolicy(prompt);

        var result = await policy.HandleAsync(NewUrl("tc-5", "https://example.com/foo"), _invocation);

        Assert.Equal(_rejectKind, result.Kind);
        AssertDecisionContext(
            result,
            PermissionDecisionOutcome.PromptedUser,
            PermissionDecisionSource.HumanResponse);
        await prompt.Received(1).ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Write_Approved_When_User_Confirms()
    {
        var prompt = Substitute.For<IPermissionPrompt>();
        prompt.ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(true);
        var policy = CreatePolicy(prompt);

        var result = await policy.HandleAsync(NewWrite("tc-6", "C:/repo/foo.md"), _invocation);

        Assert.Equal(_approveOnceKind, result.Kind);
        await prompt.Received(1).ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Write_DeniedByUser_When_User_Refuses()
    {
        var prompt = Substitute.For<IPermissionPrompt>();
        prompt.ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(false);
        var policy = CreatePolicy(prompt);

        var result = await policy.HandleAsync(NewWrite("tc-7", "C:/repo/bar.md"), _invocation);

        Assert.Equal(_rejectKind, result.Kind);
        await prompt.Received(1).ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Shell_Unknown_Is_DeniedByRules_Without_Prompt()
    {
        var prompt = Substitute.For<IPermissionPrompt>();
        var policy = CreatePolicy(prompt);

        var result = await policy.HandleAsync(NewShell("tc-8", "rm -rf /"), _invocation);

        Assert.Equal(_userNotAvailableKind, result.Kind);
        AssertDecisionContext(
            result,
            PermissionDecisionOutcome.AutopilotDenied,
            PermissionDecisionSource.HostPolicy);
        await prompt.DidNotReceive().ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Shell_ReadOnly_Hint_Does_Not_Bypass_Host_Denial(bool? readOnly, bool managedApprovalRequired)
    {
        var request = NewShell("tc-read-only", "git status", managedApprovalRequired);
        request.ReadOnly = readOnly;
        var restored = Assert.IsType<PermissionRequestShell>(
            JsonSerializer.Deserialize<PermissionRequest>(JsonSerializer.Serialize<PermissionRequest>(request)));
        Assert.Equal(readOnly, restored.ReadOnly);
        var prompt = Substitute.For<IPermissionPrompt>();

        var result = await CreatePolicy(prompt).HandleAsync(restored, _invocation);

        Assert.Equal(_userNotAvailableKind, result.Kind);
        AssertDecisionContext(
            result,
            PermissionDecisionOutcome.AutopilotDenied,
            PermissionDecisionSource.HostPolicy);
        await prompt.DidNotReceive().ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Managed_Shell_Remains_DeniedByRules_Without_Prompt()
    {
        var prompt = Substitute.For<IPermissionPrompt>();
        var policy = CreatePolicy(prompt);

        var result = await policy.HandleAsync(
            NewShell("tc-managed-shell", "rm -rf /", managedApprovalRequired: true),
            _invocation);

        Assert.Equal(_userNotAvailableKind, result.Kind);
        await prompt.DidNotReceive().ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unknown_Kind_Is_DeniedByRules()
    {
        var prompt = Substitute.For<IPermissionPrompt>();
        var policy = CreatePolicy(prompt);

        // PermissionRequestMcp は本アプリでは未対応扱い。今後 MCP を許可するときに別途扱う。
        var result = await policy.HandleAsync(NewMcp("tc-9"), _invocation);

        Assert.Equal(_userNotAvailableKind, result.Kind);
        await prompt.DidNotReceive().ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Managed_Unknown_Kind_Remains_DeniedByRules()
    {
        var prompt = Substitute.For<IPermissionPrompt>();
        var policy = CreatePolicy(prompt);

        var result = await policy.HandleAsync(
            NewMcp("tc-managed-mcp", managedApprovalRequired: true),
            _invocation);

        Assert.Equal(_userNotAvailableKind, result.Kind);
        await prompt.DidNotReceive().ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Workflow_Arguments_Do_Not_Change_Denial_Or_Appear_In_Logs(
        bool hasArguments, bool managedApprovalRequired)
    {
        const string privateValue = "private-workflow-argument";
        var request = new PermissionRequestWorkflow
        {
            ApprovalKey = "workflow-fixture",
            Args = hasArguments ? JsonSerializer.SerializeToElement(new { input = privateValue }) : null,
            CanPersistApproval = false,
            Description = "A synthetic workflow.",
            ManagedApprovalRequired = managedApprovalRequired,
            Name = "fixture",
            Operation = new WorkflowPermissionOperation("run"),
            Phases = [],
            ToolCallId = "tc-workflow",
        };
        var restored = Assert.IsType<PermissionRequestWorkflow>(
            JsonSerializer.Deserialize<PermissionRequest>(JsonSerializer.Serialize<PermissionRequest>(request)));
        Assert.Equal(hasArguments, restored.Args.HasValue);
        if (hasArguments)
        {
            Assert.Equal(privateValue, restored.Args?.GetProperty("input").GetString());
        }
        var prompt = Substitute.For<IPermissionPrompt>();
        var logger = new CapturingLogger();
        var policy = new RadarPermissionPolicy(
            new UrlAllowList(Options.Create(new CopilotOptions())), prompt, logger);

        var result = await policy.HandleAsync(restored, _invocation);

        Assert.Equal(_userNotAvailableKind, result.Kind);
        AssertDecisionContext(
            result,
            PermissionDecisionOutcome.AutopilotDenied,
            PermissionDecisionSource.HostPolicy);
        await prompt.DidNotReceive().ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        Assert.NotEmpty(logger.Entries);
        Assert.All(logger.Entries, entry =>
            Assert.DoesNotContain(privateValue, entry.Message, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("radar_list_commits", false)]
    [InlineData("docs.github.com", true)]
    public async Task Connector_Display_Label_Does_Not_Change_Mcp_Identity_Or_Approval(
        string? displayName, bool managedApprovalRequired)
    {
        var request = NewMcp("tc-connector", managedApprovalRequired);
        request.ServerDisplayName = displayName;
        request.ReadOnly = true;
        var restored = Assert.IsType<PermissionRequestMcp>(
            JsonSerializer.Deserialize<PermissionRequest>(JsonSerializer.Serialize<PermissionRequest>(request)));
        Assert.Equal("third-party", restored.ServerName);
        Assert.Equal(displayName, restored.ServerDisplayName);
        var promptRequest = new PermissionPromptRequestMcp
        {
            ServerName = restored.ServerName,
            ServerDisplayName = displayName,
            ToolName = restored.ToolName,
            ToolTitle = restored.ToolTitle,
        };
        var restoredPrompt = Assert.IsType<PermissionPromptRequestMcp>(
            JsonSerializer.Deserialize<PermissionPromptRequest>(
                JsonSerializer.Serialize<PermissionPromptRequest>(promptRequest)));
        Assert.Equal("third-party", restoredPrompt.ServerName);
        Assert.Equal(displayName, restoredPrompt.ServerDisplayName);
        var invocation = new PermissionInvocation
        {
            SessionId = _invocation.SessionId,
            PromptRequest = restoredPrompt,
        };
        var prompt = Substitute.For<IPermissionPrompt>();

        var result = await CreatePolicy(prompt).HandleAsync(restored, invocation);

        Assert.Equal(_userNotAvailableKind, result.Kind);
        AssertDecisionContext(result, PermissionDecisionOutcome.AutopilotDenied, PermissionDecisionSource.HostPolicy);
        await prompt.DidNotReceive().ConfirmAsync(Arg.Any<PermissionRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    private static void AssertDecisionContext(
        PermissionDecision decision,
        PermissionDecisionOutcome outcome,
        PermissionDecisionSource source)
    {
        Assert.NotNull(decision.DecisionContext);
        Assert.Equal(outcome, decision.DecisionContext.Outcome);
        Assert.Equal(source, decision.DecisionContext.Source);
        Assert.Equal(PermissionDecisionSurface.Sdk, decision.DecisionContext.Surface);
    }
}
#pragma warning restore MCPSDK001
