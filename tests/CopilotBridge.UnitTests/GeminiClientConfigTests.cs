using System.Text.Json.Nodes;
using CopilotBridge.Cli.Hosting.ClientConfig;
using Xunit;

namespace CopilotBridge.UnitTests;

[Collection(ClientConfigCollection.Name)]
public sealed class GeminiClientConfigTests
{
    [Fact]
    public void Settings_merge_changes_only_selected_auth_type()
    {
        var original = """
            {
              "theme": "Dracula",
              "security": {
                "auth": { "selectedType": "oauth-personal", "useExternal": true },
                "folderTrust": { "enabled": false }
              },
              "mcpServers": { "repo": { "command": "tool" } }
            }
            """;

        var content = GeminiCliConfigurator.BuildSettingsContent(original);
        var root = JsonNode.Parse(content)!;
        Assert.Equal("gemini-api-key", (string?)root["security"]!["auth"]!["selectedType"]);
        Assert.True((bool?)root["security"]!["auth"]!["useExternal"]);
        Assert.False((bool?)root["security"]!["folderTrust"]!["enabled"]);
        Assert.Equal("Dracula", (string?)root["theme"]);
        Assert.Equal("tool", (string?)root["mcpServers"]!["repo"]!["command"]);
    }

    [Theory]
    [InlineData("// comment\n{}")]
    [InlineData("[]")]
    public void Settings_merge_refuses_unmergeable_json(string original) =>
        Assert.Throws<ClientConfigException>(
            () => GeminiCliConfigurator.BuildSettingsContent(original));

    [Fact]
    public void Env_merge_preserves_unmanaged_lines_and_existing_key_exactly()
    {
        const string original =
            "# user's file\r\n"
            + "UNRELATED_SECRET='a b c'\r\n"
            + "export GEMINI_API_KEY = \"real-key\"\r\n"
            + "GOOGLE_GEMINI_BASE_URL=https://old.example\r\n";

        var content = GeminiCliConfigurator.BuildEnvContent(original, new BridgeConnection(9000));
        Assert.Contains("# user's file\r\n", content, StringComparison.Ordinal);
        Assert.Contains("UNRELATED_SECRET='a b c'\r\n", content, StringComparison.Ordinal);
        Assert.Contains("export GEMINI_API_KEY = \"real-key\"\r\n", content, StringComparison.Ordinal);
        Assert.Contains("GOOGLE_GEMINI_BASE_URL=http://localhost:9000/gemini\r\n", content, StringComparison.Ordinal);
        Assert.Contains("GEMINI_MODEL=gpt-6.2-sol\r\n", content, StringComparison.Ordinal);
        Assert.Equal(content, GeminiCliConfigurator.BuildEnvContent(content, new BridgeConnection(9000)));
    }

    [Fact]
    public void Env_merge_adds_non_secret_placeholder_only_when_key_is_missing()
    {
        var content = GeminiCliConfigurator.BuildEnvContent(null, new BridgeConnection(8765));
        Assert.Contains("GOOGLE_GEMINI_BASE_URL=http://localhost:8765/gemini", content);
        Assert.Contains("GEMINI_MODEL=gpt-6.2-sol", content);
        Assert.Contains("GEMINI_API_KEY=copilot-bridge", content);
    }

    [Fact]
    public void Compound_plan_writes_backs_up_and_becomes_a_no_op()
    {
        var root = TempDirectory();
        var oldHome = Environment.GetEnvironmentVariable("GEMINI_CLI_HOME");
        try
        {
            Environment.SetEnvironmentVariable("GEMINI_CLI_HOME", root);
            var directory = Path.Combine(root, ".gemini");
            Directory.CreateDirectory(directory);
            var envPath = Path.Combine(directory, ".env");
            var settingsPath = Path.Combine(directory, "settings.json");
            File.WriteAllText(envPath, "OTHER=keep\nGOOGLE_GEMINI_BASE_URL=http://old/gemini\n");
            File.WriteAllText(settingsPath, "{\"theme\":\"Dracula\"}\n");

            var configurator = new GeminiCliConfigurator();
            var first = configurator.Plan(new BridgeConnection(8765), ConfigScope.Global);
            Assert.Equal(2, first.Files.Count);
            Assert.False(first.IsNoOp);
            var backups = configurator.Apply(first);
            Assert.Equal(2, backups.Count);
            Assert.All(backups, path => Assert.True(File.Exists(path)));

            var second = configurator.Plan(new BridgeConnection(8765), ConfigScope.Global);
            Assert.True(second.IsNoOp);
            Assert.Empty(configurator.Apply(second));

            var state = configurator.Read(new BridgeConnection(8765), ConfigScope.Global);
            Assert.True(state.ConfiguredForBridge);
            Assert.False(state.Drifted);
            Assert.Contains(state.Details, line => line == "GEMINI_MODEL: gpt-6.2-sol");
            Assert.Contains(state.Details, line => line == "GEMINI_API_KEY: present (value hidden)");
        }
        finally
        {
            Environment.SetEnvironmentVariable("GEMINI_CLI_HOME", oldHome);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Status_reports_settings_only_drift_without_printing_key_value()
    {
        var root = TempDirectory();
        var oldHome = Environment.GetEnvironmentVariable("GEMINI_CLI_HOME");
        try
        {
            Environment.SetEnvironmentVariable("GEMINI_CLI_HOME", root);
            var directory = Path.Combine(root, ".gemini");
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, ".env"),
                "GOOGLE_GEMINI_BASE_URL=http://localhost:8765/gemini\n"
                + "GEMINI_MODEL=gpt-6.2-sol\n"
                + "GEMINI_API_KEY=super-secret\n");
            File.WriteAllText(Path.Combine(directory, "settings.json"),
                "{\"security\":{\"auth\":{\"selectedType\":\"oauth-personal\"}}}");

            var state = new GeminiCliConfigurator().Read(
                new BridgeConnection(8765), ConfigScope.Global);
            Assert.True(state.Drifted);
            Assert.Single(state.AdditionalDriftFacts!);
            Assert.Contains("selectedType", state.AdditionalDriftFacts![0]);
            Assert.DoesNotContain(state.Details, line => line.Contains("super-secret", StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable("GEMINI_CLI_HOME", oldHome);
            Directory.Delete(root, recursive: true);
        }
    }

    private static string TempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "copilot-bridge-gemini-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
