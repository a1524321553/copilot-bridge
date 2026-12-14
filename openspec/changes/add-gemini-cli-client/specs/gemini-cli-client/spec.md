## ADDED Requirements

### Requirement: Gemini content endpoints

The bridge SHALL serve Gemini Developer API `generateContent`,
`streamGenerateContent`, and `countTokens` calls below `/gemini` for both
`v1beta` and `v1`. It SHALL accept the model identifier from the URL and SHALL
leave existing `/cc` and `/codex` routes unchanged.

#### Scenario: Unary generation is served

- **WHEN** a Google GenAI client posts to `/gemini/v1beta/models/gpt-6.2-sol:generateContent`
- **THEN** the bridge returns one Gemini `GenerateContentResponse` JSON object.

#### Scenario: Streaming generation is served

- **WHEN** a Google GenAI client posts to `/gemini/v1beta/models/gpt-6.2-sol:streamGenerateContent?alt=sse`
- **THEN** the bridge returns `text/event-stream`
- **AND** every client-visible record uses the `data: <json>` Gemini SSE form.

#### Scenario: Unsupported action or version is rejected

- **WHEN** the path names an unsupported API version or model action
- **THEN** the bridge returns a non-success Google-style error before running the pipeline.

### Requirement: Gemini requests translate through the shared IR

The bridge SHALL adapt Gemini system instructions, content roles and parts,
function declarations, function-calling policy, generation limits, JSON output
schema, and thinking settings into the typed Anthropic-shape IR, run the shared
pipeline, and select the existing upstream strategy from the resolved model.

#### Scenario: Text conversation reaches an existing backend

- **WHEN** Gemini CLI sends user/model text history for `gpt-6.2-sol`
- **THEN** the inbound adapter produces equivalent IR messages
- **AND** the existing Responses strategy serves the request without a Gemini-specific upstream strategy.

#### Scenario: Inline image is preserved

- **WHEN** a Gemini user part contains base64 `inlineData` with an image MIME type
- **THEN** the IR contains an equivalent base64 image block and the target strategy receives vision input.

#### Scenario: Unsupported semantic part fails clearly

- **WHEN** a request contains a Google-only content part that cannot be represented without semantic loss
- **THEN** the endpoint returns a client-visible invalid-argument error rather than silently converting it to text.

### Requirement: Gemini function calls round-trip

Function declarations SHALL map to IR tools. Model `functionCall` parts and user
`functionResponse` parts SHALL map to paired IR tool-use/tool-result blocks with
their IDs preserved. The adapter SHALL unwrap `functionResponse.response.output`;
string output remains a string, while other JSON values are JSON-encoded as a
string so Responses never receives an invalid object-valued function output.
Legacy calls without IDs SHALL receive a deterministic ID paired with the matching response.

#### Scenario: Function declaration reaches the backend

- **WHEN** Gemini CLI declares a shell function with a JSON object schema
- **THEN** the corresponding IR tool retains its name, description, properties, and required fields.

#### Scenario: Streaming function call is complete

- **WHEN** the IR stream supplies a tool call through multiple JSON argument deltas
- **THEN** the Gemini stream emits one complete `functionCall.args` object at block stop
- **AND** never emits malformed partial JSON as an argument object.

#### Scenario: Function result is echoed on the next turn

- **WHEN** Gemini CLI sends a `functionResponse` with the prior call ID
- **THEN** the backend request contains a tool result paired to that same call.

### Requirement: Reasoning carriers survive Gemini turns

The bridge SHALL translate visible thinking and opaque reasoning signatures
between Gemini parts and IR thinking/redacted-thinking blocks without exposing
opaque reasoning as assistant text. Because Gemini CLI drops `thought:true`
parts from replay history, an opaque bridge carrier SHALL ride the next retained
text or function-call part's `thoughtSignature` and SHALL be split back into a
separate IR reasoning block on the next request.

#### Scenario: Opaque reasoning is replayable but hidden

- **WHEN** the backend returns an opaque reasoning carrier
- **THEN** Gemini receives it as a thought signature on a thought part
- **AND** a later Gemini request reconstructs the carrier for backend replay.

### Requirement: Gemini response and usage fidelity

The outbound adapter SHALL map IR text, thinking, tool calls, finish reason, and
usage into Gemini response fields for both buffered and streaming responses.

#### Scenario: Token counts are mapped

- **WHEN** the IR terminal reports input, output, cached-input, and reasoning token counts
- **THEN** Gemini usage metadata reports coherent prompt, candidate, cached, thought, and total counts.

#### Scenario: Maximum output is distinguishable

- **WHEN** the IR stop reason is `max_tokens`
- **THEN** Gemini receives finish reason `MAX_TOKENS`, not normal `STOP`.

### Requirement: Route-aware token counting

The Gemini `countTokens` endpoint SHALL translate the request through the same
model routing and backend count construction as generation and SHALL return the
calibrated Copilot count as Gemini `totalTokens`. It SHALL NOT use a local
character-count estimate.

#### Scenario: Responses model count is calibrated

- **WHEN** Gemini CLI counts a request for a Responses-backed model
- **THEN** the bridge builds the equivalent backend count request, applies the
  established admission calibration, and returns `{ "totalTokens": N }`.

### Requirement: Gemini errors are client-native

Before a stream starts, invalid requests, unknown models, and upstream failures
SHALL use Google's `error.code/status/message` envelope. After streaming starts,
the bridge SHALL emit an SSE data error object the Google SDK recognizes.

#### Scenario: Unknown model is understandable to Gemini CLI

- **WHEN** the shared router rejects the URL model
- **THEN** Gemini CLI receives a non-success response with an `INVALID_ARGUMENT` error message naming the model.

### Requirement: Client compatibility requires real execution

Gemini CLI support SHALL not be reported verified until a real current Gemini
CLI runs a multi-turn, multi-tool task through a bridge subprocess, executes the
tool calls, and completes without client-side protocol or dispatch errors.

#### Scenario: Real-client acceptance

- **WHEN** the implementation is ready to ship
- **THEN** a `Kind=ClientBehavior` Gemini case exercises text plus at least two tool calls and the echo turn
- **AND** the verdict comes from Gemini CLI's own completion/tool evidence, not only bridge HTTP status or unit tests.
