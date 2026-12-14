## Why

The bridge currently serves Claude Code and Codex, while Gemini CLI remains a
roadmap-only client. Current Gemini CLI releases already expose the stable
`GOOGLE_GEMINI_BASE_URL` override and send the Google Generative Language wire
shape through `@google/genai`, so the missing work is entirely in this bridge:
client configuration plus Gemini-to-IR and IR-to-Gemini adapters.

Supporting the client does not require guessing a new Copilot model profile.
Gemini CLI can name an existing bridge-supported model, allowing the new client
edge to reuse the already verified Anthropic and Responses backend strategies.

## What Changes

- Add typed Gemini Developer API endpoints under `/gemini` for unary generation,
  SSE streaming, and token counting on both `v1beta` and `v1` paths.
- Add Gemini request/response DTOs and source-generated JSON metadata, a
  Gemini-to-Anthropic-IR inbound adapter, and an Anthropic-IR-to-Gemini outbound
  adapter. Text, images, system instructions, function declarations, function
  calls/results, reasoning carriers, finish reasons, and usage accounting are
  translated through the shared IR pipeline.
- Add `config gemini-cli`, extending the existing isolated configuration command
  to surgically update Gemini CLI's global `settings.json` and `.env`. It points
  `GOOGLE_GEMINI_BASE_URL` at `/gemini`, selects API-key auth with a non-secret
  placeholder when needed, and selects the existing `gpt-6.2-sol` backend model.
- Generalize a config plan from one file to an ordered set of file edits so dry
  runs, backups, idempotence, and status remain honest for Gemini CLI's two-file
  configuration.
- Update the architecture and setup documentation from roadmap-only to the
  implemented client boundary.

This change does **not** add or claim support for a `gemini-*` Copilot backend
model, implement Copilot's legacy `/chat/completions` backend, or add Vertex AI,
Google OAuth/Code Assist, file upload, embeddings, or Live API endpoints.

## Capabilities

### New Capabilities

- `gemini-cli-client`: Gemini CLI configuration and Google Generative Language
  request/response translation through the bridge's shared IR and existing
  verified Copilot backend models.

### Modified Capabilities

- `client-autoconfiguration`: add a compound, global-only Gemini CLI
  configurator while retaining safe, isolated, surgical writes.

## Impact

- **New code:** Gemini DTOs, adapters, generate/count endpoints, and a Gemini CLI
  configurator.
- **Small shared changes:** source-gen registrations, endpoint/DI wiring,
  `BridgeConnection.GeminiCliBaseUrl`, and multi-file config-plan support.
- **Tests:** contract tests for Gemini wire translation and compound config
  preservation; a real Gemini CLI multi-tool behavior run is the final client
  acceptance gate.
- **No new package dependency** and no change to the existing `/cc` or `/codex`
  wire contracts.
