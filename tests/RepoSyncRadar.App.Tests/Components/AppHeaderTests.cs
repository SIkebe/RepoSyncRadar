using Bunit;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using RepoSyncRadar.App.Auth;
using RepoSyncRadar.App.Components;
using RepoSyncRadar.App.Copilot;
using RepoSyncRadar.App.Settings;
using RepoSyncRadar.App.Updates;
using RepoSyncRadar.Core.Data;
using RepoSyncRadar.Core.Models;
using RepoSyncRadar.Core.Services;
using Xunit;

namespace RepoSyncRadar.App.Tests.Components;

/// <summary>
/// bUnit tests for <see cref="AppHeader"/>. Verifies auth state gates the
/// Triage button, settings panel content renders when opened, and Triage drives
/// <see cref="ICopilotAgent.RunMorningTriageAsync"/> + republishes through
/// <see cref="IReviewBroadcaster"/> so Sidebar / CommitList refresh themselves.
/// </summary>
[Collection("Localization")]
public sealed class AppHeaderTests
{
    [Fact]
    public void Renders_SignedIn_State_With_Enabled_Triage()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));

        var sp = BuildServices(session, out _, out _);
        using var ctx = new Bunit.BunitContext();

        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        Assert.Contains("app-header", cut.Find("[data-testid=\"app-header\"]").ClassList);
        Assert.Empty(cut.FindAll("[data-testid=\"app-header-signout\"]"));
        Assert.Empty(cut.FindAll("[data-testid=\"app-header-login\"]"));
        Assert.False(cut.Find("[data-testid=\"app-header-sync\"]").HasAttribute("disabled"));
        Assert.Equal("Triage", cut.Find("[data-testid=\"app-header-sync\"]").TextContent.Trim());
    }

    [Fact]
    public void Renders_NotSignedIn_State_With_Disabled_Triage()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.NotSignedIn));

        var sp = BuildServices(session, out _, out _);
        using var ctx = new Bunit.BunitContext();

        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        Assert.Empty(cut.FindAll("[data-testid=\"app-header-signin\"]"));
        Assert.True(cut.Find("[data-testid=\"app-header-sync\"]").HasAttribute("disabled"));
    }

    [Fact]
    public void Renders_NotConfigured_State_With_Disabled_Triage()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.NotConfigured));

        var sp = BuildServices(session, out _, out _);
        using var ctx = new Bunit.BunitContext();

        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        Assert.Empty(cut.FindAll("[data-testid=\"app-header-config-hint\"]"));
        Assert.True(cut.Find("[data-testid=\"app-header-sync\"]").HasAttribute("disabled"));
    }

    [Fact]
    public void Renders_App_Version_Chip_From_VersionProvider()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.NotSignedIn));

        var versionProvider = Substitute.For<IAppVersionProvider>();
        versionProvider.DisplayVersion.Returns("1.2.3-test");

        var sp = BuildServices(session, out _, out _, versionProvider: versionProvider);
        using var ctx = new Bunit.BunitContext();

        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        var chip = cut.Find("[data-testid=\"app-header-version\"]");
        Assert.Equal("v1.2.3-test", chip.TextContent.Trim());
        Assert.Equal("1.2.3-test", chip.GetAttribute("title"));
    }

    [Fact]
    public void Renders_Fallback_Version_Chip_When_VersionProvider_Missing()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.NotSignedIn));

        var sp = BuildServices(session, out _, out _);
        using var ctx = new Bunit.BunitContext();

        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        // No IAppVersionProvider registered → header should still render a chip
        // with the static "0.0.0" default rather than crashing.
        var chip = cut.Find("[data-testid=\"app-header-version\"]");
        Assert.StartsWith("v", chip.TextContent.Trim(), StringComparison.Ordinal);
    }

    [Fact]
    public void Triage_Button_Calls_Agent_And_Publishes_Broadcaster()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));

        var sp = BuildServices(session, out var agent, out var broadcaster);
        agent
            .RunMorningTriageAsync(Arg.Any<IProgress<string>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new IngestionReport(Total: 3, Inserted: 2, Skipped: 1)));

        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Find("[data-testid=\"app-header-sync\"]").Click();

        agent.Received(1).RunMorningTriageAsync(Arg.Any<IProgress<string>?>(), Arg.Any<CancellationToken>());
        broadcaster.Received(1).Publish();
        Assert.Contains("新規 2", cut.Find("[data-testid=\"app-header-last-sync\"]").TextContent);
    }

    [Fact]
    public void Triage_Completion_Warns_When_Unscored_Items_Remain()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));

        var sp = BuildServices(session, out var agent, out _);
        agent
            .RunMorningTriageAsync(Arg.Any<IProgress<string>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new IngestionReport(Total: 50, Inserted: 0, Skipped: 50)
            {
                RemainingUnscoredCommitCount = 55,
            }));

        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Find("[data-testid=\"app-header-sync\"]").Click();

        cut.WaitForAssertion(() =>
        {
            var status = cut.Find("[data-testid=\"app-header-triage-status\"]");
            Assert.Contains("未採点が 55 件残っています", status.TextContent, StringComparison.Ordinal);
            Assert.Contains("再実行", status.TextContent, StringComparison.Ordinal);
            Assert.Contains("app-header-warning-text", status.ClassList);
            Assert.Equal("status", status.GetAttribute("role"));
            Assert.Equal("polite", status.GetAttribute("aria-live"));
        });
    }

    [Fact]
    public void Preflight_Button_Shows_ReadOnly_Summary()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));

        var sp = BuildServices(session, out var agent, out _);
        agent
            .BuildMorningTriagePreflightAsync(true, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(MakePreflightSummary(TriagePreflightGitHubEstimateStatus.Succeeded)));

        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Find("[data-testid=\"app-header-triage-preflight\"]").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("5", cut.Find("[data-testid=\"app-header-triage-preflight-candidate-prs\"]").TextContent, StringComparison.Ordinal);
            Assert.Contains("7", cut.Find("[data-testid=\"app-header-triage-preflight-new-commits\"]").TextContent, StringComparison.Ordinal);
            Assert.Contains("3 / 50", NormalizeText(cut.Find("[data-testid=\"app-header-triage-preflight-scoring-targets\"]").TextContent), StringComparison.Ordinal);
            Assert.False(cut.Find("[data-testid=\"app-header-triage-preflight-run\"]").HasAttribute("disabled"));
        });
        agent.Received(1).BuildMorningTriagePreflightAsync(true, Arg.Any<CancellationToken>());
        agent.DidNotReceive().RunMorningTriageAsync(Arg.Any<IProgress<string>?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Preflight_When_SignedOut_Shows_Local_Counts_Without_GitHub_Estimate()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.NotSignedIn));

        var sp = BuildServices(session, out var agent, out _);
        agent
            .BuildMorningTriagePreflightAsync(false, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(MakePreflightSummary(TriagePreflightGitHubEstimateStatus.Skipped)));

        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Find("[data-testid=\"app-header-triage-preflight\"]").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.NotNull(cut.Find("[data-testid=\"app-header-triage-preflight-external-skipped\"]"));
            Assert.Contains("2", cut.Find("[data-testid=\"app-header-triage-preflight-unscored\"]").TextContent, StringComparison.Ordinal);
            Assert.True(cut.Find("[data-testid=\"app-header-triage-preflight-run\"]").HasAttribute("disabled"));
            Assert.True(cut.Find("[data-testid=\"app-header-sync\"]").HasAttribute("disabled"));
        });
        agent.Received(1).BuildMorningTriagePreflightAsync(false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Preflight_Refreshes_Auth_State_Before_GitHub_Estimate()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult(GitHubAuthState.SignedIn),
                Task.FromResult(GitHubAuthState.NotSignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));

        var sp = BuildServices(session, out var agent, out _);
        agent
            .BuildMorningTriagePreflightAsync(false, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(MakePreflightSummary(TriagePreflightGitHubEstimateStatus.Skipped)));

        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        Assert.False(cut.Find("[data-testid=\"app-header-triage-preflight\"]").HasAttribute("disabled"));
        cut.Find("[data-testid=\"app-header-triage-preflight\"]").Click();

        cut.WaitForAssertion(() =>
            Assert.NotNull(cut.Find("[data-testid=\"app-header-triage-preflight-external-skipped\"]")));
        agent.Received(1).BuildMorningTriagePreflightAsync(false, Arg.Any<CancellationToken>());
        agent.DidNotReceive().BuildMorningTriagePreflightAsync(true, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Preflight_GitHub_Failure_Still_Allows_Triage_Run()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));

        var sp = BuildServices(session, out var agent, out var broadcaster);
        agent
            .BuildMorningTriagePreflightAsync(true, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(MakePreflightSummary(TriagePreflightGitHubEstimateStatus.Failed)));
        agent
            .RunMorningTriageAsync(Arg.Any<IProgress<string>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new IngestionReport(Total: 1, Inserted: 1, Skipped: 0)));

        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Find("[data-testid=\"app-header-triage-preflight\"]").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("rate limit", cut.Find("[data-testid=\"app-header-triage-preflight-external-failed\"]").TextContent, StringComparison.Ordinal);
            Assert.False(cut.Find("[data-testid=\"app-header-triage-preflight-run\"]").HasAttribute("disabled"));
        });

        cut.Find("[data-testid=\"app-header-triage-preflight-run\"]").Click();

        agent.Received(1).RunMorningTriageAsync(Arg.Any<IProgress<string>?>(), Arg.Any<CancellationToken>());
        broadcaster.Received(1).Publish();
    }

    [Fact]
    public void Preflight_Close_Dismisses_Summary_Without_Running_Triage()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));

        var sp = BuildServices(session, out var agent, out _);
        agent
            .BuildMorningTriagePreflightAsync(true, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(MakePreflightSummary(TriagePreflightGitHubEstimateStatus.Succeeded)));

        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Find("[data-testid=\"app-header-triage-preflight\"]").Click();
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-testid=\"app-header-triage-preflight-panel\"]")));
        cut.Find("[data-testid=\"app-header-triage-preflight-close\"]").Click();

        Assert.Empty(cut.FindAll("[data-testid=\"app-header-triage-preflight-panel\"]"));
        agent.DidNotReceive().RunMorningTriageAsync(Arg.Any<IProgress<string>?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Triage_Progress_Is_Rendered_While_Agent_Is_Running()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));

        var gate = new TaskCompletionSource<IngestionReport>();
        var sp = BuildServices(session, out var agent, out _);
        agent
            .RunMorningTriageAsync(Arg.Any<IProgress<string>?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.Arg<IProgress<string>?>()?.Report("未確認コミットをスコアリング中: 対象 5 件 / 分析 3 / 5 件 / スコア保存 2 / 5 件 (abc12345)");
                return gate.Task;
            });

        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Find("[data-testid=\"app-header-sync\"]").Click();

        cut.WaitForAssertion(() =>
        {
            var statusElement = cut.Find("[data-testid=\"app-header-triage-status\"]");
            var status = statusElement.TextContent;
            Assert.Equal("status", statusElement.GetAttribute("role"));
            Assert.Equal("polite", statusElement.GetAttribute("aria-live"));
            Assert.Equal("true", statusElement.GetAttribute("aria-atomic"));
            Assert.DoesNotContain("未確認コミットをスコアリング中", status, StringComparison.Ordinal);
            Assert.Equal("作業 Copilot の判定結果を保存中", NormalizeText(cut.Find("[data-testid=\"app-header-triage-current\"]").TextContent));
            Assert.Equal("対象 5 件", NormalizeText(cut.Find("[data-testid=\"app-header-triage-target\"]").TextContent));
            Assert.Equal("分析済み 3 / 5 件", NormalizeText(cut.Find("[data-testid=\"app-header-triage-analyzed\"]").TextContent));
            Assert.Equal("保存済み 2 / 5 件", NormalizeText(cut.Find("[data-testid=\"app-header-triage-saved\"]").TextContent));
            Assert.Equal("コミット abc12345", NormalizeText(cut.Find("[data-testid=\"app-header-triage-reference\"]").TextContent));
            Assert.DoesNotContain("Copilot 分析中", status, StringComparison.Ordinal);
            Assert.Contains("経過", cut.Find("[data-testid=\"app-header-triage-elapsed\"]").TextContent, StringComparison.Ordinal);
        });

        gate.SetResult(new IngestionReport(Total: 1, Inserted: 1, Skipped: 0));
        cut.WaitForAssertion(() =>
            Assert.Contains("Triage 完了", cut.Find("[data-testid=\"app-header-triage-status\"]").TextContent));
    }

    [Fact]
    public void Triage_Progress_Is_Structured_When_Agent_Reports_Analysis_Phase()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));

        var gate = new TaskCompletionSource<IngestionReport>();
        var sp = BuildServices(session, out var agent, out _);
        agent
            .RunMorningTriageAsync(Arg.Any<IProgress<string>?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.Arg<IProgress<string>?>()?.Report("今回の未スコア未確認コミットを分析中: 対象 15 件 / 分析 1 / 15 件 / スコア保存 0 / 15 件 (e4361356)");
                return gate.Task;
            });

        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Find("[data-testid=\"app-header-sync\"]").Click();

        cut.WaitForAssertion(() =>
        {
            var status = NormalizeText(cut.Find("[data-testid=\"app-header-triage-status\"]").TextContent);
            Assert.StartsWith("作業 Copilot が 1 / 15 件目を分析中 経過", status, StringComparison.Ordinal);
            Assert.DoesNotContain("進行中 経過", status, StringComparison.Ordinal);
            Assert.DoesNotContain("今回の未スコア未確認コミットを分析中", status, StringComparison.Ordinal);
            Assert.Equal("対象 15 件", NormalizeText(cut.Find("[data-testid=\"app-header-triage-target\"]").TextContent));
            Assert.Equal("分析済み 1 / 15 件", NormalizeText(cut.Find("[data-testid=\"app-header-triage-analyzed\"]").TextContent));
            Assert.Equal("保存済み 0 / 15 件", NormalizeText(cut.Find("[data-testid=\"app-header-triage-saved\"]").TextContent));
            Assert.Equal("コミット e4361356", NormalizeText(cut.Find("[data-testid=\"app-header-triage-reference\"]").TextContent));
        });

        gate.SetResult(new IngestionReport(Total: 1, Inserted: 1, Skipped: 0));
    }

    [Fact]
    public void Triage_Progress_Is_Structured_When_Agent_Reports_Ingestion_Phase()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));

        var gate = new TaskCompletionSource<IngestionReport>();
        var sp = BuildServices(session, out var agent, out _);
        agent
            .RunMorningTriageAsync(Arg.Any<IProgress<string>?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.Arg<IProgress<string>?>()?.Report("未確認コミットを取り込み中: 新規 10 / 取得 12 件 (e760b391)");
                return gate.Task;
            });

        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Find("[data-testid=\"app-header-sync\"]").Click();

        cut.WaitForAssertion(() =>
        {
            var status = NormalizeText(cut.Find("[data-testid=\"app-header-triage-status\"]").TextContent);
            Assert.StartsWith("作業 未確認コミットを取り込み中 経過", status, StringComparison.Ordinal);
            Assert.DoesNotContain("未確認コミットを取り込み中:", status, StringComparison.Ordinal);
            Assert.Equal("新規 10 件", NormalizeText(cut.Find("[data-testid=\"app-header-triage-inserted\"]").TextContent));
            Assert.Equal("取得 12 件", NormalizeText(cut.Find("[data-testid=\"app-header-triage-fetched\"]").TextContent));
            Assert.Equal("コミット e760b391", NormalizeText(cut.Find("[data-testid=\"app-header-triage-reference\"]").TextContent));
        });

        gate.SetResult(new IngestionReport(Total: 12, Inserted: 10, Skipped: 0));
    }

    [Fact]
    public void Triage_Progress_Uses_Label_Chips_For_Generic_Busy_Status()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));

        var gate = new TaskCompletionSource<IngestionReport>();
        var sp = BuildServices(session, out var agent, out _);
        agent
            .RunMorningTriageAsync(Arg.Any<IProgress<string>?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.Arg<IProgress<string>?>()?.Report("取り込み完了: 取得 12 / 新規 10 / スキップ 2");
                return gate.Task;
            });

        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Find("[data-testid=\"app-header-sync\"]").Click();

        cut.WaitForAssertion(() =>
        {
            var status = NormalizeText(cut.Find("[data-testid=\"app-header-triage-status\"]").TextContent);
            Assert.StartsWith("作業 未確認コミットを取り込み中 経過", status, StringComparison.Ordinal);
            Assert.Equal("取得 12 件", NormalizeText(cut.Find("[data-testid=\"app-header-triage-fetched\"]").TextContent));
            Assert.Equal("新規 10 件", NormalizeText(cut.Find("[data-testid=\"app-header-triage-inserted\"]").TextContent));
            Assert.Equal("スキップ 2 件", NormalizeText(cut.Find("[data-testid=\"app-header-triage-skipped\"]").TextContent));
        });

        gate.SetResult(new IngestionReport(Total: 12, Inserted: 10, Skipped: 2));
    }

    [Theory]
    [InlineData("Repo sync PR を取得しています…", "作業 Repo sync PR を取得中 経過")]
    [InlineData("Copilot セッションを準備しています…", "作業 Copilot セッションを準備中 経過")]
    public void Triage_Progress_Uses_Current_Work_Label_For_Busy_Status_Without_Counts(
        string progressMessage,
        string expectedPrefix)
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));

        var gate = new TaskCompletionSource<IngestionReport>();
        var sp = BuildServices(session, out var agent, out _);
        agent
            .RunMorningTriageAsync(Arg.Any<IProgress<string>?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.Arg<IProgress<string>?>()?.Report(progressMessage);
                return gate.Task;
            });

        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Find("[data-testid=\"app-header-sync\"]").Click();

        cut.WaitForAssertion(() =>
        {
            var status = NormalizeText(cut.Find("[data-testid=\"app-header-triage-status\"]").TextContent);
            Assert.StartsWith(expectedPrefix, status, StringComparison.Ordinal);
            Assert.DoesNotContain(progressMessage, status, StringComparison.Ordinal);
        });

        gate.SetResult(new IngestionReport(Total: 0, Inserted: 0, Skipped: 0));
    }

    [Theory]
    [InlineData(null, "network down")]
    [InlineData(CopilotModelFailureKind.RateLimited, "レート制限")]
    [InlineData(CopilotModelFailureKind.EmptyTurn, "表示可能な出力")]
    [InlineData(CopilotModelFailureKind.StaticContextBlocked, "コンテキスト枠")]
    public void Triage_Failure_Shows_Error_Without_Publishing_Broadcaster(
        CopilotModelFailureKind? failureKind, string expectedMessage)
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));

        var sp = BuildServices(session, out var agent, out var broadcaster);
        agent
            .RunMorningTriageAsync(Arg.Any<IProgress<string>?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(failureKind is { } kind
                ? new CopilotModelFailureException(kind, new InvalidOperationException("private-model-details"))
                : new InvalidOperationException("network down"));

        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Find("[data-testid=\"app-header-sync\"]").Click();

        var err = cut.Find("[data-testid=\"app-header-error\"]");
        Assert.Contains("Triage 失敗", err.TextContent);
        Assert.Contains(expectedMessage, err.TextContent);
        Assert.DoesNotContain("private-model-details", err.TextContent, StringComparison.Ordinal);
        broadcaster.DidNotReceive().Publish();
    }

    [Fact]
    public void Renders_SignedIn_State_Without_Account_Controls_In_Header()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(null));

        var sp = BuildServices(session, out _, out _);
        using var ctx = new Bunit.BunitContext();

        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        Assert.Empty(cut.FindAll("[data-testid=\"app-header-login\"]"));
        Assert.False(cut.Find("[data-testid=\"app-header-sync\"]").HasAttribute("disabled"));
    }

    [Fact]
    public void Settings_Open_Hides_Triage_And_Work_Activity_From_Header()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));
        var usageTracker = new CopilotUsageTracker();
        usageTracker.Record(new CopilotUsageRecord(
            new DateTimeOffset(2026, 5, 18, 10, 0, 0, TimeSpan.Zero),
            "session-1",
            SessionPurpose.Triage.ToString(),
            "gpt-5",
            "api-1",
            1000,
            200,
            0,
            0,
            0,
            null,
            null));

        var sp = BuildServices(session, out var agent, out _, usageTracker: usageTracker);
        agent
            .RunMorningTriageAsync(Arg.Any<IProgress<string>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new IngestionReport(Total: 3, Inserted: 2, Skipped: 1)));
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));
        cut.Find("[data-testid=\"app-header-sync\"]").Click();
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-testid=\"app-header-last-sync\"]")));

        cut.Render(parameters => parameters.Add(header => header.SettingsOpen, true));

        Assert.NotNull(cut.Find("[data-testid=\"settings-panel\"]"));
        Assert.Empty(cut.FindAll("[data-testid=\"app-header-sync\"]"));
        Assert.Empty(cut.FindAll("[data-testid=\"app-header-last-sync\"]"));
        Assert.Empty(cut.FindAll("[data-testid=\"app-header-triage-status\"]"));
        Assert.Empty(cut.FindAll("[data-testid=\"app-header-copilot-usage\"]"));
        Assert.NotNull(cut.Find("[data-testid=\"app-header-version\"]"));
    }

    [Fact]
    public void Settings_Opens_General_And_Defers_Section_Content()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));
        var repo = Substitute.For<IRadarRepository>();
        repo.GetIgnoreRulesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<IgnoreRule>>([]));

        var sp = BuildServices(session, out _, out _, repo);
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Render(parameters => parameters.Add(header => header.SettingsOpen, true));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("true", cut.Find("[data-testid=\"settings-section-nav-general\"]").GetAttribute("aria-current"));
            Assert.NotNull(cut.Find("[data-testid=\"settings-display-language-section\"]"));
            Assert.NotNull(cut.Find("[data-testid=\"settings-default-theme-section\"]"));
            Assert.Empty(cut.FindAll("[data-testid=\"settings-local-appsettings\"]"));
            Assert.Empty(cut.FindAll("[data-testid=\"settings-check-updates\"]"));
            Assert.Empty(cut.FindAll("[data-testid=\"settings-third-party-notices\"]"));
            Assert.Empty(cut.FindAll("[data-testid=\"settings-third-party-license-text\"]"));
        });

        SelectSettingsSection(cut, "settings-section-nav-app-settings");
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-testid=\"settings-local-appsettings\"]")));

        SelectSettingsSection(cut, "settings-section-nav-automation");
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-testid=\"settings-check-updates\"]")));

        SelectSettingsSection(cut, "settings-section-nav-legal-about");
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("true", cut.Find("[data-testid=\"settings-section-nav-legal-about\"]").GetAttribute("aria-current"));
            Assert.NotNull(cut.Find("[data-testid=\"settings-third-party-notices\"]"));
            Assert.NotEmpty(cut.FindAll("[data-testid=\"settings-third-party-license-text\"]"));
        });
    }

    [Fact]
    public void Settings_Button_Loads_And_Renders_Ignore_Rules()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));
        var repo = Substitute.For<IRadarRepository>();
        repo.GetIgnoreRulesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<IgnoreRule>>([
                new IgnoreRule
                {
                    Pattern = "content/copilot/**",
                    Reason = "ignore-directory",
                    CreatedAt = new DateTime(2026, 5, 14, 9, 0, 0, DateTimeKind.Utc),
                },
                new IgnoreRule
                {
                    Pattern = "data/release-notes/**",
                    Reason = "noisy",
                    CreatedAt = new DateTime(2026, 5, 13, 9, 0, 0, DateTimeKind.Utc),
                },
            ]));

        var sp = BuildServices(session, out _, out _, repo);
        repo.GetBoostRulesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<BoostRule>>([]));
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Render(parameters => parameters.Add(header => header.SettingsOpen, true));
        SelectSettingsSection(cut, "settings-section-nav-automation");

        cut.WaitForAssertion(() =>
        {
            Assert.NotNull(cut.Find("[data-testid=\"settings-panel\"]"));
            Assert.DoesNotContain("無視リストを更新", cut.Find(".app-settings-header").TextContent, StringComparison.Ordinal);
            Assert.Equal(
                "無視リストを更新",
                cut.Find("[data-testid=\"settings-ignore-rules\"] [data-testid=\"settings-refresh-ignore-rules\"]").TextContent.Trim());
            var patterns = cut.FindAll("[data-testid=\"settings-ignore-rule-pattern\"]")
                .Select(static node => node.TextContent)
                .ToArray();
            Assert.Equal(["content/copilot/**", "data/release-notes/**"], patterns);
            Assert.Contains("ignore-directory", cut.Find("[data-testid=\"settings-ignore-rule-reason\"]").TextContent);
        });
        repo.Received(1).GetIgnoreRulesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Settings_Shows_Empty_State_When_No_Boost_Rules_Exist()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));
        var repo = Substitute.For<IRadarRepository>();
        repo.GetIgnoreRulesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<IgnoreRule>>([]));

        var sp = BuildServices(session, out _, out _, repo);
        repo.GetBoostRulesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<BoostRule>>([]));
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Render(parameters => parameters.Add(header => header.SettingsOpen, true));
        SelectSettingsSection(cut, "settings-section-nav-automation");

        cut.WaitForAssertion(() =>
        {
            Assert.Contains(
                "ブーストルールはまだ設定されていません",
                cut.Find("[data-testid=\"settings-boost-rules-empty\"]").TextContent,
                StringComparison.Ordinal);
            Assert.Empty(cut.FindAll("[data-testid=\"settings-boost-rule-registration\"]"));
            Assert.Empty(cut.FindAll("[data-testid=\"settings-add-boost-rule\"]"));
        });
    }

    [Fact]
    public void Settings_Delete_Selected_Boost_Rules_Removes_Multiple_Rows()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));
        var rules = new List<BoostRule>
        {
            new()
            {
                Pattern = "content/copilot/**",
                Delta = 2,
                Reason = "important",
                CreatedAt = new DateTime(2026, 5, 14, 9, 0, 0, DateTimeKind.Utc),
            },
            new()
            {
                Pattern = "data/release-notes/**",
                Delta = -1,
                Reason = "noisy",
                CreatedAt = new DateTime(2026, 5, 13, 9, 0, 0, DateTimeKind.Utc),
            },
            new()
            {
                Pattern = "content/actions/**",
                Delta = 1,
                Reason = "keep",
                CreatedAt = new DateTime(2026, 5, 12, 9, 0, 0, DateTimeKind.Utc),
            },
        };
        var repo = Substitute.For<IRadarRepository>();
        repo.GetIgnoreRulesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<IgnoreRule>>([]));
        repo.DeleteBoostRulesAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var patterns = call.Arg<IEnumerable<string>>().ToHashSet(StringComparer.Ordinal);
                return rules.RemoveAll(rule => patterns.Contains(rule.Pattern));
            });

        var sp = BuildServices(session, out _, out _, repo);
        repo.GetBoostRulesAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<BoostRule>>(rules.ToArray()));
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Render(parameters => parameters.Add(header => header.SettingsOpen, true));
        SelectSettingsSection(cut, "settings-section-nav-automation");
        cut.WaitForAssertion(() => Assert.Equal(3, cut.FindAll("[data-testid=\"settings-boost-rule\"]").Count));
        cut.FindAll("[data-testid=\"settings-boost-rule-select\"]")[0].Change(true);
        cut.FindAll("[data-testid=\"settings-boost-rule-select\"]")[2].Change(true);
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("2 件選択中", cut.Find("[data-testid=\"settings-boost-rules-selected-count\"]").TextContent, StringComparison.Ordinal);
            Assert.False(cut.Find("[data-testid=\"settings-delete-selected-boost-rules\"]").HasAttribute("disabled"));
        });

        cut.Find("[data-testid=\"settings-delete-selected-boost-rules\"]").Click();

        cut.WaitForAssertion(() =>
        {
            var pattern = Assert.Single(cut.FindAll("[data-testid=\"settings-boost-rule-pattern\"]"));
            Assert.Equal("data/release-notes/**", pattern.TextContent);
            Assert.Contains("2 件のブーストルールを削除", cut.Find("[data-testid=\"settings-boost-rules-delete-status\"]").TextContent, StringComparison.Ordinal);
            Assert.Contains("0 件選択中", cut.Find("[data-testid=\"settings-boost-rules-selected-count\"]").TextContent, StringComparison.Ordinal);
        });
        var expectedPatterns = new[]
        {
            "content/copilot/**",
            "content/actions/**",
        };
        repo.Received(1).DeleteBoostRulesAsync(
            Arg.Is<IEnumerable<string>>(patterns => patterns.SequenceEqual(expectedPatterns)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Settings_Renders_Copilot_Token_Usage_And_Reset()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));
        var usageTracker = new CopilotUsageTracker();
        usageTracker.Record(new CopilotUsageRecord(
            new DateTimeOffset(2026, 5, 18, 10, 0, 0, TimeSpan.Zero),
            "session-1",
            SessionPurpose.Triage.ToString(),
            "gpt-5",
            "api-1",
            1200,
            340,
            60,
            20,
            10,
            0.0042,
            123_000_000));

        var sp = BuildServices(session, out _, out _, usageTracker: usageTracker);
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        Assert.Contains("0.1230", cut.Find("[data-testid=\"app-header-copilot-usage\"]").TextContent);

        cut.Render(parameters => parameters.Add(header => header.SettingsOpen, true));
        SelectSettingsSection(cut, "settings-section-nav-automation");

        var summary = cut.Find("[data-testid=\"settings-copilot-usage-summary\"]").TextContent;
        Assert.Contains("AI Credits0.1230 credits", summary, StringComparison.Ordinal);
        Assert.Contains("Premium Request コスト0.004200 PR", summary, StringComparison.Ordinal);
        Assert.Contains("合計1,600 tokens", summary, StringComparison.Ordinal);
        Assert.Contains("入力1,200 tokens", summary, StringComparison.Ordinal);
        Assert.Contains("出力340 tokens", summary, StringComparison.Ordinal);
        Assert.Contains("推論60 tokens", summary, StringComparison.Ordinal);
        var lastUsage = cut.Find("[data-testid=\"settings-copilot-usage-last\"]").TextContent;
        Assert.Contains("Triage", lastUsage, StringComparison.Ordinal);
        Assert.Contains("0.1230 credits", lastUsage, StringComparison.Ordinal);
        Assert.Contains("1,600 tokens", lastUsage, StringComparison.Ordinal);
        Assert.Contains("123,000,000 nano AIU", cut.Find("[data-testid=\"settings-copilot-usage-aiu\"]").TextContent);

        cut.Find("[data-testid=\"settings-copilot-usage-reset\"]").Click();

        Assert.Empty(cut.FindAll("[data-testid=\"app-header-copilot-usage\"]"));
        Assert.NotNull(cut.Find("[data-testid=\"settings-copilot-usage-empty\"]"));
    }

    [Theory]
    [InlineData(0, false, "0 tokens")]
    [InlineData(0, true, "未報告または不明")]
    [InlineData(20, true, "少なくとも 20 tokens")]
    public void Settings_Distinguishes_Reported_And_Unreported_Cache_Reads(
        double reported, bool includeUnreported, string expected)
    {
        var session = Substitute.For<IGitHubAuthSession>();
        var usageTracker = new CopilotUsageTracker();
        var record = new CopilotUsageRecord(
            DateTimeOffset.UnixEpoch, "session-1", "Triage", "gpt-test", "reported",
            100, 0, 0, reported, 0, null, null);
        usageTracker.Record(record);
        if (includeUnreported)
        {
            usageTracker.Record(record with { ApiCallId = "unreported", CacheReadTokens = null });
        }

        var sp = BuildServices(session, out _, out _, usageTracker: usageTracker);
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));
        cut.Render(parameters => parameters.Add(header => header.SettingsOpen, true));
        SelectSettingsSection(cut, "settings-section-nav-automation");

        Assert.Equal(expected, cut.Find("[data-testid=\"settings-copilot-cache-read\"]").TextContent);
    }

    [Fact]
    public void Header_Makes_Missing_Ai_Credits_Explicit()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));
        var usageTracker = new CopilotUsageTracker();
        usageTracker.Record(new CopilotUsageRecord(
            new DateTimeOffset(2026, 5, 18, 10, 0, 0, TimeSpan.Zero),
            "session-1",
            SessionPurpose.Triage.ToString(),
            "gpt-5",
            "api-1",
            1000,
            200,
            0,
            0,
            0,
            null,
            null));

        var sp = BuildServices(session, out _, out _, usageTracker: usageTracker);
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        var usage = cut.Find("[data-testid=\"app-header-copilot-usage\"]").TextContent;
        Assert.Contains("AI Credits 未報告", usage, StringComparison.Ordinal);
        Assert.Contains("1,200 tokens", usage, StringComparison.Ordinal);
    }

    [Fact]
    public void Settings_Renders_Beta4_Session_Usage_Metrics()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));
        var usageTracker = new CopilotUsageTracker();
        usageTracker.RecordSessionMetrics(new CopilotSessionUsageMetrics(
            new DateTimeOffset(2026, 5, 18, 10, 0, 0, TimeSpan.Zero),
            "session-1",
            SessionPurpose.Triage.ToString(),
            "gpt-5",
            1000,
            220,
            30,
            40,
            10,
            250_000_000,
            2.5,
            3,
            700,
            180,
            []));

        var sp = BuildServices(session, out _, out _, usageTracker: usageTracker);
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Render(parameters => parameters.Add(header => header.SettingsOpen, true));
        SelectSettingsSection(cut, "settings-section-nav-automation");

        var summary = cut.Find("[data-testid=\"settings-copilot-usage-summary\"]").TextContent;
        Assert.Contains("AI Credits0.2500 credits", summary, StringComparison.Ordinal);
        Assert.Contains("Premium Request コスト2.50 PR", summary, StringComparison.Ordinal);
        Assert.Contains("Premium Requests3 requests", summary, StringComparison.Ordinal);
        Assert.Equal("少なくとも 40 tokens", cut.Find("[data-testid=\"settings-copilot-cache-read\"]").TextContent);
        var metrics = cut.Find("[data-testid=\"settings-copilot-usage-session-metrics\"]").TextContent;
        Assert.Contains("gpt-5", metrics, StringComparison.Ordinal);
        Assert.Contains("3 requests", metrics, StringComparison.Ordinal);
        Assert.Contains("last call 700 tokens in, 180 tokens out", metrics, StringComparison.Ordinal);
    }

    [Fact]
    public void Header_And_Settings_Warn_When_Copilot_Model_Fallback_Is_Active()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));
        var fallbackTracker = new CopilotModelFallbackTracker();
        fallbackTracker.RecordFallback(SessionPurpose.Adoption, "gpt-5.6-luna", "claude-sonnet-5");

        var sp = BuildServices(session, out _, out _, modelFallbackTracker: fallbackTracker);
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        var header = cut.Find("[data-testid=\"app-header-copilot-model-fallback\"]");
        Assert.Contains("gpt-5.6-luna → claude-sonnet-5", header.TextContent, StringComparison.Ordinal);
        Assert.Contains("app-header-warning-text", header.ClassName, StringComparison.Ordinal);
        Assert.Contains("推論レベル", header.GetAttribute("title"), StringComparison.Ordinal);

        cut.Render(parameters => parameters.Add(h => h.SettingsOpen, true));
        SelectSettingsSection(cut, "settings-section-nav-automation");

        Assert.Empty(cut.FindAll("[data-testid=\"app-header-copilot-model-fallback\"]"));
        var detail = cut.Find("[data-testid=\"settings-copilot-model-fallback\"]").TextContent;
        Assert.Contains("Adoption", detail, StringComparison.Ordinal);
        Assert.Contains("既定モデル gpt-5.6-luna", detail, StringComparison.Ordinal);
        Assert.Contains("代替モデル claude-sonnet-5", detail, StringComparison.Ordinal);
        Assert.Contains("再起動", detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Header_Shows_Copilot_Model_Fallback_Recorded_After_Render()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));
        var fallbackTracker = new CopilotModelFallbackTracker();

        var sp = BuildServices(session, out _, out _, modelFallbackTracker: fallbackTracker);
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        Assert.Empty(cut.FindAll("[data-testid=\"app-header-copilot-model-fallback\"]"));

        fallbackTracker.RecordFallback(SessionPurpose.Triage, "gpt-5.6-luna", "gpt-5-mini");

        cut.WaitForAssertion(() => Assert.Contains(
            "gpt-5.6-luna → gpt-5-mini",
            cut.Find("[data-testid=\"app-header-copilot-model-fallback\"]").TextContent,
            StringComparison.Ordinal));
    }

    [Fact]
    public void Settings_Delete_Ignore_Rule_Removes_Single_Row_And_Refreshes_List()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));
        var rules = new List<IgnoreRule>
        {
            new()
            {
                Pattern = "content/copilot/**",
                Reason = "ignore-directory",
                CreatedAt = new DateTime(2026, 5, 14, 9, 0, 0, DateTimeKind.Utc),
            },
            new()
            {
                Pattern = "data/release-notes/**",
                Reason = "noisy",
                CreatedAt = new DateTime(2026, 5, 13, 9, 0, 0, DateTimeKind.Utc),
            },
        };
        var repo = Substitute.For<IRadarRepository>();
        repo.GetIgnoreRulesAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<IgnoreRule>>(rules.ToArray()));
        repo.DeleteIgnoreRulesAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var patterns = call.Arg<IEnumerable<string>>().ToHashSet(StringComparer.Ordinal);
                return rules.RemoveAll(rule => patterns.Contains(rule.Pattern));
            });

        var sp = BuildServices(session, out _, out _, repo);
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Render(parameters => parameters.Add(header => header.SettingsOpen, true));
        SelectSettingsSection(cut, "settings-section-nav-automation");
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("[data-testid=\"settings-ignore-rule\"]").Count));

        cut.FindAll("[data-testid=\"settings-delete-ignore-rule\"]")[0].Click();

        cut.WaitForAssertion(() =>
        {
            var pattern = Assert.Single(cut.FindAll("[data-testid=\"settings-ignore-rule-pattern\"]"));
            Assert.Equal("data/release-notes/**", pattern.TextContent);
            Assert.Contains("1 件の無視リストを削除", cut.Find("[data-testid=\"settings-ignore-rules-delete-status\"]").TextContent, StringComparison.Ordinal);
        });
        var expectedPatterns = new[] { "content/copilot/**" };
        repo.Received(1).DeleteIgnoreRulesAsync(
            Arg.Is<IEnumerable<string>>(patterns => patterns.SequenceEqual(expectedPatterns)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Settings_Delete_Selected_Ignore_Rules_Removes_Multiple_Rows()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));
        var rules = new List<IgnoreRule>
        {
            new()
            {
                Pattern = "content/copilot/**",
                Reason = "ignore-directory",
                CreatedAt = new DateTime(2026, 5, 14, 9, 0, 0, DateTimeKind.Utc),
            },
            new()
            {
                Pattern = "data/release-notes/**",
                Reason = "noisy",
                CreatedAt = new DateTime(2026, 5, 13, 9, 0, 0, DateTimeKind.Utc),
            },
            new()
            {
                Pattern = "content/actions/**",
                Reason = "keep",
                CreatedAt = new DateTime(2026, 5, 12, 9, 0, 0, DateTimeKind.Utc),
            },
        };
        var repo = Substitute.For<IRadarRepository>();
        repo.GetIgnoreRulesAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<IgnoreRule>>(rules.ToArray()));
        repo.DeleteIgnoreRulesAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var patterns = call.Arg<IEnumerable<string>>().ToHashSet(StringComparer.Ordinal);
                return rules.RemoveAll(rule => patterns.Contains(rule.Pattern));
            });

        var sp = BuildServices(session, out _, out _, repo);
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Render(parameters => parameters.Add(header => header.SettingsOpen, true));
        SelectSettingsSection(cut, "settings-section-nav-automation");
        cut.WaitForAssertion(() => Assert.Equal(3, cut.FindAll("[data-testid=\"settings-ignore-rule\"]").Count));
        cut.FindAll("[data-testid=\"settings-ignore-rule-select\"]")[0].Change(true);
        cut.FindAll("[data-testid=\"settings-ignore-rule-select\"]")[2].Change(true);
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("2 件選択中", cut.Find("[data-testid=\"settings-ignore-rules-selected-count\"]").TextContent, StringComparison.Ordinal);
            Assert.False(cut.Find("[data-testid=\"settings-delete-selected-ignore-rules\"]").HasAttribute("disabled"));
        });

        cut.Find("[data-testid=\"settings-delete-selected-ignore-rules\"]").Click();

        cut.WaitForAssertion(() =>
        {
            var pattern = Assert.Single(cut.FindAll("[data-testid=\"settings-ignore-rule-pattern\"]"));
            Assert.Equal("data/release-notes/**", pattern.TextContent);
            Assert.Contains("2 件の無視リストを削除", cut.Find("[data-testid=\"settings-ignore-rules-delete-status\"]").TextContent, StringComparison.Ordinal);
            Assert.Contains("0 件選択中", cut.Find("[data-testid=\"settings-ignore-rules-selected-count\"]").TextContent, StringComparison.Ordinal);
        });
        var expectedPatterns = new[]
        {
            "content/copilot/**",
            "content/actions/**",
        };
        repo.Received(1).DeleteIgnoreRulesAsync(
            Arg.Is<IEnumerable<string>>(patterns => patterns.SequenceEqual(expectedPatterns)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Settings_Shows_Empty_State_When_No_Ignore_Rules_Exist()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));
        var repo = Substitute.For<IRadarRepository>();
        repo.GetIgnoreRulesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<IgnoreRule>>([]));

        var sp = BuildServices(session, out _, out _, repo);
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Render(parameters => parameters.Add(header => header.SettingsOpen, true));
        SelectSettingsSection(cut, "settings-section-nav-automation");

        cut.WaitForAssertion(() =>
        {
            Assert.Contains(
                "まだ設定されていません",
                cut.Find("[data-testid=\"settings-ignore-rules-empty\"]").TextContent,
                StringComparison.Ordinal);
        });
    }

    [Fact]
    public void Settings_DefaultTheme_Selection_Is_Rendered_And_Saved()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));
        var repo = Substitute.For<IRadarRepository>();
        repo.GetIgnoreRulesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<IgnoreRule>>([]));
        var settingsStore = Substitute.For<IAppUserSettingsStore>();
        settingsStore.Current.Returns(new AppUserSettings { DefaultDocsTheme = DocsThemeMode.Dark });
        settingsStore.LoadAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new AppUserSettings { DefaultDocsTheme = DocsThemeMode.Dark }));
        settingsStore.SaveDefaultDocsThemeAsync(DocsThemeMode.Light, Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var sp = BuildServices(session, out _, out _, repo, settingsStore);
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Render(parameters => parameters.Add(header => header.SettingsOpen, true));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("true", cut.Find("[data-testid=\"settings-default-theme-dark\"]").GetAttribute("aria-pressed"));
            Assert.Equal("false", cut.Find("[data-testid=\"settings-default-theme-light\"]").GetAttribute("aria-pressed"));
        });

        cut.Find("[data-testid=\"settings-default-theme-light\"]").Click();

        cut.WaitForAssertion(() =>
        {
            settingsStore.Received(1).SaveDefaultDocsThemeAsync(DocsThemeMode.Light, Arg.Any<CancellationToken>());
            Assert.Equal("false", cut.Find("[data-testid=\"settings-default-theme-dark\"]").GetAttribute("aria-pressed"));
            Assert.Equal("true", cut.Find("[data-testid=\"settings-default-theme-light\"]").GetAttribute("aria-pressed"));
            Assert.Contains("保存", cut.Find("[data-testid=\"settings-default-theme-status\"]").TextContent, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void Settings_DisplayLanguage_Selection_Is_Rendered_And_Saved()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session
            .GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session
            .GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));
        var repo = Substitute.For<IRadarRepository>();
        repo.GetIgnoreRulesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<IgnoreRule>>([]));
        var settingsStore = Substitute.For<IAppUserSettingsStore>();
        settingsStore.Current.Returns(new AppUserSettings { DisplayCulture = "en" });
        settingsStore.LoadAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new AppUserSettings { DisplayCulture = "en" }));
        settingsStore.SaveDisplayCultureAsync("ja", Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var sp = BuildServices(session, out _, out _, repo, settingsStore);
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Render(parameters => parameters.Add(header => header.SettingsOpen, true));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Settings", cut.Find("[data-testid=\"settings-panel\"]").TextContent, StringComparison.Ordinal);
            Assert.Equal("false", cut.Find("[data-testid=\"settings-display-language-ja\"]").GetAttribute("aria-pressed"));
            Assert.Equal("true", cut.Find("[data-testid=\"settings-display-language-en\"]").GetAttribute("aria-pressed"));
        });

        cut.Find("[data-testid=\"settings-display-language-ja\"]").Click();

        cut.WaitForAssertion(() =>
        {
            settingsStore.Received(1).SaveDisplayCultureAsync("ja", Arg.Any<CancellationToken>());
            Assert.Equal("true", cut.Find("[data-testid=\"settings-display-language-ja\"]").GetAttribute("aria-pressed"));
            Assert.Equal("false", cut.Find("[data-testid=\"settings-display-language-en\"]").GetAttribute("aria-pressed"));
            var status = cut.Find("[data-testid=\"settings-display-language-status\"]").TextContent;
            Assert.Contains("表示言語", status, StringComparison.Ordinal);
            Assert.DoesNotContain("すぐ反映", status, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void Settings_CheckForUpdates_Button_Runs_Explicit_Update_Check()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session.GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session.GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));
        var updateService = Substitute.For<IAppUpdateService>();
        updateService.CheckAndDownloadAsync(Arg.Any<IProgress<int>>(), true, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new AppUpdateResult(AppUpdateStatus.NoUpdate, "0.1.0")));
        var sp = BuildServices(session, out _, out _, updateService: updateService);
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Render(parameters => parameters.Add(header => header.SettingsOpen, true));
        SelectSettingsSection(cut, "settings-section-nav-automation");
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-testid=\"settings-check-updates\"]")));
        cut.Find("[data-testid=\"settings-check-updates\"]").Click();

        cut.WaitForAssertion(() =>
        {
            updateService.Received(1).CheckAndDownloadAsync(Arg.Any<IProgress<int>>(), true, Arg.Any<CancellationToken>());
            Assert.Contains("利用可能なアップデートはありません", cut.Find("[data-testid=\"settings-update-status\"]").TextContent, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void Settings_CheckForUpdates_When_Feed_Invalid_Shows_Service_Message()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session.GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session.GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));
        var updateService = Substitute.For<IAppUpdateService>();
        updateService.CheckAndDownloadAsync(Arg.Any<IProgress<int>>(), true, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new AppUpdateResult(
                AppUpdateStatus.FeedNotConfigured,
                Message: "Updates.FeedUrl must use https for remote feeds.")));
        var sp = BuildServices(session, out _, out _, updateService: updateService);
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        cut.Render(parameters => parameters.Add(header => header.SettingsOpen, true));
        SelectSettingsSection(cut, "settings-section-nav-automation");
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-testid=\"settings-check-updates\"]")));
        cut.Find("[data-testid=\"settings-check-updates\"]").Click();

        cut.WaitForAssertion(() =>
        {
            var status = cut.Find("[data-testid=\"settings-update-status\"]").TextContent;
            Assert.Contains("Updates.FeedUrl must use https", status, StringComparison.Ordinal);
            Assert.DoesNotContain("アップデートフィードが設定されていません", status, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void Header_Shows_Background_Update_Download_Progress()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session.GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session.GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));
        var updateService = new FakeAppUpdateService();
        var sp = BuildServices(session, out _, out _, updateService: updateService);
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        updateService.Publish(new AppUpdateActivity(
            AppUpdateActivityStatus.Downloading,
            42,
            "0.1.0",
            "0.2.0"));

        cut.WaitForAssertion(() =>
        {
            var status = cut.Find("[data-testid=\"app-header-update-status\"]").TextContent;
            Assert.Contains("アップデートをダウンロード中 42%", status, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void Header_Dismisses_Background_Update_Failure_Until_Activity_Changes()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session.GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session.GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));
        var updateService = new FakeAppUpdateService();
        var sp = BuildServices(session, out _, out _, updateService: updateService);
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        updateService.Publish(new AppUpdateActivity(
            AppUpdateActivityStatus.Failed,
            Message: "rate limit exceeded"));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains(
                "アップデート確認に失敗しました: rate limit exceeded",
                cut.Find("[data-testid=\"app-header-update-status\"]").TextContent,
                StringComparison.Ordinal);
            var dismissButton = cut.Find("[data-testid=\"app-header-update-dismiss\"]");
            Assert.Equal("×", dismissButton.TextContent);
            Assert.Equal("閉じる", dismissButton.GetAttribute("aria-label"));
        });

        cut.Find("[data-testid=\"app-header-update-dismiss\"]").Click();

        cut.WaitForAssertion(() =>
            Assert.Empty(cut.FindAll("[data-testid=\"app-header-update-status\"]")));

        var secondFailure = new AppUpdateActivity(
            AppUpdateActivityStatus.Failed,
            Message: "rate limit exceeded");
        updateService.Publish(secondFailure);

        cut.WaitForAssertion(() =>
            Assert.Contains(
                "アップデート確認に失敗しました: rate limit exceeded",
                cut.Find("[data-testid=\"app-header-update-status\"]").TextContent,
                StringComparison.Ordinal));

        var thirdFailure = new AppUpdateActivity(
            AppUpdateActivityStatus.Failed,
            Message: "rate limit exceeded");
        updateService.Publish(thirdFailure);

        cut.InvokeAsync(() => cut.Instance.DismissFailedUpdate(secondFailure));

        cut.WaitForAssertion(() =>
            Assert.Contains(
                "アップデート確認に失敗しました: rate limit exceeded",
                cut.Find("[data-testid=\"app-header-update-status\"]").TextContent,
                StringComparison.Ordinal));

        updateService.Publish(new AppUpdateActivity(AppUpdateActivityStatus.Checking));

        cut.WaitForAssertion(() =>
            Assert.Contains(
                "アップデートを確認中",
                cut.Find("[data-testid=\"app-header-update-status\"]").TextContent,
                StringComparison.Ordinal));
    }

    [Fact]
    public void Header_Shows_Restart_Prompt_When_Update_Downloaded()
    {
        var session = Substitute.For<IGitHubAuthSession>();
        session.GetStateAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GitHubAuthState.SignedIn));
        session.GetCurrentLoginAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("octocat"));
        var updateService = new FakeAppUpdateService { RestartResult = true };
        var sp = BuildServices(session, out _, out _, updateService: updateService);
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AppHeader>(
            p => p.AddCascadingValue<IServiceProvider>(sp));

        updateService.Publish(new AppUpdateActivity(
            AppUpdateActivityStatus.Downloaded,
            100,
            "0.1.0",
            "0.2.0"));

        cut.WaitForAssertion(() =>
        {
            var status = cut.Find("[data-testid=\"app-header-update-status\"]").TextContent;
            Assert.Contains("アップデート 0.2.0 の準備ができました", status, StringComparison.Ordinal);
            Assert.NotNull(cut.Find("[data-testid=\"app-header-update-restart\"]"));
            Assert.NotNull(cut.Find("[data-testid=\"app-header-update-later\"]"));
        });

        cut.Find("[data-testid=\"app-header-update-restart\"]").Click();

        cut.WaitForAssertion(() => Assert.Equal(1, updateService.RestartCount));
    }

    private static void SelectSettingsSection(IRenderedComponent<AppHeader> cut, string sectionTestId)
        => cut.Find($"[data-testid=\"{sectionTestId}\"]").Click();

    private static ServiceProvider BuildServices(
        IGitHubAuthSession session,
        out ICopilotAgent agent,
        out IReviewBroadcaster broadcaster,
        IRadarRepository? repo = null,
        IAppUserSettingsStore? settingsStore = null,
        ICopilotUsageTracker? usageTracker = null,
        IAppUpdateService? updateService = null,
        IAppVersionProvider? versionProvider = null,
        ICopilotModelFallbackTracker? modelFallbackTracker = null)
    {
        agent = Substitute.For<ICopilotAgent>();
        broadcaster = Substitute.For<IReviewBroadcaster>();
        var resolvedSettingsStore = settingsStore ?? Substitute.For<IAppUserSettingsStore>();
        var localSettingsStore = Substitute.For<ILocalAppSettingsStore>();
        localSettingsStore.SettingsPath.Returns(Path.Combine(Path.GetTempPath(), "appsettings.local.json"));
        localSettingsStore.Current.Returns(LocalAppSettings.Default.Clone());
        localSettingsStore.LoadAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(LocalAppSettings.Default.Clone()));
        localSettingsStore.SaveAsync(Arg.Any<LocalAppSettings>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        if (settingsStore is null)
        {
            resolvedSettingsStore.Current.Returns(AppUserSettings.Default);
            resolvedSettingsStore.LoadAsync(Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(AppUserSettings.Default));
            resolvedSettingsStore.SaveDefaultDocsThemeAsync(Arg.Any<DocsThemeMode>(), Arg.Any<CancellationToken>())
                .Returns(Task.CompletedTask);
            resolvedSettingsStore.SaveDisplayCultureAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.CompletedTask);
        }
        repo ??= Substitute.For<IRadarRepository>();
        repo.GetBoostRulesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<BoostRule>>([]));
        var services = new ServiceCollection()
            .AddLogging()
            .AddLocalization(options => options.ResourcesPath = "Resources")
            .AddSingleton(session)
            .AddSingleton(agent)
            .AddSingleton(broadcaster)
            .AddSingleton(repo)
            .AddSingleton(resolvedSettingsStore)
            .AddSingleton(localSettingsStore)
            .AddSingleton(usageTracker ?? new CopilotUsageTracker())
                .AddSingleton(updateService ?? Substitute.For<IAppUpdateService>());

        if (versionProvider is not null)
        {
            services.AddSingleton(versionProvider);
        }

        if (modelFallbackTracker is not null)
        {
            services.AddSingleton(modelFallbackTracker);
        }

        return services.BuildServiceProvider();
    }

    private static TriagePreflightSummary MakePreflightSummary(TriagePreflightGitHubEstimateStatus status)
    {
        var hasGitHubEstimate = status == TriagePreflightGitHubEstimateStatus.Succeeded;
        return new TriagePreflightSummary(
            new TriagePreflightGitHubSettings(
                "github",
                "docs",
                "Repo sync",
                5,
                new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero)),
            status,
            hasGitHubEstimate ? 5 : null,
            hasGitHubEstimate ? 7 : null,
            status == TriagePreflightGitHubEstimateStatus.Failed ? "rate limit" : null,
            new Dictionary<ReviewStatus, int>
            {
                [ReviewStatus.Unseen] = 4,
                [ReviewStatus.Seen] = 0,
                [ReviewStatus.Adopted] = 1,
                [ReviewStatus.Rejected] = 2,
                [ReviewStatus.Archived] = 0,
                [ReviewStatus.Later] = 1,
            },
            UnscoredUnreviewedCommitCount: 2,
            EstimatedScoringTargetCount: 3,
            PerRunScoringLimit: TriagePreflightSummaryBuilder.ScoringTargetLimit,
            IgnoreRuleCount: 1);
    }

    private sealed class FakeAppUpdateService : IAppUpdateService
    {
        public AppUpdateActivity? CurrentActivity { get; private set; }

        public event Action? ActivityChanged;

        public bool RestartResult { get; init; }

        public int RestartCount { get; private set; }

        public Task<AppUpdateResult> CheckAndDownloadAsync(
            IProgress<int>? progress = null,
            bool ignoreCheckOnStartup = false,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new AppUpdateResult(AppUpdateStatus.NoUpdate));

        public bool TryApplyDownloadedUpdateAndRestart()
        {
            RestartCount++;
            return RestartResult;
        }

        public void Publish(AppUpdateActivity activity)
        {
            CurrentActivity = activity;
            ActivityChanged?.Invoke();
        }
    }

    private static string NormalizeText(string text)
        => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
