using System.Text.Json;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RepoSyncRadar.App.Auth;
using RepoSyncRadar.App.Copilot;
using RepoSyncRadar.Core.Auth;
using RepoSyncRadar.Core.Options;
using Xunit;

namespace RepoSyncRadar.App.Tests.Copilot;

#pragma warning disable MCPSDK001 // Test the public policy snapshot contract.
public sealed class CopilotPolicyDiagnosticsTests
{
    [Theory]
    [InlineData("enforced")]
    [InlineData("soft")]
    [InlineData("last-used")]
    public void Inventory_Uses_Effective_Model_Default_Mode_And_Its_Own_Provenance(string mode)
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>(
            $$$$"""
            {"resolved":{"settings":{"model":"gpt-5.5","modelDefaultMode":"enforced"}},
             "values":{"model":"gpt-5.5","modelDefaultMode":"{{{{mode}}}}"},
             "meta":{"model":{"source":"device","overridable":true},
                     "modelDefaultMode":{"source":"server","overridable":false,"requested":"private-mode"}}}
            """)!;
        var snapshot = CopilotPolicyDiagnostics.FromResult(result);
        var row = snapshot.Groups.Single(group => group.Key == "Model").Entries
            .Single(entry => entry.Key == "modelDefaultMode");

        Assert.Equal(mode, row.Values[0].Text);
        Assert.Equal(["Server"], row.Sources);
        Assert.False(row.Overridable);
        Assert.False(snapshot.ModelLocked);
        Assert.Equal("Copilot.Policy.Value.Hidden", row.Values[1].ResourceKey);
        Assert.Equal("Copilot.Policy.Value.Requested", row.Values[1].LabelKey);
        Assert.DoesNotContain("private-mode", JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}", "Unreported", null)]
    [InlineData("""{"modelDefaultMode":null}""", "Unreported", null)]
    [InlineData("""{"modelDefaultMode":"soft"}""", null, "soft")]
    [InlineData("""{"modelDefaultMode":"private-mode"}""", "Hidden", null)]
    [InlineData("""{"modelDefaultMode":"high"}""", "Hidden", null)]
    [InlineData("""{"modelDefaultMode":true}""", "Hidden", null)]
    [InlineData("""{"modelDefaultMode":[]}""", "Hidden", null)]
    public void Inventory_Distinguishes_Unreported_And_Invalid_Model_Default_Modes(
        string settings, string? state, string? text)
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>(
            $$$"""{"resolved":{"settings":{{{settings}}}}}""")!;
        var snapshot = CopilotPolicyDiagnostics.FromResult(result);
        var value = Assert.Single(snapshot.Groups.SelectMany(group => group.Entries)
            .Single(row => row.Key == "modelDefaultMode").Values);

        Assert.Equal(text, value.Text);
        Assert.Equal(state is null ? null : "Copilot.Policy.Value." + state, value.ResourceKey);
        Assert.DoesNotContain("private-mode", JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}", "Unreported")]
    [InlineData("""{"allowedExtensionSources":null}""", "Unreported")]
    [InlineData("""{"allowedExtensionSources":[]}""", "EmptyExtensionSources")]
    [InlineData("""{"allowedExtensionSources":"host"}""", "Hidden")]
    [InlineData("""{"allowedExtensionSources":{"private":"secret"}}""", "Hidden")]
    [InlineData("""{"allowedExtensionSources":false}""", "Hidden")]
    public void Inventory_Distinguishes_Missing_Empty_And_Invalid_Extension_Source_Lists(
        string settings, string state)
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>(
            $$$"""
            {"resolved":{"settings":{{{settings}}}},"layers":[{"source":"server","settings":{{{settings}}}}]}
            """)!;
        var snapshot = CopilotPolicyDiagnostics.FromResult(result);
        var entry = snapshot.Groups.Single(group => group.Key == "Customization").Entries
            .Single(row => row.Key == "allowedExtensionSources");

