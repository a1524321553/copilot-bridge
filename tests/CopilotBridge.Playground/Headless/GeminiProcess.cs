using System.Diagnostics;
using System.Text;

namespace CopilotBridge.Playground.Headless;

internal sealed record GeminiInvocation(
    string BridgeBaseUrl,
    string Prompt,
    string Model,
    string WorkingDirectory,
    string GeminiHome,
    bool UseConfiguredFiles = false,
    TimeSpan? Timeout = null);

internal sealed record GeminiResult(
    int ExitCode,
    string Stdout,
    string Stderr,
    TimeSpan Duration);

internal sealed record GeminiConfigResult(int ExitCode, string Stdout, string Stderr);

/// <summary>
/// Runs the official Gemini CLI release bundle in non-interactive stream-json
/// mode. The bundle path is explicit so the behavior verdict names the real
/// client bytes used; no npm shim or global user configuration participates.
/// </summary>
internal static class GeminiProcess
{
    private const string ScriptEnv = "GEMINI_CLI_JS";
    private const string NodeEnv = "GEMINI_NODE_EXE";

    public static async Task<GeminiResult> RunAsync(
        GeminiInvocation inv,
        CancellationToken ct = default)
    {
        var node = ResolveNode();
        var script = ResolveScript();
        if (!inv.UseConfiguredFiles)
            PrepareIsolatedSettings(inv.GeminiHome);

        var psi = new ProcessStartInfo
        {
            FileName = node,
            WorkingDirectory = inv.WorkingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add("--prompt");
        psi.ArgumentList.Add(inv.Prompt);
        if (!inv.UseConfiguredFiles)
        {
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(inv.Model);
        }
        psi.ArgumentList.Add("--output-format");
        psi.ArgumentList.Add("stream-json");
        psi.ArgumentList.Add("--approval-mode");
        psi.ArgumentList.Add("yolo");
        psi.ArgumentList.Add("--skip-trust");

        // Make the Google Developer API mode deterministic and independent of the
        // user's real Google/Gemini login and settings. The bridge ignores the
        // placeholder key and owns Copilot authentication itself.
        foreach (var inherited in new[]
        {
            "GOOGLE_GENAI_USE_GCA",
            "GOOGLE_GENAI_USE_VERTEXAI",
            "GOOGLE_API_KEY",
            "GOOGLE_CLOUD_PROJECT",
            "GOOGLE_CLOUD_PROJECT_ID",
            "GOOGLE_CLOUD_LOCATION",
            "GEMINI_DEFAULT_AUTH_TYPE",
            "GEMINI_CLI_AUTH_OVERRIDE",
        })
            psi.Environment.Remove(inherited);
        psi.Environment.Remove("GOOGLE_GEMINI_BASE_URL");
        psi.Environment.Remove("GEMINI_API_KEY");
        psi.Environment.Remove("GEMINI_MODEL");
        if (!inv.UseConfiguredFiles)
        {
            psi.Environment["GOOGLE_GEMINI_BASE_URL"] = inv.BridgeBaseUrl + "/gemini";
            psi.Environment["GEMINI_API_KEY"] = "copilot-bridge";
            psi.Environment["GEMINI_MODEL"] = inv.Model;
        }
        psi.Environment["GEMINI_CLI_HOME"] = inv.GeminiHome;
        psi.Environment["NO_COLOR"] = "1";
        psi.Environment["CI"] = "true";

        using var process = new Process { StartInfo = psi };
        var sw = Stopwatch.StartNew();
        process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);

        var timeout = inv.Timeout ?? TimeSpan.FromMinutes(8);
        var exited = await Task.Run(
            () => process.WaitForExit((int)timeout.TotalMilliseconds), ct);
        if (!exited)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
            throw new TimeoutException($"Gemini CLI did not exit within {timeout}.");
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        sw.Stop();
        return new GeminiResult(process.ExitCode, stdout, stderr, sw.Elapsed);
    }

    public static async Task<GeminiConfigResult> ConfigureAsync(
        string geminiHome,
        int port,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ServeProcess.LocateBridgeExecutable(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("config");
        psi.ArgumentList.Add("gemini-cli");
        psi.ArgumentList.Add("--port");
        psi.ArgumentList.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        psi.Environment["GEMINI_CLI_HOME"] = geminiHome;

        using var process = new Process { StartInfo = psi };
        process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        var exited = await Task.Run(() => process.WaitForExit(30_000), ct);
        if (!exited)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
            throw new TimeoutException("copilot-bridge config gemini-cli did not exit within 30 seconds.");
        }
        return new GeminiConfigResult(
            process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static void PrepareIsolatedSettings(string home)
    {
        var directory = Path.Combine(home, ".gemini");
        Directory.CreateDirectory(directory);
        File.WriteAllText(
            Path.Combine(directory, "settings.json"),
            "{\"security\":{\"auth\":{\"selectedType\":\"gemini-api-key\"}}}\n");
    }

    private static string ResolveScript()
    {
        var path = Environment.GetEnvironmentVariable(ScriptEnv);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException(
                $"Set {ScriptEnv} to the official Gemini CLI bundle's gemini.js.", path);
        return Path.GetFullPath(path);
    }

    private static string ResolveNode()
    {
        var configured = Environment.GetEnvironmentVariable(NodeEnv);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (!File.Exists(configured))
                throw new FileNotFoundException($"{NodeEnv} points at a missing file.", configured);
            return Path.GetFullPath(configured);
        }

        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator)
                     .Where(static item => !string.IsNullOrWhiteSpace(item)))
        {
            var candidate = Path.Combine(directory, "node.exe");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException(
            $"Could not locate node.exe. Set {NodeEnv} explicitly.");
    }
}
