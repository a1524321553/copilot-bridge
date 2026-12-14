using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CopilotBridge.Cli.Hosting.ClientConfig;

/// <summary>
/// Configures Gemini CLI's global settings JSON and dotenv file. The base URL
/// uses Gemini CLI's official Google gateway override while the selected model
/// is an already verified bridge backend model, not an unprobed Gemini model.
/// </summary>
internal sealed partial class GeminiCliConfigurator : IClientConfigurator
{
    internal const string DefaultModel = "gpt-6.2-sol";
    internal const string BaseUrlKey = "GOOGLE_GEMINI_BASE_URL";
    internal const string ModelKey = "GEMINI_MODEL";
    internal const string ApiKey = "GEMINI_API_KEY";
    internal const string ApiKeyPlaceholder = "copilot-bridge";
    internal const string SelectedAuthType = "gemini-api-key";

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string ClientId => "gemini-cli";
    public IReadOnlyList<ConfigScope> SupportedScopes { get; } = [ConfigScope.Global];

    public ConfigPlan Plan(BridgeConnection connection, ConfigScope scope)
    {
        EnsureGlobal(scope);
        var (settingsPath, envPath) = ResolvePaths();
        var originalSettings = File.Exists(settingsPath) ? File.ReadAllText(settingsPath) : null;
        var originalEnv = File.Exists(envPath) ? File.ReadAllText(envPath) : null;

        var settings = BuildSettingsContent(originalSettings);
        var env = BuildEnvContent(originalEnv, connection);
        return new ConfigPlan(
            ClientId,
            scope,
            envPath,
            env,
            originalEnv,
            [
                $"set {BaseUrlKey} = {connection.GeminiCliBaseUrl}",
                $"set {ModelKey} = {DefaultModel}",
                originalEnv is not null && HasEnvAssignment(originalEnv, ApiKey)
                    ? $"kept {ApiKey} (already set; value not shown)"
                    : $"set {ApiKey} = {ApiKeyPlaceholder} (non-secret placeholder)",
                $"set security.auth.selectedType = {SelectedAuthType}",
                "preserved all unrelated Gemini settings and .env lines",
            ],
            AdditionalFiles:
            [
                new ConfigFileEdit(settingsPath, settings, originalSettings),
            ]);
    }

    public IReadOnlyList<string> Apply(ConfigPlan plan) => ConfigFileWriter.WriteAll(plan);

    public ConfigState Read(BridgeConnection connection, ConfigScope scope)
    {
        EnsureGlobal(scope);
        var (settingsPath, envPath) = ResolvePaths();
        var envExists = File.Exists(envPath);
        var settingsExists = File.Exists(settingsPath);
        var env = envExists ? File.ReadAllText(envPath) : null;

        var currentBaseUrl = ReadEnvValue(env, BaseUrlKey);
        var currentModel = ReadEnvValue(env, ModelKey);
        var apiKeyPresent = env is not null && HasEnvAssignment(env, ApiKey);
        var pointsAtBridge = currentBaseUrl is not null
            && currentBaseUrl.TrimEnd('/').EndsWith("/gemini", StringComparison.Ordinal);

        string? authType = null;
        var settingsReadable = true;
        if (settingsExists)
        {
            try
            {
                var root = JsonNode.Parse(File.ReadAllText(settingsPath)) as JsonObject;
                settingsReadable = root is not null;
                if (root?["security"] is JsonObject security
                    && security["auth"] is JsonObject auth)
                    authType = AsString(auth["selectedType"]);
            }
            catch (JsonException)
            {
                settingsReadable = false;
            }
        }

        var details = new List<string>
        {
            $"env file: {envPath}",
            $"settings file: {settingsPath}",
            $"{BaseUrlKey}: {currentBaseUrl ?? "(unset)"}",
            $"{ModelKey}: {currentModel ?? "(unset)"}",
            $"{ApiKey}: {(apiKeyPresent ? "present (value hidden)" : "(unset)")}",
            settingsReadable
                ? $"security.auth.selectedType: {authType ?? "(unset)"}"
                : "security.auth.selectedType: unreadable (settings JSON is malformed)",
        };

        var drift = new List<string>();
        if (pointsAtBridge && !string.Equals(currentModel, DefaultModel, StringComparison.Ordinal))
            drift.Add($"{ModelKey} is not {DefaultModel}");
        if (pointsAtBridge && !apiKeyPresent)
            drift.Add($"required {ApiKey} placeholder/key is missing");
        if (pointsAtBridge && !string.Equals(authType, SelectedAuthType, StringComparison.Ordinal))
            drift.Add($"security.auth.selectedType is not {SelectedAuthType}");
        if (pointsAtBridge && !settingsReadable)
            drift.Add("settings JSON is unreadable");

        return new ConfigState(
            ClientId,
            scope,
            envPath,
            Exists: envExists || settingsExists,
            ConfiguredForBridge: pointsAtBridge,
            CurrentBaseUrl: pointsAtBridge ? currentBaseUrl : null,
            ExpectedBaseUrl: connection.GeminiCliBaseUrl,
            Details: details,
            AdditionalDriftFacts: drift);
    }

