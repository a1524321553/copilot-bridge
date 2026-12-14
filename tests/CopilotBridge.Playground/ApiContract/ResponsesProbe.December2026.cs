using System.Text.Json.Nodes;
using CopilotBridge.Playground.Contract;
using Xunit;

namespace CopilotBridge.Playground;

public partial class ResponsesProbe
{
    private const string Gpt63Astra = "gpt-6.3-astra";

    private static string DecemberEvidenceDirectory()
    {
        var directory = Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(ContractSnapshot.PathFor(ResponsesSnapshotFile))!,
            "..", "tests", "behavior-runs", "model-sync-20261214"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    /// <summary>Observe the exact backend contract before registering GPT-6.3 Astra.</summary>
    [Fact]
    public async Task December2026_Gpt63Astra_CandidateContract_Probe()
    {
        using var client = new PlaygroundClient();
        var (status, body) = await ProbeRetry.WithRetry(
            () => client.TryPostResponsesAsync(LivenessBody(Gpt63Astra)),
            Gpt63Astra + " liveness");
        _output.WriteLine(
            $"[{Gpt63Astra}] liveness -> {(int)status}: {Truncate(body, 2000)}");
        await File.WriteAllTextAsync(
            Path.Combine(DecemberEvidenceDirectory(), Gpt63Astra + "-liveness.json"),
            new JsonObject { ["status"] = (int)status, ["body"] = body }.ToJsonString());

        Assert.True(
            WireAcceptance.IsAccepted(status, body, Gpt63Astra + " liveness"),
            $"{Gpt63Astra} liveness failed with HTTP {(int)status}: {body}");

        var facts = await ProbeResponsesModelFactsAsync(client, Gpt63Astra);
        await File.WriteAllTextAsync(
            Path.Combine(DecemberEvidenceDirectory(), Gpt63Astra + "-facts.json"),
            facts.ToJsonString(new() { WriteIndented = true }));
        _output.WriteLine($"[{Gpt63Astra}] facts: {facts.ToJsonString()}");
        AssertCatalogMatchesLive(
            new JsonObject { [Gpt63Astra] = facts.DeepClone() },
            requireCompleteCatalog: false);

        var persistentPayload = new JsonObject
        {
            ["model"] = Gpt63Astra,
            ["instructions"] = "Reply with exactly: ok",
            ["input"] = "reply: ok",
            ["stream"] = false,
            ["store"] = false,
            ["reasoning"] = new JsonObject { ["effort"] = "persistent" },
            ["include"] = new JsonArray("reasoning.encrypted_content"),
        }.ToJsonString();
        var (persistentStatus, persistentBody) = await ProbeRetry.WithRetry(
            () => client.TryPostResponsesAsync(persistentPayload),
            Gpt63Astra + " effort=persistent");
        _output.WriteLine(
            $"[{Gpt63Astra}] effort=persistent -> {(int)persistentStatus}: {persistentBody}");
        await File.WriteAllTextAsync(
            Path.Combine(DecemberEvidenceDirectory(), Gpt63Astra + "-persistent.json"),
            new JsonObject
            {
                ["status"] = (int)persistentStatus,
                ["body"] = persistentBody,
            }.ToJsonString(new() { WriteIndented = true }));
        Assert.False(WireAcceptance.IsAccepted(
            persistentStatus,
            persistentBody,
            Gpt63Astra + " effort=persistent"));
        Assert.DoesNotContain(
            "persistent",
            new CopilotBridge.Cli.Pipeline.Routing.CodexModelProfileCatalog()
                .Get(Gpt63Astra)!.AcceptedEfforts);
    }
}