        Assert.Equal("Copilot.Policy.Value." + state, Assert.Single(entry.Values).ResourceKey);
        Assert.Null(entry.Overridable);
        Assert.Equal(settings == "{}" ? [] : ["Server"], entry.Sources);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
    }

    [Fact]
    public void Inventory_Displays_Known_Extension_Sources_And_Redacts_Unknown_Values()
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>("""
            {"resolved":{"settings":{"allowedExtensionSources":["host","plugins","user","project","session","private-source"]}},
             "layers":[{"source":"server","settings":{"allowedExtensionSources":["host","private-source"]}},
                       {"source":"device","settings":{"allowedExtensionSources":["host"]}}]}
            """)!;
        var snapshot = CopilotPolicyDiagnostics.FromResult(result);
        var entry = snapshot.Groups.SelectMany(group => group.Entries)
            .Single(row => row.Key == "allowedExtensionSources");

        Assert.Equal(["host", "plugins", "user", "project", "session"], entry.Values.Take(5).Select(value => value.Text));
        Assert.Equal("Copilot.Policy.Value.Hidden", entry.Values[5].ResourceKey);
        Assert.Equal(["Device", "Server"], entry.Sources.Order(StringComparer.Ordinal));
        Assert.Null(entry.Overridable);
        Assert.DoesNotContain("private-source", JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
        Assert.DoesNotContain(snapshot.Groups.SelectMany(group => group.Entries), row => row.Key == "unknown");
    }

    [Fact]
    public void Inventory_Bounds_Extension_Source_Lists()
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>(JsonSerializer.Serialize(new
        {
            resolved = new { settings = new { allowedExtensionSources = Enumerable.Repeat("host", 40) } },
        }))!;
        var entry = CopilotPolicyDiagnostics.FromResult(result).Groups.SelectMany(group => group.Entries)
            .Single(row => row.Key == "allowedExtensionSources");

        Assert.Equal(33, entry.Values.Count);
        Assert.All(entry.Values.Take(32), value => Assert.Equal("host", value.Text));
        Assert.Equal("Copilot.Policy.Value.Truncated", entry.Values[^1].ResourceKey);
    }

    [Theory]
    [InlineData("{}", "Unreported", null)]
    [InlineData("""{"pluginAssignments":null}""", "Unreported", null)]
    [InlineData("""{"pluginAssignments":{}}""", "None", null)]
    [InlineData("""{"pluginAssignments":{"private-plugin@marketplace":{"state":"defaultEnabled","reason":"secret"}}}""", "EntriesHidden", "1")]
    [InlineData("""{"pluginAssignments":{"private-one@marketplace":{"state":"defaultEnabled"},"private-two@marketplace":{"state":"defaultEnabled","reason":"secret"}}}""",
        "EntriesHidden", "2")]
    [InlineData("""{"pluginAssignments":"high"}""", "Hidden", null)]
    [InlineData("""{"pluginAssignments":["enabled","secret"]}""", "Hidden", null)]
    public void Inventory_Counts_Plugin_Assignments_Without_Exposing_Identifiers_Or_Reasons(
        string settings, string state, string? count)
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>(
            $$$"""
            {"resolved":{"settings":{{{settings}}}},"layers":[{"source":"server","settings":{{{settings}}}}]}
            """)!;
        var snapshot = CopilotPolicyDiagnostics.FromResult(result);
        var group = snapshot.Groups.Single(item => item.Key == "Customization");
        var row = group.Entries.Single(entry => entry.Key == "pluginAssignments");
        var value = Assert.Single(row.Values);

        Assert.Equal("Copilot.Policy.Value." + state, value.ResourceKey);
        Assert.Equal(count, value.Text);
        Assert.Null(row.Overridable);
        if (settings == "{}")
        {
            Assert.Empty(row.Sources);
        }
        else
        {
            Assert.Equal("Server", Assert.Single(row.Sources));
        }
        Assert.DoesNotContain("private", JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
        Assert.DoesNotContain(snapshot.Groups.SelectMany(item => item.Entries), entry => entry.Key == "unknown");
    }

    [Theory]
    [InlineData("{}", "Unreported")]
    [InlineData("""{"copilotInferenceUrl":""}""", "None")]
    [InlineData("""{"copilotInferenceUrl":"https://private.example/inference?token=secret"}""", "Hidden")]
    [InlineData("""{"copilotInferenceUrl":"high"}""", "Hidden")]
    public void Inventory_Redacts_The_Runtime_Inference_Endpoint(string settings, string state)
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>(
            $$$"""{"resolved":{"settings":{{{settings}}}}}""")!;
        var snapshot = CopilotPolicyDiagnostics.FromResult(result);
        var row = snapshot.Groups.SelectMany(group => group.Entries).Single(entry => entry.Key == "copilotInferenceUrl");
        var value = Assert.Single(row.Values);

        Assert.Equal("Copilot.Policy.Value." + state, value.ResourceKey);
        Assert.Null(value.Text);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}", "Unreported")]
    [InlineData("""{"copilotInferenceAuthProvider":{}}""", "None")]
    [InlineData("""{"copilotInferenceAuthProvider":{"path":"C:\\private\\token-helper.exe","args":["--secret"],"refreshIntervalMs":60000}}""", "Hidden")]
    public void Inventory_Redacts_The_Runtime_Inference_Auth_Helper(string settings, string state)
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>(
            $$$"""{"resolved":{"settings":{{{settings}}}}}""")!;
        var snapshot = CopilotPolicyDiagnostics.FromResult(result);
        var row = snapshot.Groups.SelectMany(group => group.Entries)
            .Single(entry => entry.Key == "copilotInferenceAuthProvider");
        var value = Assert.Single(row.Values);

        Assert.Equal("Copilot.Policy.Value." + state, value.ResourceKey);
        Assert.Null(value.Text);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
        Assert.DoesNotContain("60000", JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
    }

    [Fact]
    public void Inventory_Preserves_Communication_Provenance_Without_Exposing_Requested_Urls()
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>("""
            {"resolved":{"settings":{"communication":{"support":{"url":"https://private.example"}}}},
             "meta":{"communication":{"source":"device","overridable":false,
                 "requested":"https://requested.example"}}}
            """)!;
        var snapshot = CopilotPolicyDiagnostics.FromResult(result);
        var row = snapshot.Groups.SelectMany(group => group.Entries).Single(entry => entry.Key == "communication");

        Assert.Equal("Device", Assert.Single(row.Sources));
        Assert.False(row.Overridable);
        Assert.All(row.Values, value => Assert.Equal("Copilot.Policy.Value.Hidden", value.ResourceKey));
        Assert.DoesNotContain("private.example", JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
        Assert.DoesNotContain("requested.example", JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}", "Unreported", null)]
    [InlineData("""{"communication":{}}""", "None", null)]
    [InlineData("""{"communication":{"support":{"url":""}}}""", "None", "Copilot.Policy.Item.communication.support.url")]
    [InlineData("""{"communication":{"support":{"url":"https://private.example/support?token=secret"}}}""",
        "Hidden", "Copilot.Policy.Item.communication.support.url")]
    [InlineData("""{"communication":{"support":{"url":"high"}}}""",
        "Hidden", "Copilot.Policy.Item.communication.support.url")]
    public void Inventory_Recognizes_Informational_Support_Without_Exposing_Or_Opening_Its_Url(
        string settings, string state, string? label)
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>(
            $$$"""
            {"resolved":{"settings":{{{settings}}}},"layers":[{"source":"server","settings":{{{settings}}}}]}
            """)!;
        var snapshot = CopilotPolicyDiagnostics.FromResult(result);
        var row = snapshot.Groups.SelectMany(group => group.Entries).Single(entry => entry.Key == "communication");
        var value = Assert.Single(row.Values);

        Assert.Equal("Copilot.Policy.Value." + state, value.ResourceKey);
        Assert.Equal(label, value.LabelKey);
        Assert.Null(value.Text);
        if (state == "Unreported")
        {
            Assert.Empty(row.Sources);
        }
        else
        {
            Assert.Equal("Server", Assert.Single(row.Sources));
        }
        Assert.DoesNotContain("private", JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
        Assert.DoesNotContain(snapshot.Groups.SelectMany(group => group.Entries), entry => entry.Key == "unknown");
    }

    [Theory]
    [InlineData("standard", false)]
    [InlineData("high", false)]
    [InlineData("max", true)]
    [InlineData("unmanaged", true)]
    public void Inventory_Uses_Reported_Fusion_Preference_Without_Legacy_Auto_Fallback(
        string tier, bool overridable)
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>(JsonSerializer.Serialize(new
        {
            resolved = new { settings = new { autoTier = "intelligence", fusionTier = "standard" } },
            values = new { autoTier = "intelligence", fusionTier = tier },
            meta = new { fusionTier = new { overridable, source = "server", requested = "high" } },
            layers = new[] { new { source = "server", settings = new { autoTier = "intelligence", fusionTier = tier } } },
        }))!;
        var rows = CopilotPolicyDiagnostics.FromResult(result).Groups.SelectMany(group => group.Entries)
            .ToDictionary(row => row.Key);

        Assert.Equal([tier, "high"], rows["fusionTier"].Values.Select(value => value.Text));
        Assert.Null(rows["fusionTier"].Values[0].LabelKey);
        Assert.Equal("Copilot.Policy.Value.Requested", rows["fusionTier"].Values[1].LabelKey);
        Assert.Equal(["Server"], rows["fusionTier"].Sources);
        Assert.Equal(overridable, rows["fusionTier"].Overridable);
        Assert.Equal("intelligence", Assert.Single(rows["autoTier"].Values).Text);
        Assert.DoesNotContain("unknown", rows.Keys);
    }

    [Theory]
    [InlineData("{}", "Unreported")]
    [InlineData("""{"fusionTier":{"overridable":"max"}}""", null)]
    [InlineData("""{"fusionTier":"private-tier"}""", "Hidden")]
    [InlineData("""{"fusionTier":"balance"}""", "Hidden")]
    public void Inventory_Distinguishes_Missing_And_Redacted_Fusion_Preference(
        string settings, string? state)
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>(
            $$$"""{"resolved":{"settings":{{{settings}}}},"values":{"autoTier":"intelligence"}}""")!;
        var snapshot = CopilotPolicyDiagnostics.FromResult(result);
        var entry = snapshot.Groups.SelectMany(group => group.Entries).Single(row => row.Key == "fusionTier");
        var value = Assert.Single(entry.Values);

        Assert.Equal(state is null ? null : "Copilot.Policy.Value." + state, value.ResourceKey);
        Assert.Equal(state is null ? "max" : null, value.Text);
        Assert.Null(entry.Overridable);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("private-effective", "private-requested")]
    [InlineData("balance", "intelligence")]
    public void Inventory_Hides_Unknown_Effective_And_Requested_Fusion_Preferences(
        string effective, string requested)
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>($$$"""
            {
              "resolved":{},
              "values":{"fusionTier":"{{{effective}}}"},
              "meta":{"fusionTier":{"source":"device","overridable":false,"requested":"{{{requested}}}"}}
            }
            """)!;
        var snapshot = CopilotPolicyDiagnostics.FromResult(result);
        var entry = snapshot.Groups.SelectMany(group => group.Entries).Single(row => row.Key == "fusionTier");

        Assert.Equal(2, entry.Values.Count);
        Assert.All(entry.Values, value => Assert.Equal("Copilot.Policy.Value.Hidden", value.ResourceKey));
        Assert.Equal(["Device"], entry.Sources);
        Assert.False(entry.Overridable);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""[{"source":"server","settings":{"autoTier":"intelligence"}}]""", true)]
    [InlineData("""[{"source":"server","settings":{"autoTier":"intelligence","fusionTier":"high"}}]""", false)]
    [InlineData("""[{"source":"server","settings":{"autoTier":"intelligence"}},{"source":"device","settings":{"fusionTier":{"overridable":"high"}}}]""", false)]
    [InlineData("[]", false)]
    public void Inventory_Labels_Legacy_Auto_Projection_Only_When_Layers_Establish_Its_Origin(
        string layers, bool projected)
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>(
            $$$"""
            {
              "resolved":{"settings":{"autoTier":"intelligence","fusionTier":"high"}},
              "values":{"autoTier":"intelligence","fusionTier":"high"},
              "meta":{"fusionTier":{"source":"server","overridable":false,"requested":"max"}},
              "layers":{{{layers}}}
            }
            """)!;
        var entry = CopilotPolicyDiagnostics.FromResult(result).Groups.SelectMany(group => group.Entries)
            .Single(row => row.Key == "fusionTier");

        Assert.Equal("high", entry.Values[0].Text);
        Assert.Equal(projected ? "Copilot.Policy.Value.LegacyAutoProjection" : null, entry.Values[0].LabelKey);
        Assert.Equal("max", entry.Values[1].Text);
        Assert.Equal("Copilot.Policy.Value.Requested", entry.Values[1].LabelKey);
        Assert.Equal(["Server"], entry.Sources);
        Assert.False(entry.Overridable);
    }

    [Fact]
    public void Inventory_Uses_Effective_Model_Controls_And_Their_Provenance()
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>("""
            {
              "resolved":{"settings":{"effortLevel":"max","contextTier":"long_context",
                "permissions":{"disableAssistedPermissionsMode":false}}},
              "values":{"effortLevel":"high","contextTier":"default"},
              "meta":{"effortLevel":{"overridable":false,"source":"server","requested":"max"},
                      "contextTier":{"overridable":true,"source":"device","requested":"long_context"}}
            }
            """)!;
        var rows = CopilotPolicyDiagnostics.FromResult(result).Groups.SelectMany(g => g.Entries)
            .ToDictionary(e => e.Key);

        Assert.Equal(["high", "max"], rows["effortLevel"].Values.Select(v => v.Text));
        Assert.False(rows["effortLevel"].Overridable);
        Assert.Equal(["Server"], rows["effortLevel"].Sources);
        Assert.Equal("Copilot.Policy.Value.Requested", rows["effortLevel"].Values[1].LabelKey);
        Assert.Equal(["default", "long_context"], rows["contextTier"].Values.Select(v => v.Text));
        Assert.True(rows["contextTier"].Overridable);
        Assert.Equal(["Device"], rows["contextTier"].Sources);
        Assert.Equal("Copilot.Policy.Value.No",
            Assert.Single(rows["permissions.disableAssistedPermissionsMode"].Values).ResourceKey);
    }

    [Fact]
    public void Inventory_Hides_Unknown_Requested_Values_And_Preserves_Missing_Metadata()
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>("""
            {
              "resolved":{"settings":{"effortLevel":"high"}},
              "values":{"model":"gpt-5.5","contextTier":"default"},
              "meta":{"model":{"source":"server","requested":"private-model"},
                      "contextTier":{"source":"device","requested":"private-tier"}}
            }
            """)!;
        var snapshot = CopilotPolicyDiagnostics.FromResult(result);
        var rows = snapshot.Groups.SelectMany(g => g.Entries).ToDictionary(e => e.Key);

        Assert.Null(rows["effortLevel"].Overridable);
        Assert.Equal("high", Assert.Single(rows["effortLevel"].Values).Text);
        Assert.Equal("Copilot.Policy.Value.Hidden", rows["model"].Values[1].ResourceKey);
        Assert.Equal("Copilot.Policy.Value.Hidden", rows["contextTier"].Values[1].ResourceKey);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
        Assert.Equal("Copilot.Policy.Value.Unreported",
            Assert.Single(rows["permissions.disableAssistedPermissionsMode"].Values).ResourceKey);
    }

    [Fact]
    public void Inventory_Includes_All_Policy_Groups_And_Per_Key_Metadata()
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>("""
            {
              "resolved":{
                "deviceManaged":true,"serverManaged":true,"failClosed":false,
                "bypassPermissionsDisabled":true,"permissionsAllowIntersected":true,
                "sandboxEnabledByUndeterminedPolicy":true,"policyHelperManaged":false,
                "managedKeys":["model","autoTier","permissions","sandbox","enabledPlugins"],
                "source":"mixed",
                "settings":{
                  "model":"gpt-5.5","autoTier":"intelligence",
                  "effortLevel":"high","contextTier":"long_context",
                  "permissions":{"deny":["shell","read:/private/file"],"ask":["write"],"disableBypassPermissionsMode":"disable"},
                  "sandbox":{"enabled":true,"allowBypass":false},
                  "enabledPlugins":{"private-plugin":false},
                  "features":{"private-feature":false},
                  "remoteControl":{"mode":"disabled"},
                  "telemetry":{"enabled":false}
                }
              },
              "values":{"model":"gpt-5.5","autoTier":"intelligence"},
              "meta":{"model":{"overridable":true,"source":"server"},
                      "autoTier":{"overridable":false,"source":"device"}},
              "layers":[{"source":"server","settings":{"permissions":{"deny":["shell"]}}},
                        {"source":"device","settings":{"permissions":{"deny":["read:/private/file"]}}}],
              "diagnostics":[{"message":"private account failed refresh from cache","path":"permissions.allow","severity":"warning"}]
            }
            """)!;

        var snapshot = CopilotPolicyDiagnostics.FromResult(result);
        Assert.Equal(["Model", "Permissions", "Runtime", "Customization", "RemoteTelemetry", "Sources"],
            snapshot.Groups.Select(g => g.Key));
        var rows = snapshot.Groups.SelectMany(g => g.Entries).ToDictionary(e => e.Key);
        Assert.True(rows["model"].Overridable);
        Assert.Equal(["Server"], rows["model"].Sources);
        Assert.False(rows["autoTier"].Overridable);
        Assert.Equal(["Device"], rows["autoTier"].Sources);
        Assert.Equal("intelligence", Assert.Single(rows["autoTier"].Values).Text);
        Assert.Equal("Copilot.Policy.Value.Intersected", Assert.Single(rows["permissions.allow"].Values).ResourceKey);
        Assert.Equal(["Server", "Device"], rows["permissions.deny"].Sources);
        Assert.Equal("Copilot.Policy.Value.Yes", Assert.Single(rows["status.sandboxFallback"].Values).ResourceKey);
        Assert.Equal("Copilot.Policy.Diagnostic.Cache", Assert.Single(snapshot.Diagnostics).SummaryKey);
        Assert.Equal("permissions.allow", snapshot.Diagnostics[0].SettingKey);
        var serialized = JsonSerializer.Serialize(snapshot);
        Assert.DoesNotContain("private", serialized, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}", "Unreported")]
    [InlineData("""{"vscode":{}}""", "None")]
    [InlineData("""{"vscode":{"temporaryDefaultToLocalHarness":false}}""", "No")]
    [InlineData("""{"vscode":{"temporaryDefaultToLocalHarness":true}}""", "Yes")]
    public void Inventory_Reports_VSCode_Preferences_Without_Claiming_App_Enforcement(
        string settings, string state)
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>(
            $$$"""{"resolved":{"settings":{{{settings}}}}}""")!;
        var entry = CopilotPolicyDiagnostics.FromResult(result).Groups.SelectMany(group => group.Entries)
            .Single(row => row.Key == "vscode");

        Assert.Equal($"Copilot.Policy.Value.{state}", entry.Values[0].ResourceKey);
        Assert.Equal(state != "Unreported",
            entry.Values.Any(value => value.ResourceKey == "Copilot.Policy.Value.NotApplicable"));
        if (state is "Yes" or "No")
        {
            Assert.Equal("Copilot.Policy.Item.vscode.temporaryDefaultToLocalHarness", entry.Values[0].LabelKey);
        }
    }

    [Theory]
    [InlineData("""{"requireBase64ImageAttachments":false}""")]
    [InlineData("""{"requireBase64ImageAttachments":true}""")]
    public void Inventory_Hides_Removed_Base64_Image_Attachment_Policy(string settings)
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>(
            $$$"""{"resolved":{"settings":{{{settings}}}}}""")!;
        var rows = CopilotPolicyDiagnostics.FromResult(result).Groups.SelectMany(group => group.Entries).ToArray();

        Assert.DoesNotContain(rows, row => row.Key == "requireBase64ImageAttachments");
        var unknown = Assert.Single(rows, row => row.Key == "unknown");
        Assert.Equal("1", Assert.Single(unknown.Values).Text);
        Assert.Equal("Copilot.Policy.Value.Hidden", unknown.Values[0].ResourceKey);
    }

    [Fact]
    public void Inventory_Distinguishes_Missing_Empty_False_And_NotApplicable()
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>("""
            {"resolved":{"settings":{"permissions":{"allow":[],"deny":["shell"]},"sandbox":{"enabled":false},"forceLoginOrgs":[],"telemetry":{"headers":{}}}}}
            """)!;
        var rows = CopilotPolicyDiagnostics.FromResult(result).Groups.SelectMany(g => g.Entries).ToDictionary(e => e.Key);
        Assert.Equal("Copilot.Policy.Value.Unreported", Assert.Single(rows["permissions.ask"].Values).ResourceKey);
        Assert.Equal("Copilot.Policy.Value.EmptyAllow", Assert.Single(rows["permissions.allow"].Values).ResourceKey);
        Assert.Equal("Copilot.Policy.Value.No", Assert.Single(rows["sandbox"].Values).ResourceKey);
        Assert.True(rows["status.source"].IsStatus);
        Assert.Null(rows["status.client"].Values[0].Text);
        Assert.Equal("Copilot.Policy.Value.Unreported", rows["status.client"].Values[0].ResourceKey);
        Assert.Equal("Copilot.Policy.Value.None", Assert.Single(rows["forceLoginOrgs"].Values).ResourceKey);
        Assert.Equal("Copilot.Policy.Value.None", Assert.Single(rows["telemetry"].Values).ResourceKey);
    }

    [Theory]
    [InlineData("{}", "Unreported", null)]
    [InlineData("""{"sandbox":{"permissions":{}}}""", "None", "sandbox.permissions")]
    [InlineData("""{"sandbox":{"permissions":{"disableBypassPermissionsMode":true}}}""", "Yes", "sandbox.permissions.disableBypassPermissionsMode")]
    [InlineData("""{"sandbox":{"permissions":{"disableBypassPermissionsMode":false}}}""", "No", "sandbox.permissions.disableBypassPermissionsMode")]
    public void Inventory_Distinguishes_Sandbox_Permission_Override_States(
        string settings, string state, string? label)
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>(
            $$$"""{"resolved":{"settings":{{{settings}}}}}""")!;
        var value = Assert.Single(CopilotPolicyDiagnostics.FromResult(result).Groups
            .SelectMany(group => group.Entries).Single(row => row.Key == "sandbox").Values);

        Assert.Equal($"Copilot.Policy.Value.{state}", value.ResourceKey);
        Assert.Equal(label is null ? null : $"Copilot.Policy.Item.{label}", value.LabelKey);
    }

    [Fact]
    public void Inventory_Hides_Unknown_Sandbox_Permission_Settings()
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>("""
            {"resolved":{"settings":{"sandbox":{"permissions":{"disableBypassPermissionsMode":false,"futureSecret":"private"}}}}}
            """)!;
        var snapshot = CopilotPolicyDiagnostics.FromResult(result);
        var values = snapshot.Groups.SelectMany(group => group.Entries)
            .Single(row => row.Key == "sandbox").Values;

        Assert.Contains(values, value => value.LabelKey == "Copilot.Policy.Item.sandbox.permissions.disableBypassPermissionsMode"
            && value.ResourceKey == "Copilot.Policy.Value.No");
        Assert.Contains(values, value => value.ResourceKey == "Copilot.Policy.Value.Hidden");
        Assert.DoesNotContain("private", JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}", "Unreported")]
    [InlineData("""{"strictKnownMarketplaces":[]}""", "EmptyAllow")]
    [InlineData("""{"strictKnownMarketplaces":[{"source":"github","repo":"private/repo"}]}""", "Hidden")]
    public void Inventory_Distinguishes_Unreported_Empty_And_Populated_Marketplace_Allowlist(
        string settings, string state)
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>(
            $$$"""{"resolved":{"settings":{{{settings}}}}}""")!;
        var entry = CopilotPolicyDiagnostics.FromResult(result).Groups.SelectMany(group => group.Entries)
            .Single(row => row.Key == "strictKnownMarketplaces");

        Assert.Equal($"Copilot.Policy.Value.{state}", Assert.Single(entry.Values).ResourceKey);
        Assert.Null(entry.Values[0].Text);
    }

    [Fact]
    public void Inventory_Does_Not_Expose_Credentials_Paths_Urls_Commands_Or_Unknown_Settings()
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>("""
            {
              "account":"private-account",
              "resolved":{"managedKeys":["model","private-key"],"settings":{
                "model":"ghp_syntheticSecret",
                "permissions":{"allow":["ghp_syntheticSecret","shell:echo private-token"],"deny":["read:/private/file"]},
                "allowedMcpServers":[{"serverUrl":"https://private.example/?token=secret"}],
                "enabledPlugins":{"ghp_syntheticSecret":true},
                "extraKnownMarketplaces":{"private-market":{"source":{"source":"git","url":"https://private.example"}}},
                "telemetry":{"headers":{"Authorization":"Bearer private-token"},"endpoint":"https://private.example","capture":{"prompts":true}},
                "policyHelper":{"path":"C:\\private\\helper.exe","args":["private-token"]},
                "forceLoginOrgs":["private-org"],
                "vscode":{"temporaryDefaultToLocalHarness":"private-value","privateKey":"private-token"},
                "futureSecret":"private-value"
              }},
              "diagnostics":[{"message":"private-token","path":"/private/path","severity":"error"}]
            }
            """)!;

        var snapshot = CopilotPolicyDiagnostics.FromResult(result);
        var serialized = JsonSerializer.Serialize(snapshot);
        Assert.DoesNotContain("private", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("syntheticSecret", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("Bearer", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("futureSecret", serialized, StringComparison.Ordinal);
        Assert.Contains("Copilot.Policy.Value.Hidden", serialized, StringComparison.Ordinal);
        Assert.Contains("Copilot.Policy.Item.UnknownSettings", serialized, StringComparison.Ordinal);
        Assert.Null(snapshot.Diagnostics[0].SettingKey);
        Assert.Equal("Error", snapshot.Diagnostics[0].Severity);
    }

    [Fact]
    public void Inventory_Bounds_Long_Lists_And_Diagnostics_Without_Hiding_Omission()
    {
        var result = new ManagedSettingsResolveResult
        {
            Resolved = new()
            {
                Settings = JsonSerializer.SerializeToElement(new
                {
                    permissions = new { deny = Enumerable.Repeat("shell", 100).ToArray() },
                }),
                ManagedKeys = Enumerable.Repeat("model", 100).ToList(),
            },
            Diagnostics = Enumerable.Range(0, 100).Select(_ => new ManagedSettingsDiagnostic
            {
                Message = "private", Path = "private", Severity = ManagedSettingsDiagnosticSeverity.Warning,
            }).ToList(),
        };

        var snapshot = CopilotPolicyDiagnostics.FromResult(result);
        var rows = snapshot.Groups.SelectMany(group => group.Entries).ToDictionary(row => row.Key);
        Assert.Equal(33, rows["permissions.deny"].Values.Count);
        Assert.Equal("Copilot.Policy.Value.Truncated", rows["permissions.deny"].Values[^1].ResourceKey);
        Assert.Equal("Copilot.Policy.Value.Truncated", rows["status.keys"].Values[^1].ResourceKey);
        Assert.Equal(32, snapshot.Diagnostics.Count);
        Assert.True(snapshot.DiagnosticsTruncated);
    }

    [Theory]
    [InlineData(29)]
    [InlineData(30)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(100)]
    public void Inventory_Bounds_Intersected_Allowlists_Across_Layers(int count)
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>(JsonSerializer.Serialize(new
        {
            resolved = new { permissionsAllowIntersected = true },
            layers = new[]
            {
                new { source = "server", settings = new { permissions = new { allow = Enumerable.Repeat("read", count).ToArray() } } },
                new { source = "device", settings = new { permissions = new { allow = Enumerable.Repeat("write", 1).ToArray() } } },
            },
        }))!;

        var values = CopilotPolicyDiagnostics.FromResult(result).Groups.SelectMany(group => group.Entries)
            .Single(row => row.Key == "permissions.allow").Values;

        Assert.Equal(33, values.Count);
        Assert.Equal("Copilot.Policy.Value.Intersected", values[0].ResourceKey);
        Assert.Equal("Copilot.Policy.Source.Server", values[1].ResourceKey);
        Assert.Equal("read", values[2].Text);
        Assert.Equal("Copilot.Policy.Value.Truncated", values[^1].ResourceKey);
        Assert.Single(values, value => value.ResourceKey == "Copilot.Policy.Value.Truncated");
    }

    [Theory]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(100)]
    public void Inventory_Bounds_Marketplace_Details_With_One_Omission_Marker(int count)
    {
        var result = new ManagedSettingsResolveResult
        {
            Resolved = new()
            {
                Settings = JsonSerializer.SerializeToElement(new
                {
                    extraKnownMarketplaces = Enumerable.Range(0, count).ToDictionary(index => $"market-{index}",
                        _ => new { source = new { source = "git" }, autoUpdate = true }),
                }),
            },
        };

        var values = CopilotPolicyDiagnostics.FromResult(result).Groups.SelectMany(group => group.Entries)
            .Single(row => row.Key == "extraKnownMarketplaces").Values;

        Assert.Equal(33, values.Count);
        Assert.Equal(count.ToString(System.Globalization.CultureInfo.InvariantCulture), values[0].Text);
        Assert.Equal("git", values[1].Text);
        Assert.Equal("Copilot.Policy.Value.Truncated", values[^1].ResourceKey);
        Assert.Single(values, value => value.ResourceKey == "Copilot.Policy.Value.Truncated");
    }

    [Fact]
    public void Inventory_Bounds_Nested_Arrays_With_One_Omission_Marker()
    {
        var result = new ManagedSettingsResolveResult
        {
            Resolved = new()
            {
                Settings = JsonSerializer.SerializeToElement(new
                {
                    permissions = new { deny = Enumerable.Repeat(Enumerable.Repeat("shell", 100).ToArray(), 100).ToArray() },
                }),
            },
        };

        var values = CopilotPolicyDiagnostics.FromResult(result).Groups.SelectMany(group => group.Entries)
            .Single(row => row.Key == "permissions.deny").Values;

        Assert.Equal(33, values.Count);
        Assert.All(values.Take(32), value => Assert.Equal("shell", value.Text));
        Assert.Equal("Copilot.Policy.Value.Truncated", values[^1].ResourceKey);
        Assert.Single(values, value => value.ResourceKey == "Copilot.Policy.Value.Truncated");
    }

    [Theory]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    public void Inventory_Preserves_Exact_List_Boundaries(int count)
    {
        var matchers = Enumerable.Range(0, count).Select(_ => new { serverName = "private" }).ToArray();
        var result = new ManagedSettingsResolveResult
        {
            Resolved = new()
            {
                Settings = JsonSerializer.SerializeToElement(new
                {
                    permissions = new { deny = Enumerable.Repeat("shell", count).ToArray() },
                    allowedMcpServers = matchers,
                    deniedMcpServers = matchers,
                    strictKnownMarketplaces = matchers,
                }),
            },
        };

        var rows = CopilotPolicyDiagnostics.FromResult(result).Groups.SelectMany(group => group.Entries)
            .Where(row => row.Key is "permissions.deny" or "allowedMcpServers" or "deniedMcpServers" or "strictKnownMarketplaces");

        Assert.All(rows, row =>
        {
            Assert.Equal(count, row.Values.Count);
            Assert.Equal(count > 32 ? 1 : 0, row.Values.Count(value => value.ResourceKey == "Copilot.Policy.Value.Truncated"));
            if (count > 32)
            {
                Assert.Equal("Copilot.Policy.Value.Truncated", row.Values[^1].ResourceKey);
            }
        });
    }

    [Theory]
    [InlineData(30)]
    [InlineData(31)]
    [InlineData(32)]
    public void Inventory_Bounds_Multi_Value_Summaries_Near_The_Limit(int count)
    {
        var result = new ManagedSettingsResolveResult
        {
            Resolved = new()
            {
                Settings = JsonSerializer.SerializeToElement(new
                {
                    features = Enumerable.Repeat<object>(true, count).Append(new { privateFeature = true }).ToArray(),
                }),
            },
        };

        var values = CopilotPolicyDiagnostics.FromResult(result).Groups.SelectMany(group => group.Entries)
            .Single(row => row.Key == "features").Values;

        Assert.Equal(33, values.Count);
        Assert.Equal("Copilot.Policy.Value.Truncated", values[^1].ResourceKey);
        Assert.Single(values, value => value.ResourceKey == "Copilot.Policy.Value.Truncated");
    }

    [Theory]
    [InlineData(32)]
    [InlineData(100)]
    public void Inventory_Does_Not_Append_Unknown_Object_Values_After_The_Limit(int count)
    {
        var result = new ManagedSettingsResolveResult
        {
            Resolved = new()
            {
                Settings = JsonSerializer.SerializeToElement(new
                {
                    sandbox = new { enabled = Enumerable.Repeat(true, count).ToArray(), privateSetting = "private" },
                }),
            },
        };

        var values = CopilotPolicyDiagnostics.FromResult(result).Groups.SelectMany(group => group.Entries)
            .Single(row => row.Key == "sandbox").Values;

        Assert.Equal(33, values.Count);
        Assert.All(values.Take(32), value => Assert.Equal("Copilot.Policy.Value.Yes", value.ResourceKey));
        Assert.Equal("Copilot.Policy.Value.Truncated", values[^1].ResourceKey);
        Assert.Single(values, value => value.ResourceKey == "Copilot.Policy.Value.Truncated");
    }

    [Fact]
    public void Maps_Model_Lock_And_Failure_Without_Raw_Policy_Or_Account()
    {
        var result = JsonSerializer.Deserialize<ManagedSettingsResolveResult>("""
            {
              "account":"private-account",
              "resolved":{"deviceManaged":true,"serverManaged":true,"failClosed":true,
                          "settings":{"private":"raw-policy"}},
              "values":{"model":"gpt-5.5"},
              "meta":{"model":{"overridable":false,"source":"server"}},
              "diagnostics":[{"message":"private-policy-error","path":"secret","severity":"warning"}]
            }
            """)!;

        var snapshot = CopilotPolicyDiagnostics.FromResult(result);

        Assert.True(snapshot.DeviceManaged);
        Assert.True(snapshot.ServerManaged);
        Assert.True(snapshot.FailClosed);
        Assert.True(snapshot.HasDiagnostics);
        Assert.Equal("gpt-5.5", snapshot.Model);
        Assert.True(snapshot.ModelLocked);
        var serialized = JsonSerializer.Serialize(snapshot);
        Assert.DoesNotContain("private", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("raw-policy", serialized, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unsafe\nmodel")]
    [InlineData("<script>")]
    [InlineData("ghp_syntheticCredential")]
    [InlineData("github_pat_syntheticCredential")]
    [InlineData("unrecognized-family")]
    public void Missing_Or_Unbounded_Values_Are_Not_Presented_As_Trusted_Model(string? model)
    {
        var result = new ManagedSettingsResolveResult { Values = new() { Model = model } };

        var snapshot = CopilotPolicyDiagnostics.FromResult(result);

        Assert.Null(snapshot.Model);
        Assert.Null(snapshot.ModelLocked);
        Assert.False(snapshot.FailClosed);
        Assert.False(snapshot.HasDiagnostics);
    }

    [Fact]
    public void Overridable_And_Long_Identifier_Are_Handled_Separately()
    {
        var result = new ManagedSettingsResolveResult
        {
            Values = new() { Model = new string('a', 97) },
            Meta = new() { Model = new() { Overridable = true } },
        };

        var snapshot = CopilotPolicyDiagnostics.FromResult(result);

        Assert.Null(snapshot.Model);
        Assert.False(snapshot.ModelLocked);
    }

    [Fact]
    public async Task SignedOut_Does_Not_Start_Auth_Or_Runtime()
    {
        var auth = Substitute.For<IGitHubAuthSession>();
        var tokens = Substitute.For<IGitHubAccessTokenProvider>();
        auth.GetStateAsync(Arg.Any<CancellationToken>()).Returns(GitHubAuthState.NotSignedIn);
        var service = new CopilotPolicyDiagnostics(auth, tokens, Options.Create(new CopilotOptions()),
            Substitute.For<IAppVersionProvider>(), NullLogger<CopilotPolicyDiagnostics>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ResolveAsync(TestContext.Current.CancellationToken));

        await tokens.DidNotReceive().GetAccessTokenAsync(Arg.Any<CancellationToken>());
    }
}
#pragma warning restore MCPSDK001
