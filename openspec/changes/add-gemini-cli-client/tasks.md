# Implementation Tasks

## 1. Ground the client contract

- [x] 1.1 Pin and inspect current official Gemini CLI and `@google/genai` source revisions.
- [x] 1.2 Record the base-URL, auth, path, SSE, tool-call, thought-signature, and token-count facts in the design.
- [x] 1.3 Define the scope boundary: existing verified bridge models only; no new `gemini-*` backend profile.

## 2. Typed Gemini wire surface

- [x] 2.1 Add request/response/error/count DTOs for the CLI-used Gemini Developer API subset.
- [x] 2.2 Register every Gemini top-level and converter-reached type in `JsonContext` for Native AOT.
- [x] 2.3 Add contract fixtures for text, inline image, tools/results, thinking signatures, generation config, usage, and errors.

## 3. Gemini adapters

- [x] 3.1 Implement Gemini request -> Anthropic IR mapping for system/content/media/tools/tool choice/generation settings.
- [x] 3.2 Preserve or deterministically pair function-call IDs and reasoning carriers across turns.
- [x] 3.3 Implement buffered Anthropic IR -> Gemini response translation.
- [x] 3.4 Implement streaming Anthropic IR -> Gemini SSE translation, buffering tool arguments until valid complete JSON.
- [x] 3.5 Add from-contract adapter tests, including malformed/unsupported semantic input rejection.

## 4. Gemini endpoints

- [x] 4.1 Map `v1beta` and `v1` unary/stream generation routes and run them through the shared pipeline.
- [x] 4.2 Implement Google-style pre-stream and in-stream error envelopes.
- [x] 4.3 Implement route-aware `countTokens` with Responses calibration and Gemini `{totalTokens}` output.
- [x] 4.4 Wire scoped adapters and endpoints into DI/startup without changing `/cc` or `/codex` behavior.
- [x] 4.5 Add endpoint contract tests for content types, paths, actions, errors, and count response shape.

## 5. Compound client configuration

- [x] 5.1 Generalize `ConfigPlan`/writer/command output to support multiple atomic file edits and backups.
- [x] 5.2 Add `BridgeConnection.GeminiCliBaseUrl` and `GeminiCliConfigurator` for settings JSON plus `.env`.
- [x] 5.3 Add `config gemini-cli` and include it in `config status`.
- [x] 5.4 Add preservation, idempotence, dry-run, custom-home, placeholder, and drift tests.

## 6. Documentation

- [x] 6.1 Update README setup/status/roadmap for Gemini CLI and clearly name the existing-model boundary.
- [x] 6.2 Update `docs/pipeline-design.md` from future M4 placeholders to the implemented client edge.
- [x] 6.3 Add a dated design-log decision with the pinned official client/SDK revisions.

## 7. Verification (requires explicit user request under personal workflow rules)

- [x] 7.1 Run changed-file formatting, `git diff --check`, and targeted static checks.
- [x] 7.2 Run contract/unit tests and mutation-check the new assertions.
- [x] 7.3 Install/build a current real Gemini CLI if needed and add a `Kind=ClientBehavior` multi-tool case.
- [x] 7.4 Use the `real-client-verify` workflow to require client-owned execution evidence before claiming compatibility.
