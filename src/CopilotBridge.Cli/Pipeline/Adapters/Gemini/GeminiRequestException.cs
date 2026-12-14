namespace CopilotBridge.Cli.Pipeline.Adapters.Gemini;

/// <summary>Client-visible invalid Gemini request detected at the adapter edge.</summary>
internal sealed class GeminiRequestException(string message) : System.Exception(message);