    internal static string BuildSettingsContent(string? original)
    {
        var root = ParseObjectOrThrow(original, "Gemini settings");
        var security = GetOrCreateObject(root, "security");
        var auth = GetOrCreateObject(security, "auth");
        auth["selectedType"] = SelectedAuthType;
        return root.ToJsonString(WriteOptions) + "\n";
    }

    internal static string BuildEnvContent(string? original, BridgeConnection connection)
    {
        var content = original ?? "";
        content = UpsertEnv(content, BaseUrlKey, connection.GeminiCliBaseUrl, preserveExisting: false);
        content = UpsertEnv(content, ModelKey, DefaultModel, preserveExisting: false);
        content = UpsertEnv(content, ApiKey, ApiKeyPlaceholder, preserveExisting: true);
        return content;
    }

    private static string UpsertEnv(
        string content, string key, string value, bool preserveExisting)
    {
        var regex = AssignmentRegex(key);
        var matches = regex.Matches(content);
        if (matches.Count > 0)
        {
            if (preserveExisting) return content;
            return regex.Replace(content, match =>
                key + "=" + value + match.Groups["eol"].Value);
        }

        var newline = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        if (content.Length > 0 && !content.EndsWith("\n", StringComparison.Ordinal))
            content += newline;
        return content + key + "=" + value + newline;
    }

    private static bool HasEnvAssignment(string content, string key) =>
        AssignmentRegex(key).IsMatch(content);

    private static string? ReadEnvValue(string? content, string key)
    {
        if (content is null) return null;
        var match = AssignmentRegex(key).Match(content);
        if (!match.Success) return null;
        var value = match.Groups["value"].Value.Trim();
        if (value.Length >= 2
            && ((value[0] == '"' && value[^1] == '"')
                || (value[0] == '\'' && value[^1] == '\'')))
            value = value[1..^1];
        return value;
    }

    private static Regex AssignmentRegex(string key) => new(
        $@"(?m)^[ \t]*(?:export[ \t]+)?{Regex.Escape(key)}[ \t]*=[ \t]*(?<value>[^\r\n]*)(?<eol>\r?\n|$)",
        RegexOptions.CultureInvariant);

    private static JsonObject GetOrCreateObject(JsonObject parent, string property)
    {
        if (!parent.TryGetPropertyValue(property, out var node))
        {
            var created = new JsonObject();
            parent[property] = created;
            return created;
        }
        return node as JsonObject
            ?? throw new ClientConfigException(
                $"Existing Gemini settings '{property}' value is not a JSON object. Refusing to replace it.");
    }

    private static JsonObject ParseObjectOrThrow(string? content, string label)
    {
        if (string.IsNullOrWhiteSpace(content)) return new JsonObject();
        try
        {
            return JsonNode.Parse(content) as JsonObject
                ?? throw new ClientConfigException(
                    $"Existing {label} file is valid JSON but not a JSON object. Refusing to overwrite it.");
        }
        catch (JsonException ex)
        {
            throw new ClientConfigException(
                $"Existing {label} file is not valid JSON. Refusing to overwrite it. Parser said: {ex.Message}");
        }
    }

    private static string? AsString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static (string SettingsPath, string EnvPath) ResolvePaths()
    {
#if DEBUG
        if (Environment.GetEnvironmentVariable(
                "COPILOT_BRIDGE_TEST_GEMINI_HOME") is { Length: > 0 } testHome)
            return UnderHome(testHome);
#endif
        var home = Environment.GetEnvironmentVariable("GEMINI_CLI_HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return UnderHome(Path.GetFullPath(home));
    }

    private static (string SettingsPath, string EnvPath) UnderHome(string home)
    {
        var directory = Path.Combine(home, ".gemini");
        return (Path.Combine(directory, "settings.json"), Path.Combine(directory, ".env"));
    }

    private static void EnsureGlobal(ConfigScope scope)
    {
        if (scope != ConfigScope.Global)
            throw new ArgumentOutOfRangeException(nameof(scope), scope,
                "Gemini CLI configuration is global-only.");
    }
}
