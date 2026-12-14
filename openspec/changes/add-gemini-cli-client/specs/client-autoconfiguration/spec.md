## ADDED Requirements

### Requirement: Gemini CLI global configuration

The CLI SHALL expose `config gemini-cli`. It SHALL target Gemini CLI's global
user configuration only, honor `GEMINI_CLI_HOME`, and accept the shared `--port`,
`--dry-run`, and `--show-content` options. `config status` SHALL include Gemini
CLI without writing either file.

#### Scenario: Command writes both required files

- **WHEN** the user runs `config gemini-cli`
- **THEN** the command plans and applies the managed edits to global
  `.gemini/settings.json` and `.gemini/.env`
- **AND** starts no web host or background service.

#### Scenario: Custom Gemini CLI home is honored

- **WHEN** `GEMINI_CLI_HOME` points at another user root
- **THEN** both target files are resolved below that root's `.gemini` directory.

### Requirement: Gemini connection and auth facts

The configurator SHALL set `GOOGLE_GEMINI_BASE_URL` to
`http://localhost:{port}/gemini`, set `GEMINI_MODEL` to the bridge's existing
verified default `gpt-6.2-sol`, and set
`security.auth.selectedType = "gemini-api-key"`. It SHALL add the non-secret
`GEMINI_API_KEY=copilot-bridge` placeholder only when that key is absent.

#### Scenario: Existing API key is preserved

- **WHEN** `.env` already defines `GEMINI_API_KEY`
- **THEN** configuration preserves its exact assignment while updating the base URL and model.

#### Scenario: Missing API key gets a placeholder

- **WHEN** `.env` has no `GEMINI_API_KEY`
- **THEN** the configurator adds `GEMINI_API_KEY=copilot-bridge`
- **AND** writes no GitHub or Copilot credential.

#### Scenario: Port override controls Gemini base URL

- **WHEN** the user supplies `--port 18765`
- **THEN** the written base URL is `http://localhost:18765/gemini`.

### Requirement: Compound plans remain safe and surgical

A configuration plan SHALL describe every file it may change. Dry-run SHALL
list all target files and write none. Apply SHALL back up each existing changed
file and replace each file atomically. Re-running unchanged inputs SHALL write
nothing.

Gemini settings JSON SHALL preserve every unmanaged key/value. Gemini `.env`
editing SHALL replace only exact managed key assignments, preserving unrelated
lines, comments, ordering, quoting, and secrets byte-for-byte.

#### Scenario: Dry run is truthful for both files

- **WHEN** `config gemini-cli --dry-run` runs
- **THEN** it lists both planned files and their managed edits
- **AND** neither file is created, modified, or backed up.

#### Scenario: Existing Gemini settings survive

- **WHEN** settings contain themes, tools, MCP servers, model configuration, or other auth fields
- **THEN** only `security.auth.selectedType` changes and every unrelated value remains unchanged.

#### Scenario: Existing env content survives

- **WHEN** `.env` contains comments, blank lines, quoted values, and unrelated secrets
- **THEN** those bytes remain unchanged while the three managed keys are updated or filled according to policy.

#### Scenario: Compound re-run is a no-op

- **WHEN** both files already contain the intended managed values
- **THEN** the plan is a no-op and creates no new backup or temporary file.

### Requirement: Gemini status reports compound drift

`config status` SHALL report the current Gemini base URL and model plus missing
or stale selected-auth and placeholder/key presence facts. A user-supplied API
key value SHALL never be printed.

#### Scenario: One-file drift is visible

- **WHEN** `.env` points at the expected bridge but settings select another auth type
- **THEN** status reports Gemini CLI as drifted and identifies only the stale auth selection.
