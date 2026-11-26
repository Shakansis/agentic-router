# Real Codex/cloud continuity acceptance — 2026-11-12

The user explicitly authorized a cheap real OpenAI test using AR's existing key,
the installed Codex harness, and both cloud/local supervision directions. The
objective was crash and continuity verification, rather than answer quality.

Tested application commit: `cb1d4fe`. Codex: `0.167.0-alpha.4.1`.
Cloud model: `openai::gpt-5.4-mini`. Local model: `qwen3.8:27b-q4_K_M`.
No provider or harness was simulated in this acceptance run.

## Environment and boundaries

- A separate Host, data directory and disposable trusted workspace were used.
  The user's normal configuration, history and workspace were not edited.
- Only the existing encrypted OpenAI credential file was copied into the isolated
  Host. The Host resolved the credential; no plaintext key was entered in the
  browser, launcher, Codex configuration, report or command output.
- Cloud requests used low reasoning effort, a 2,048 output-token ceiling and the
  default service tier. Both hybrid roles used Codex and existing Host tools.
- The initial empty-workspace Git setup could not create an initial commit. A
  disposable README and initial commit prepared rollback coverage before inference.
  An earlier invalid isolated settings draft was rejected before inference and
  corrected to use the existing local default/fallback configuration.

## Results

All four turns reached persisted `completed` states. No Host or Codex process
crash, terminal application error, lost approval or lost execution was observed
during these turns. File contents were checked independently on disk.

| Scenario | Approval | Observed result | UI elapsed time |
| --- | --- | --- | --- |
| Direct Codex + GPT-API creates `teste-cloud.txt` | Ask | File absent while approval was pending; approved through the UI, then created and read successfully | 20 s |
| Follow-up in that conversation appends a second line | Auto | Both lines preserved; completed without an approval prompt | 8.9 s |
| Cloud supervisor + local worker creates `hibrido-local.txt` | Auto | Planning, worker execution and final review completed; 1/1 item | 1 min 31 s |
| Local supervisor + cloud worker creates `hibrido-cloud.txt` | Ask | File absent before approval. Reloaded the browser while approval was pending; the same pending decision reappeared. Approval through the restored UI resumed the run to 1/1 item and final completion | 1 min 41 s |

Completed conversation history also reopened after a browser reload. Continuity
here means the AR conversation and execution remained usable; this report does
not claim that every turn reused a single native Codex thread.

## Provider evidence and limitations

The isolated ledger recorded ten OpenAI inference requests, all HTTP 200:
102,513 input tokens, including 60,416 cached input tokens, and 1,041 output
tokens. These are provider-reported token counts, not an invoice. The isolated
configuration had no pricing snapshot; its zero estimated cost must not be
interpreted as free inference or an exact charge.

Three inference records were marked `cancellation` when the harness ended its
transport, despite the corresponding application turns completing and token
usage being available. The observer currently chooses that ledger status from
the turn cancellation token at disposal. This is a diagnostic classification
limitation; it was not an observed objective cancellation or process crash.

Ollama reported 131,072 loaded context tokens while the isolated AR configuration
requested 32,768, with high VRAM usage on the selected device. Runtime/context
performance was not changed or benchmarked in this test.

This is four short turns using one cloud model, one local model and one installed
Codex version. It does not establish long-running stability, provider outage
recovery, in-flight Host restart recovery or compatibility with other models.
Ask/Auto were exercised as listed; both approval modes were not tested in every
hybrid direction.

## Local evidence

Ignored test artifacts are under `.artifacts/cloud-real-20261112/`:

- `receipt.json`: sanitized terminal states, file hashes, provider counts and checks.
- `workspace/`: independently checked text files.
- `cloud-supervisor-local-worker.png`, `local-supervisor-cloud-worker.png`:
  completed hybrid executions.
- `hybrid-ask-pending.png`, `hybrid-ask-restored.png`: approval before and after reload.
- `host.log`, isolated persisted history and usage ledger: local diagnostic evidence.

The test Host and its Codex child are stopped after acceptance, and the isolated
encrypted credential copy is removed. Normal AR settings and credentials remain
in place. No implementation code changed during this acceptance pass.

Validation for this documentation-only update: `git diff --check` and intended
diff inspection. No build or simulated E2E rerun was needed; the tested binaries
were the previously built Release output for `cb1d4fe`.

## Follow-up: cancellation records and Ollama context corrected

The implementation now gives observed final provider usage precedence over
cancellation caused by disposing a finished harness turn. An actual cancellation
before final usage remains recorded as cancellation. Expected transport disposal
after completion no longer emits an inference-failure warning.

The Host now applies its resolved context on every local harness inference,
including Auto performance settings. The existing native Ollama bridge carries
`options.num_ctx` and keep-alive; cloud Responses requests remain separate.
Native framing also preserves the receive timestamp for a buffered batch and
accepts a complete non-streaming JSON response, so translation does not invent
generation time or reject formatted JSON.

### Repeated validation

- Release solution build, subsequent test/fixture Release builds and final API
  Release build: zero warnings and errors. Outputs use `bin/context-usage-fix/`
  and `bin/context-usage-final/`; the final API SHA-256 is recorded in the receipt.
