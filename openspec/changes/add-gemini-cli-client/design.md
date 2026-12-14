## Context

Gemini CLI at official revision
`e98c23e8a77afc4fea24b014a37a8d38d4483169` uses `@google/genai` 1.30.0.
With `GOOGLE_GEMINI_BASE_URL=http://localhost:<port>/gemini`, that SDK sends:

- `POST /gemini/v1beta/models/{model}:generateContent`
- `POST /gemini/v1beta/models/{model}:streamGenerateContent?alt=sse`
- `POST /gemini/v1beta/models/{model}:countTokens`

The SDK accepts `v1` through `GOOGLE_GENAI_API_VERSION`, parses streaming
responses as `data: <GenerateContentResponse>\n\n`, and authenticates with
`x-goog-api-key`. The bridge does not use this downstream placeholder; it keeps
owning Copilot authentication through `AuthService`.

The bridge IR is the typed Anthropic Messages shape. Both working backend
strategies already consume that IR, so Gemini is a client-edge translation, not
a third upstream strategy.

## Goals / Non-Goals

**Goals**

- Run current Gemini CLI against existing verified bridge models.
- Preserve multi-turn function calls/results and opaque reasoning carriers.
- Support the unary, streaming, and token-count calls used by the CLI.
- Provide one-step, reversible global configuration without overwriting
  unrelated Gemini settings or environment variables.

**Non-goals**

- A new `gemini-*` Copilot model profile or a `/chat/completions` strategy.
- Vertex AI, Google Login/Code Assist, files, embeddings, batches, or Live API.
- Emulating Gemini's model catalog or availability service.
- Claiming client compatibility before a real Gemini CLI executes a multi-tool
  task and its own output confirms the calls ran.

## Decisions

### D1. Mount the Google wire shape under a client prefix

The bridge SHALL mount `v1beta` and `v1` forms below `/gemini`. The model remains
in the URL exactly as the Google SDK sends it. `generateContent` is buffered;
`streamGenerateContent` returns SSE data records with no named event field.

The endpoint ignores the downstream `x-goog-api-key` value. It still validates
the path/action and typed JSON body before entering the shared pipeline.

### D2. Translate through the existing Anthropic-shape IR

The inbound adapter maps:

- `systemInstruction.parts[].text` to IR system text blocks;
- `user` / `model` contents to `user` / `assistant` messages;
- ordinary text and inline images to text/image blocks;
- `functionCall` / `functionResponse` to `tool_use` / `tool_result`, preserving
  IDs and deterministically synthesizing a paired ID only for legacy ID-less
  history; Google's `response.output` wrapper is removed, and non-string JSON
  output is encoded as a string because Responses rejects object-valued output;
- thought text/signatures to IR thinking/redacted-thinking carriers;
- function declarations and function-calling mode to IR tools/tool choice;
- output-token, stop, temperature, JSON-schema, and thinking settings to the
  nearest typed IR fields.

Unsupported Google-only knobs are not silently reinterpreted as another
provider's field. They are either harmlessly ignored at this client boundary or
rejected when they would change semantics materially.

### D3. Emit complete Gemini parts, not partial function arguments

Text and visible thought deltas can be emitted as individual Gemini SSE chunks.
Anthropic `input_json_delta` fragments are buffered until the matching
`content_block_stop`, parsed as one JSON object, and then emitted as a complete
Gemini `functionCall`. This matches Gemini CLI's function-call consolidation and
avoids presenting malformed partial argument objects.

Visible IR thinking blocks become `{text, thought:true, thoughtSignature}`.
Gemini CLI intentionally omits `thought:true` parts from replay history, so a
redacted reasoning carrier is instead attached as `thoughtSignature` on the next
ordinary text or `functionCall` part. Gemini CLI preserves that part and echoes
the signature; the inbound adapter splits it back into an independent redacted
IR block before the text/tool block. The opaque value is never displayed.

The terminal chunk maps stop reason and usage:

- `tool_use` -> `STOP` with function-call parts already emitted;
- `max_tokens` -> `MAX_TOKENS`;
- normal completion -> `STOP`;
- input/output/cache/reasoning counts -> Gemini usage metadata.

### D4. Reuse verified backend routing; do not invent a Gemini model

The URL model becomes `MessagesRequest.Model` and enters the normal router.
`config gemini-cli` selects `gpt-6.2-sol`, whose Responses route/profile is
already live-probed and tracked. Users may later choose another model that the
bridge already supports.

An incoming `gemini-*` model still reaches the existing unimplemented
`CopilotOpenAi` branch and fails clearly. This change does not convert name
recognition into a support claim. Adding such a backend remains a separate
live-probed model-sync change.

### D5. Implement route-aware Gemini token counting

The count endpoint adapts the Google count body to the same IR, resolves the
target model with `ModelRoutePlanner`, constructs the backend-equivalent count
body, calls Copilot's existing `/v1/messages/count_tokens` metadata surface, and
returns `{totalTokens}`. Responses targets retain the existing admission
calibration. It SHALL not estimate from characters or bytes.

### D6. Generalize config plans to multiple files

`ConfigPlan` becomes an ordered collection of `ConfigFileEdit` values while
retaining primary-file compatibility accessors for existing configurators.
`ConfigFileWriter` applies each edit with the existing sibling backup and
same-directory temporary replacement. Dry-run lists every target and never
writes; apply reports every written file and backup.

The Gemini configurator owns only:

- `~/.gemini/settings.json`: `security.auth.selectedType = "gemini-api-key"`;
- `~/.gemini/.env`: `GOOGLE_GEMINI_BASE_URL`, `GEMINI_MODEL`, and a missing
  `GEMINI_API_KEY` placeholder.

`GEMINI_CLI_HOME` is honored as Gemini CLI's user-home override. JSON is merged
through `JsonNode`; `.env` is edited line-by-line, replacing only exact owned
assignments and preserving comments, ordering, quoting, and unrelated values.

### D7. Keep request observability and errors client-native

Gemini endpoints participate in the existing request audit and summary flow.
Pre-stream failures use Google's `{error:{code,status,message}}` envelope.
After an SSE response starts, a terminal error is emitted as a `data:` JSON
error record, which `@google/genai` recognizes and raises.

## Risks / Trade-offs

- Gemini CLI evolves quickly. The contract is pinned to official revisions and
  typed DTOs intentionally cover the CLI-used subset, not every Google API field.
- Two configuration files cannot be atomically replaced as one filesystem
  transaction. Each file remains individually atomic and backed up; a failure
  reports the exact completed/failed edit so recovery is deterministic.
- The official Gemini CLI v0.71.1 release bundle passed the real-client gate
  through an isolated config-generated settings/.env pair, two sequential tool
  executions, and three matching successful Copilot Responses turns. Future CLI
  releases can still drift and should reuse the same behavior actuator.
