using System.Runtime.Versioning;
using Xunit;
using Xunit.Abstractions;

namespace CopilotBridge.Playground.Headless;

/// <summary>
/// Real Gemini CLI actuator for the Google-wire client edge. Semantic success is
/// judged from this run's stream-json transcript plus bridge trace, not from xUnit
/// or a bridge HTTP status.
/// </summary>
[SupportedOSPlatform("windows")]
[Trait("Category", "Integration")]
[Trait("Kind", "ClientBehavior")]
public sealed class GeminiCliBehaviorTests
{
    private readonly ITestOutputHelper _output;

    public GeminiCliBehaviorTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task GeminiCli_GoogleWire_MultiToolChain_ProducesTranscriptForVerdict()
    {
        const string caseId = "gemini-cli-google-wire-multitool";
        const string canary = "gemini-bridge-canary-73184";
        await using var bridge = await ServeProcess.StartAsync(new ServeInvocation(
            ServeScenario.Passthrough,
            CredentialStagingMode: CredentialStagingMode.CopilotPluginVersionThree));
        using var work = ClientBehaviorSupport.NewWorkDir(caseId);
        using var home = ClientBehaviorSupport.NewWorkDir(caseId + "-home");
        var bridgePort = new Uri(bridge.BaseUrl).Port;
        var configResult = await GeminiProcess.ConfigureAsync(home.Path, bridgePort);
        Assert.Equal(0, configResult.ExitCode);

        var prompt =
            "You must actually call run_shell_command to create cbridge_probe.txt containing exactly "
            + canary
            + ". Then you must call read_file on cbridge_probe.txt; do not use shell to read it. "
            + "After both tool calls succeed, answer with exactly the file contents and stop.";
        var result = await GeminiProcess.RunAsync(new GeminiInvocation(
            BridgeBaseUrl: bridge.BaseUrl,
            Prompt: prompt,
            Model: ClientBehaviorSupport.LatestGeminiBackend,
            WorkingDirectory: work.Path,
            GeminiHome: home.Path,
            UseConfiguredFiles: true,
            Timeout: TimeSpan.FromMinutes(8)));

        var stamp = ClientBehaviorSupport.Stamp();
        var manifestPath = BehaviorRun.Write(
            new BehaviorManifest(
                CaseId: caseId,
                Client: "gemini",
                Route: "/gemini",
                Model: ClientBehaviorSupport.LatestGeminiBackend,
                Scenario: ServeScenario.Passthrough,
                ClientExitCode: result.ExitCode,
                DurationSeconds: result.Duration.TotalSeconds,
                TraceDir: bridge.TraceDir,
                DispatchLogPath: null,
                DispatchSinceUnix: 0,
                DispatchUntilUnix: 0,
                Prompt: prompt),
            result.Stdout,
            "[config stdout]\n" + configResult.Stdout
            + "\n[config stderr]\n" + configResult.Stderr
            + "\n[client stderr]\n" + result.Stderr,
            stamp,
            out _,
            out _,
            bridge.StderrAll);

        _output.WriteLine($"bridge={bridge.BaseUrl} trace={bridge.TraceDir}");
        _output.WriteLine($"Gemini CLI exit={result.ExitCode} duration={result.Duration}");
        _output.WriteLine($"[manifest] {manifestPath}");
        _output.WriteLine(
            "[verdict] require stream-json init, run_shell_command tool_use→tool_result, "
            + "read_file tool_use→tool_result, exact final canary, matching bridge call/output "
            + "round-trips, and no client error event.");

        ClientBehaviorSupport.AssertHarnessProducedEvidence(
            result.ExitCode, bridge.TraceDir, manifestPath);
    }
}