- `dotnet format whitespace --no-restore --verify-no-changes` for changed C#,
  `git diff --check` and intended-diff review passed.
- **60/60** focused browser/API E2E passed: protected cloud transport and usage,
  completed SSE before HTTP closure, true cancellation, Ask/Auto, hybrid routes,
  checkpoint continuity, output recovery, model profiles and inference metrics.
- **12/12** browser/API E2E using installed Codex, Claude Code, OpenCode and
  Qwen Code against a deterministic local provider passed. Each harness preserves
  the 32,768-token context and tool results without performance overrides, and
  continues to preserve explicit draft and batch settings.
- Intermediate runs exposed obsolete synthetic inference payloads, wrapper paths
  in the test launcher, buffered timing and non-streaming JSON issues. The fixtures
  now send valid messages through the native bridge, the launcher selects real
  executables/entrypoints, and the two framing issues are corrected. Assertions
  and timing limits were not weakened; the complete focused matrix above was rerun.

The explicitly authorized real test used the same protected AR key, installed
Codex, `gpt-5.4-mini` and `qwen3.8:27b-q4_K_M` in a separate disposable Host:

| Scenario | Result |
| --- | --- |
| Direct cloud Ask, then Auto follow-up | Both turns completed; file absent before approval and both text lines preserved afterward |
| Cloud supervisor / local worker Auto | Completed before and after the final framing adjustment |
| Local supervisor / cloud worker Ask | Completed on the final binary, including reload while approval was pending and approval through the restored UI |

All **five real turns** reached persisted `completed` states. All **13 OpenAI
requests** returned HTTP 200 and were recorded as `success`, with **zero
cancellation records** and **zero completed-transport warnings**. On the final
binary, Ollama `/api/ps` reported **32,768 context tokens** for both the local
worker and local supervisor, matching the Host configuration. No crash or lost
execution was observed. The final binary was also started after stopping the
preliminary Host between completed tasks; no in-flight Host restart was tested.

Provider-reported totals: 129,520 input tokens, including 90,496 cached input
tokens, and 1,527 output tokens. Exact cost remains unavailable in the isolated
configuration. This is focused acceptance, not a full-suite or long-running
stability claim. Historical records from the initial run were retained as evidence.

Receipts: `.artifacts/agent-browser/TestResults/context-usage-acceptance-final.trx`,
`context-usage-native-final.trx`, and `.artifacts/context-usage-real-20261112/`.
The latter contains `receipt.json`, context observations, checked files and UI
screenshots. Test processes and the isolated encrypted credential copy are removed
after acceptance; normal AR settings and credentials are preserved.

## Autonomous acceptance

An additional authorized real browser/API run exercised Autonomous with installed
Codex, the protected AR OpenAI credential, `gpt-5.4-mini` and
`qwen3.8:27b-q4_K_M`. It used the same corrected API binary above and a separate
disposable workspace. Natural Portuguese requests asked for a short result file,
deletion of a named disposable draft and verification. Ask was selected before
Autonomous, so this also checked that delegated autonomous authority did not stop
at ordinary mutation approval.

| Supervisor / worker | Continuity result | Exact requested file contents |
| --- | --- | --- |
| Cloud / cloud | Completed in 23.4 s | Passed |
| Cloud / local | Completed in 85.2 s, including page reload during work | Passed |
| Local / cloud | Completed in 85.3 s | Failed: local supervisor removed accents from the quoted literal during decomposition |

All three checkpoints and persisted assistant turns reached `completed`, each
checkpoint had exactly one terminal event, and none entered a waiting state.
All requested drafts were removed and all result files were created. The third
file contains `Autonomo hibrido concluido.` instead of the requested
`Autônomo híbrido concluído.`; the altered literal is already present in the
local supervisor's work-item objective. The Host marked that work completed,
so this is an observed fidelity/verification limitation, not an exact-content
success. This test focused on crashes and continuity; it does not establish
general task quality or long-running autonomous reliability.

All 15 OpenAI requests returned HTTP 200 and were recorded as `success`, with
zero cancellation records. Provider-reported totals were 154,311 input tokens,
including 109,696 cached input tokens, and 2,117 output tokens. Exact cost was
unavailable in the isolated configuration. Ollama `/api/ps` showed 32,768 context
tokens for both the local worker and local supervisor.

The UI correctly identifies the strategy as Autonomous and disables the ordinary
approval selector, but activity and final details still display the underlying
configured `approval ask` label. This presentation inconsistency was recorded;
no approval semantics or product policy were changed in this acceptance pass.

Five existing deterministic browser/API E2E tests also passed: explicit deletion
and autonomous decision correction, trusted-root rejection, rejection of autonomous
authority outside autonomous supervision, explicit cancellation/restart, and the
composer strategy selector. These checks fake only the external provider/harness
boundary. Receipt: `.artifacts/agent-browser/TestResults/autonomous-safety.trx`.

Sanitized real evidence is in `.artifacts/autonomous-real-20261112/receipt.json`,
with context observations and completion screenshots beside it. The disposable
Host/Codex processes were stopped, its port was closed, and its encrypted credential
copy was removed. Original user settings, history and credentials were preserved.
This follow-up changed documentation only; `git diff --check` and intended-diff
inspection were run without rebuilding the unchanged tested binary.
