# Agentic Router v0.20.0 alpha

The Storytelling Editor recovers drafts and review decisions in the same tab
after a reload or Host restart. It can review spelling and contextual repetition
before you decide which changes to apply.

Strata and Seppia can use a managed local profile or an existing HTTP server.
Settings can discover and verify local executables and test a server before
you save its address. Strata supports Chat and Native Execute. Seppia also
supports the external harnesses through the Host inference bridge. The composer
shows the server's context limit and offers a slider for managed Seppia profiles.
[Local runtime configuration](docs/model-gpu-residency.md)

Auto Model × Harness reports whether it used rankings for the selected model,
rankings from other models, or the Native default. Benchmark Lab retains each
repetition and shows structured recommendations. Hybrid supervision can show
separate worker and supervisor harnesses. [Hybrid supervision](docs/cloud-harnesses-and-hybrid-supervision.md)

Usage reports identify requests whose price is unavailable, and show the
subtotal covered by known prices. [Provider and usage configuration](README.md#token-usage-and-equivalent-cost)

See the [release validation record](docs/validation/release-0.20.0-alpha.md)
for test results and portable package checksums.

# Agentic Router v0.19.0 alpha

Agentic Router can search and read sources while the Agent Browser panel is closed. Open the panel to follow the same page, or let the specialist present it with `show`. The Host can independently verify expected page text or a URL when the specialist calls `verify`. The live view supports WebSockets over HTTP/1.1 and HTTP/2.

Up to three compatible Direct requests can share a resident local model across clients. Conflicting model switches wait their turn. Ollama determines how many generations run in parallel. Host web search now supports a managed SearXNG service or an existing loopback instance with a choice of engines.

The conversation list picks up new saved chats from other clients. Turning off history also skips saving the final answer and activity timeline. When Codex steers a local Ollama turn, the native adapter retains interrupted reasoning in its original position and links tool results to their calls. It accepts complete JSON replies during streaming and forwards provider failures to Codex. OpenAI image turns with Host tools handle streamed completion and provider errors.

**API migration from 0.17.** Supply a registered `workspaceId` from `GET /api/workspaces` when starting Chat or Execute, preparing supervision, proposing Storytelling Editor changes or making a Git snapshot decision. This release also includes Codex OpenAI transport, hybrid supervision and a configurable Chat time budget.

Download the Windows x64 ZIP or Linux x64 tar.gz and its matching SHA-256 file. On Windows run `AgenticRouter.exe` from the extracted directory. On Linux run `./run-agentic-router.sh`.

# Agentic Router v0.18.0 alpha

**Breaking API change.** Obtain a registered project ID from `GET /api/workspaces`
and include it as `workspaceId` in the JSON body for:

- `POST /api/chat/stream` (Chat and Execute)
- `POST /api/supervision/runs/prepare`
- `POST /api/story-editor/proposals`
- `POST /api/history-files/git-decision`

Missing or blank IDs return HTTP 400 and unknown IDs return HTTP 404. The Host
binds the run, approvals, validation, history and undo to the requested project.
The browser and bundled benchmark client send the ID explicitly.

Agent Browser adds an interactive browser pane, visible activity and manual
input. This version also includes Codex OpenAI transport, hybrid supervision
routes and a configurable Chat response time budget that pauses for user decisions.

# Agentic Router v0.17.0 alpha

Shared-composer tool tabs, a compact Storytelling Editor and OpenAI Responses.
The auxiliary tool pane starts closed and appears only when a tool is opened.
Chat remains visible alongside the tool on wide layouts; a keyboard-accessible
separator adjusts the split, and narrow layouts switch panes. Jump to latest
belongs to the chat viewport. Editor controls move into a collapsible sidebar.

The same selected specialist receives the active draft and revision preferences.
It can declare the response target to the Host and propose replacements for
explicit review and Apply. Chat records actions and delivery receipts. Native,
external harnesses and supervised workers use the common Host capability;
unsaved drafts and proposed text are excluded from Host conversation history.

The optional OpenAI provider uses Responses with protected credentials, hosted
web search, reasoning controls and observable background-response recovery.
Cloud Execute retains its documented Direct routing. Local-model removal cleans
obsolete settings after authoritative discovery; throughput estimates remain
separate from measured generation. Existing policy and workspace boundaries apply.

Windows x64 and Linux x64 packages share this source. Agent Browser and the new
conversation dropdown are the next increment and are not enabled in this release.
Shared-composer proposal, explicit Apply and Undo passed browser/API acceptance
with the installed local Qwen model. Paid-provider acceptance was not rerun.
All **32/32** installed-harness cases passed with simulated providers, and the
final Windows ZIP passed **22/22** tool-workspace, presentation and registry checks.
Both portable packages passed content/checksum inspection and page/API startup
smokes; Linux startup ran under Ubuntu/WSL. Release builds have zero warnings.
The broad deterministic run passed 928/930. Its two failures exposed an outdated
registry expectation and a mobile sticky-header regression; both were corrected
and passed in the final-package run. All 930 deterministic scenarios therefore
have passing evidence across those runs, with no unresolved failures or skips.
Unsaved editor drafts remain window-local and are not reconstructed on restart.
See the [release validation record](https://github.com/Shakansis/agentic-router/blob/main/docs/validation/release-0.17.0-alpha.md)
for executed checks and limitations.

# Agentic Router v0.16.1 alpha

Fix Codex steering with local Ollama after interrupted reasoning. The Responses
compatibility transport binds pending assistant reasoning before the newer user
instruction, preserving conversation order, tool correlation and trailing
prefill. Host policy and steering receipt semantics remain unchanged.

All **13/13 real-model/history-dependent cases passed** against the executable
extracted from the final Windows ZIP, including all five harnesses, persisted
metrics, steering, 12 Native benchmark samples and Storytelling Apply/Undo/export.
The complete installed-CLI suite also passed **32/32** against isolated simulated
providers. The full deterministic browser/API suite passed **885/885**. All final
gates completed with zero failures or skips; Release builds have zero warnings.

Known issue: Qwen Code 0.25.0 may leave timing/token metrics unavailable when a
native request is cancelled before reporting usage. See
[Known issues](https://github.com/Shakansis/agentic-router-releases#known-issues)
for the observed occurrence and its limits.

Windows x64 and Linux x64 packages are rebuilt from the same frozen source;
previous release assets remain unchanged. See the
[acceptance record](https://github.com/Shakansis/agentic-router/blob/main/docs/validation/release-0.16.1-alpha.md)
for the complete real, deterministic, installed-CLI and package results.

# Agentic Router v0.16.0 alpha

This alpha adds fixed specialists, a Storytelling Editor, project-file references,
model library controls and Native multi-tool execution. Windows x64 and Linux x64
portable packages include the .NET runtime. Ollama, models and optional harness
CLIs remain separate installations. Previous releases remain unchanged.

## Writing and conversation workflows

- Fix a configured specialist for a conversation independently of the model and
  harness, or retain Automatic routing. The Host validates and restores that choice.
- Selecting RPG storytelling explicitly exposes the Storytelling Editor. Review or
  rewrite a selected passage, compare the proposal before Apply, discard it or undo
  an applied change. Drafts remain separate from conversation history.
- Open, compare and explicitly save Markdown inside the trusted workspace, with
  conflict detection and preservation of unsaved drafts. Preview and selection
  tools support longer documents and fullscreen work.
- Type `@` to search project files and insert relative-path badges at the caret.
  Keyboard selection, clipboard text, queued prompts and restored drafts preserve
  those paths. This does not automatically attach file contents.
- Chat Edit immediately rewinds the selected turn and restores its original prompt
  and attachments. Execute Rollback additionally restores captured file effects;
  conflicting external changes remain explicit.

## Native execution and local runtime

- Native accepts every structured tool call emitted in a response and correlates
  individual results in emission order. Malformed siblings receive individual
  failures; duplicate call IDs are rejected before effects.
- Sequential execution remains the default. Optional parallel execution admits
  only eligible independent reads, with bounded concurrency, individual Host
  validation, cancellation, effect evidence and sequential mutation barriers.
- Direct turns coordinate model switching and verify unloads before loading the
  selected model. External models that AR has not selected remain untouched.
- Local context follows the active role or exact-model override and the model's
  declared capacity. Unrelated roles and global fallback settings do not silently
  reduce or enlarge that request. Requested and effective values remain visible.
- The model library adds explicit Ollama install/remove controls, verified removal,
  aliases, notes, favorites and last successful use recorded by AR. Automated
  validation uses fake models and does not install or remove the user's models.

- Correct mobile live status layout: counters retain their own full-width row
  after inference badges are inserted, keeping the model identity readable and
  the running header fixed at the conversation viewport top.
- Fix a Direct Execute replacement waiting on the old session's model lease while
  that session awaited approval. Valid replacements now cancel the prior session
  before model admission; invalid requests preserve the pending approval.

## Validation

- Complete deterministic suite: **884/884 passed**, zero failures/skips.
- Installed Codex, Claude Code, OpenCode and Qwen Code integration: **32/32 passed**
  against isolated simulated providers. No CLI upgrade was performed.
- Extracted Windows ZIP: **8/8 browser/API checks passed**. Both portable packages
  passed content inspection, SHA-256 checks, startup and HTTP page/API smoke;
  Linux startup ran under Ubuntu WSL. All 36 static assets match source.
- Release builds have zero warnings/errors. Formatting, JavaScript/PowerShell
  syntax and intended-diff checks passed. Existing AR/Ollama processes were preserved.
- The 13 real-model/history-dependent opt-in cases were not executed in this
  release run. This does not establish fresh real inference quality, GPU capacity
  or physical Linux desktop/GPU acceptance.

See the [release validation record](https://github.com/Shakansis/agentic-router/blob/main/docs/validation/release-0.16.0-alpha.md)
for commands, package hashes, fixes and validation boundaries.

# Agentic Router v0.15.0 alpha

This alpha improves harness steering, per-model runtime tuning and execution
feedback. Windows x64 and Linux x64 packages include the .NET runtime; Ollama,
models and optional harness CLIs remain separate installations. The previous
`v0.14.0_alpha` release and its assets remain unchanged.

## Harness integration and steering

- Codex opts into instant interruption where supported. Qwen steering tracks
  native delivery and rejects promotion as proof of same-turn consumption.
  Native and Claude Code retain their explicit transport limitations.
- Inactivity steering waits for native turn admission before consuming its
  single recovery attempt, including when harness startup is delayed.
- The upgraded CLI integration was exercised with Codex 0.162.0, Claude Code
  2.1.295, OpenCode 1.18.35 and Qwen Code 0.25.0. These versions are not bundled.
- Codex native freeform patches bridge to Ollama tools while retaining Host
  approvals and validation of source and move destinations. CRLF preservation,
  workspace-escape rejection and Ask mode are covered by real-CLI fixtures.
- Claude isolated settings keep its environment scrub enabled while preserving
  Host MCP authentication. Qwen cross-session messaging is disabled in the
  isolated harness configuration.

## Runtime tuning and performance evidence

- Performance by model saves draft depth, batch size and KV precision for an
  exact model/digest through the existing Settings footer Save and portable YAML.
  Cache precision can inherit the global default or select F16, Q8_0 or Q4_0.
- On AR-managed Windows Ollama runtimes, GPU/cache-compatible requests reuse a
  server. Distinct cache types use separate servers; existing keep-alive rules
  still govern loaded-model memory. External servers keep their own configuration.
  Quantized cache enables Flash Attention in the owned process.
- Context measurements and benchmark fingerprints include the resolved cache
  configuration. Configured server precision is distinguished from independently
  verified runner activation; throughput improvement is workload-dependent.
- Inference progress and completion metrics distinguish model loading, prompt
  processing, generation and missing evidence. TTFT subtracts reported loading
  when available, while preserving its raw interval and source.

## Execution and UI

- Host progress/recovery and completion remain grounded in observed effects,
  with bounded recovery rather than treating intermediate failures as completion.
- The resource popover renders above the live sticky execution header on desktop
  and mobile. Repeated context-usage snapshots no longer inflate tool/activity
  reports or their event counts; context indicators and saved telemetry remain.
- Static assets share the release cache version, and the project sidebar's
  collapse indicator renders correctly.
- Conversation export and the accumulated execution/benchmark continuity work
  since v0.14 are included.

## Validation

- Complete deterministic browser/API E2E suite: **711/711 passed**, with zero
  failed or skipped tests after correcting the first-run failures.
- Installed harness CLI integration: **8/8 passed** with an isolated simulated
  provider, covering all four external harnesses and Codex native patch policy.
- Release build: zero warnings/errors. Formatting, JavaScript/PowerShell syntax
  and intended-diff checks passed.
- Portable Windows x64 and Linux x64 (Ubuntu WSL) smoke checks passed: application
  page and Settings API returned HTTP 200, archive checksums matched, and Linux
  executable/launcher permissions were verified.
- Real GPU inference and throughput matrices were not repeated for this release.
  CLI integration results above do not claim real-model quality or performance.

# Agentic Router v0.14.0 alpha

This alpha adds Host-governed HTTPS downloads for assets in a trusted
workspace, keeps recovery decisions visible, and preserves queued prompts
across silent stream interruptions and admission conflicts. The previously
published `v0.13.0_alpha` remains available unchanged.

Portable Windows x64 and Linux x64 packages include the .NET runtime. Ollama,
local models, and optional harnesses are installed separately. This remains
alpha evaluation software.

## Execute downloads

- The selected model can request one public HTTPS file or a batch of up to 50
  files and 1 GiB total. Each request that transfers bytes requires explicit
  approval, including Auto mode. The approval shows every URL and destination.
- An existing destination offers Keep or Replace for that file. Autonomous
  keeps the local file without a transfer; the final report includes the path
  and replacement URL even if the Supervisor omits them.
- Downloads stay within the trusted workspace. The Host validates redirects
  and public addresses, streams to a temporary file, verifies bytes and hash,
  and moves the result into place only after successful verification. A batch
  keeps completed files and reports individual failures.

## Continuity and recovery

- Pending recovery decisions remain visible when activity arrives after the
  user has scrolled away. Verified effects or new observations reset the
  no-progress allowance, so useful work does not stop at a raw action count.
- A silent Chat stream reconnects after a bounded idle period. When admission
  meets an earlier run during cleanup, queued prompts and editable drafts are
  preserved after HTTP 409 rather than discarded.

## Validation and limits

- The complete Release Playwright/API suite passed 572/572 with zero failures
  and zero skipped tests. The Release solution build passed with zero warnings;
  formatting, PowerShell syntax, JavaScript syntax, and diff checks passed.
- A real HTTPS smoke download of the [Khronos Duck GLB](https://github.com/KhronosGroup/glTF-Sample-Assets/blob/main/Models/Duck/glTF-Binary/Duck.glb)
  verified the saved bytes and replacement of an existing file. Browser/API
  tests cover approval, per-file Keep, Autonomous reporting, and the batch UI.
- The real GPU matrices recorded for `v0.13.0_alpha` below were not repeated
  for this release candidate while an unrelated user execution remained active.

# Agentic Router v0.13.0 alpha

This alpha focuses on continuity and recovery in Chat, Execute, and Benchmark
Lab. The Host keeps ownership of accepted work, trusted-workspace boundaries,
approval decisions, and terminal evidence while local runtimes or the browser
are temporarily unavailable.

Portable Windows x64 and Linux x64 packages include the .NET runtime. Download
the archive and matching `.sha256` file, verify the hash, and extract to a
writable folder. Start `AgenticRouter.exe` on Windows or
`./run-agentic-router.sh` on Linux (apply executable mode if required by the
filesystem). Ollama, local models, and optional harnesses are installed
separately. This remains alpha evaluation software, not an unattended or
production deployment recommendation.

## Conversation continuity

- An accepted Chat turn survives browser refresh or close and can be reattached
  without submitting the prompt again. Stop still cancels the matching Host run.
- Large saved conversations open in bounded pages without replacing the original
  transcript with model-context summaries. Restored messages keep stable edit
  indices and preserve failed-turn evidence.
- Metadata-only conversation searches avoid loading full saved transcripts when
  no content or effect filter is requested.
- Qwen Code recovers an expired native session before prompt admission and
  handles bounded stream reconnection without replaying an accepted prompt.

## Execute and Supervisor recovery

- Supported native context failures may rebuild one affected harness context
  from canonical conversation and Host-observed effects. Pending or ambiguous
  actions prevent replacement; required continuity is never silently dropped.
- A durable Supervisor checkpoint write uses bounded storage-only retries. A
  persistent failure pauses the run and requires explicit reconciliation before
  resume; it does not replay model actions or erase the previous checkpoint.
- Cancellation remains visible until the execution task settles. A delayed
  settlement reports a failure after 30 seconds while keeping the workspace
  occupied until the task actually ends.
- Supervision admission can project oversized history to the configured context
  budget without rewriting the saved transcript or discarding requirements.

## Benchmark and local-runtime resilience

- Adds an exact Custom Prompt benchmark mode with independent manual quality
  review; a technical pass never silently becomes a user quality score.
- Benchmark Lab restores the current matrix from a Host snapshot when the live
  event cursor falls outside its bounded journal. It preserves completed cells
  after infrastructure failure and keeps an unsaved final result available for
  export from the current Host process.
- Normal test failures can continue to later cells; infrastructure failure or
  unconfirmed Execute shutdown stops the matrix. Final harness reports retain
  the specialist's completion rather than an earlier action introduction.
- A rerun of a saved manual Benchmark keeps the original Default GPU selection.
- Managed Ollama startup retries bounded readiness and reports missing backend
  evidence explicitly. Startup warnings do not silently replace a selected GPU,
  model, or harness. The interface opens with actionable warnings when external
  resources are unavailable.
- Explicit per-model GPU affinity overrides legacy role preferences, and managed
  servers remain separate per backend/device selection. Auto affinity uses the
  General default GPU rather than a stale role setting.
- Runtime settings, Benchmark evidence, usage records, and pending user input
  are no longer tracked in the source repository. The developer-specific
  launch profile is local too. Existing local files remain on disk; fresh
  installations create their own data.

## Validation and limits

- Complete deterministic Playwright/API suite: 565 passed, zero failed, zero
  skipped with the `0.13.0_alpha` version stamp. An isolated Release solution
  build had zero warnings and zero errors; scoped formatting,
  JavaScript syntax, and diff checks passed.
- Real local Benchmark matrix: Native, Claude Code, Codex, OpenCode, and Qwen
  Code each completed with `qwen3.8:27b-gpu0`; all five files and final reports
  contained the requested marker.
- Real local Execute Supervisor: all five harnesses completed with
  `qwen3.8:27b-gpu0` as worker, `gpt-oss:20b` as supervisor, durable checkpoints,
  verified file effects, and no active execution at terminal state. Qwen Code
  completed after one visible correction.
- Both portable candidate archives passed package inspection and SHA-256
  verification. The Windows x64 package started in Production and returned
  HTTP 200 from the page and settings API with file version `0.13.0.0`.
  The Linux x64 package returned HTTP 200 from both endpoints in WSL Ubuntu;
  its executable and launcher retained mode 755.
- Fault injection for checkpoint, cancellation, replay gap, infrastructure
  failure, and result storage used deterministic browser/API tests. These
  failures were not induced against the real GPU providers. WSL smoke does not
  establish physical-Linux compatibility; cloud-provider acceptance was not
  tested for this candidate.

# Agentic Router v0.12.0 alpha

This alpha turns the latest execution and benchmark work into one coherent
release: explicit local GPU choices now have Host-owned Ollama runtime
enforcement, Benchmark Lab exercises production Execute behavior, and shared
conversation/supervision paths retain stronger bounded evidence across every
supported harness.

## Managed Ollama and mixed-vendor GPU evidence

- Adds isolated Agentic Router-owned Ollama servers for explicit CUDA, ROCm,
  combined Vulkan, and Vulkan-with-preferred-device selections on the standard
  local Windows endpoint. Auto and custom or remote endpoints remain
  user-managed.
- Verifies the requested backend before routing and fails explicitly instead of
  silently moving an exact selection to another GPU or CPU.
- Correlates NVIDIA SMI, DXGI, and Windows GPU performance-counter evidence so
  NVIDIA, AMD, and other adapters can appear together without treating a saved
  affinity as proof of observed placement.
- Keeps managed servers isolated by endpoint, records exact leases, and cleans
  up only processes whose PID, start time, executable, and port ownership still
  match. External Ollama tray and service processes are not stopped.

## Benchmark Lab through production Execute

- Adds the independently selectable Real Life Problem v1 suite. Its missing-game
  scenario enters through production Auto/Execute and independently verifies
  preserved files, requested assets, browser startup, console errors, missing
  resources, and the authoritative Host terminal result.
- Replaces the benchmark-only native executor with a production Execute runner,
  keeping routing, tools, approvals, recovery, workspace boundaries, and effect
  proof on the same path used by normal work.
- Adds 1–20 sequential repetitions without collapsing evidence: every run waits
  for the previous terminal state and keeps its own run ID and immutable history
  record.
- Expands recommendations and result visualization with sanitized structural
  Markdown while preserving canonical prompts and technical evidence as literal
  text.

## Conversation, supervision, and harness reliability

- Adds a Host-mediated user-input protocol so an active Execute turn can ask a
  bounded question, survive browser reattachment, and resume with the answer
  without granting the browser execution authority.
- Adds bounded persistent-session compaction tied to the effective context
  limit, retaining visible continuity while keeping diagnostic payloads small.
- Shares ordered SSE presentation across Chat and supervision, strengthens
  cross-harness activity projection, exact invocation identity, approval
  recovery, workspace observation, and terminal evidence.
- Improves Ollama tool-call parsing and diagnostics while keeping malformed or
  ambiguous calls typed and recoverable instead of weakening Host validation.

## Validation

- Passes an isolated Release solution build with zero warnings and zero errors,
  `dotnet format`, JavaScript and PowerShell syntax checks, Markdown asset checks,
  and intended-diff whitespace validation.
- Passes the complete deterministic Playwright/API suite on its second full run:
  461 passed, zero failed, and zero skipped. The first run was 460/461 because one
  context-meter timing assertion expired under suite load; that test then passed
  twice independently before the clean full rerun.
- Both portable artifacts pass the package allowlist and structure validation.
  The Windows x64 package starts in Production and returns HTTP 200 with file
  version 0.12.0.0.
- The Linux x64 archive was inspected, including executable modes and required
  setup scripts. Its WSL runtime smoke was unavailable because the local WSL
  service stopped responding even to `wsl.exe --status`; physical Linux was not
  tested.
- Deterministic fake-provider evidence does not prove real Ollama inference,
  cloud-provider acceptance, managed-GPU inference, or physical-Linux hardware.

# Agentic Router v0.11.0 alpha

This alpha makes the Execute path explicit at send time and completes the
durable local supervision workflow. A request can stay in one direct context,
use a supervisor-managed serial queue, let Auto choose between those paths, or
explicitly delegate user-approvable decisions to Autonomous while the Host
continues to enforce every hard boundary.

## Execute strategy and Autonomous mode

- Adds a compact split Send button in Execute with Auto (`A`), Direct (`D`),
  Supervisor (`S`), and Autonomous (`∞`) strategies selected per request.
- Keeps Auto as the default. An accepted structured plan stays Direct at or
  below the configured limit and moves to durable supervision above it.
- Keeps explicit Direct available for one focused model + harness context and
  retains `/direct` and `/supervisor` as input aliases.
- Makes Autonomous an explicit supervised-run authority instead of a global
  approval policy. It can approve every action the user could approve for that
  run, but it cannot bypass trusted-workspace, process, Git, provider,
  capability, validation, or recovery constraints.
- Adds bounded Autonomous inactivity recovery: the Host interrupts only the
  inactive model turn and retries once with a materially different supervisor
  continuation when no governed action is unresolved.

## Durable supervision and recovery

- Runs supervisor and worker contexts serially on one fixed local model,
  digest, Ollama endpoint, harness/version, workspace, and approval contract;
  cloud fallback, concurrent workers, and recursive delegation remain absent.
- Persists integrity-checked checkpoints, current queue state, logical context
  summaries, recovery budgets, and a sanitized write-ahead action ledger when
  local history is enabled.
- Reattaches a resumed browser session to the same Host-owned run and applies
  `manual` or proven-boundary `auto-safe` restart reconciliation without
  blindly replaying ambiguous actions.
- Requires supervisor acceptance to cite current Host-observed evidence and
  sends a focused correction when an artifact or validation criterion does not
  match the worker claim.
- Recovers eligible direct failures through Supervisor only after preserving
  already verified effects and records the strategy change visibly.

## Host-owned effort by phase

- Adds validated `low`, `medium`, or `high` settings for Plan, Work, Verify,
  Complete, and Recovery under Settings > General and portable YAML.
- Defaults to high/medium/medium/low/high respectively: invest most in initial
  decomposition and failure diagnosis, balance repeated work and evidence-based
  review, and keep final synthesis concise after Host acceptance.
- Maps the Host target to reviewed native controls for Ollama, Codex, OpenCode,
  and Qwen Code. Claude Code through Ollama uses visible prompt guidance because
  that compatibility path exposes no reviewed effort field.
- Keeps effort separate from Benchmark scoring weights and from every security,
  approval, tool, route, validation, and recovery decision.

## Execution evidence and diagnostics

- Uses compact typed Host result envelopes and exact canonical tool identities
  while retaining only closed, unambiguous aliases.
- Separates approval-wait time from active harness time, persists the original
  pending action, and revalidates current workspace state before execution.
- Preserves verified partial effects across materially different recovery
  attempts and suppresses unchanged deterministic retries.
- Adds bounded trace indexing/reconstruction that preserves completed, failed,
  timeout, approval, and recovery terminal truth across restart.

## Validation

- Passes the complete deterministic Playwright/API suite: 409 passed, zero
  failed, and zero skipped.
- Passes an isolated Release solution build with zero warnings and zero errors,
  `dotnet format`, JavaScript and PowerShell parsing, Markdown asset checks,
  browser console review, and intended-diff whitespace validation.
- Keeps deterministic fake-provider evidence separate from real Ollama, GPU,
  cloud-provider, and physical-Linux acceptance; this release gate did not start
  any of those workloads.

# Agentic Router v0.10.0 alpha

This alpha adds optional project-scoped knowledge retrieval through AnythingLLM
and completes the focused project-management experience. AnythingLLM remains a
retrieval-only provider: Agentic Router still owns routing, model and harness
selection, context construction, generation, execution, security, and
persistence.

## Knowledge / RAG

- Adds a generic knowledge-provider boundary and one implementation for
  AnythingLLM without coupling Chat or Projects to provider DTOs.
- Detects AnythingLLM availability, protects the developer API key, lists
  available workspaces, and retrieves bounded relevant chunks through vector
  search before inference.
- Lets each project select libraries and explicitly enable or disable retrieval.
  Disabling RAG preserves its provider and library selection; configuration by
  itself never activates retrieval.
- Injects retrieved context into both Native Chat and external-harness Execute
  turns while preventing AnythingLLM from owning generation or routing.
- Emits typed retrieval activity and fails open when the optional knowledge
  service is unavailable, so an AnythingLLM failure does not terminate an
  otherwise valid turn.
- Exposes Execute-compatible installation guidance and recommends a small CPU
  embedder without silently installing a model or creating a privileged
  installer path.

## Projects and diagnostics

- Opens one selected project in a focused 720-pixel editor instead of mixing all
  projects with truncated settings.
- Reworks profile, Knowledge/RAG, local-history, and validation sections into
  structured cards with the same accessible switch treatment used by Benchmark.
- Adds a new-conversation action directly to every available project while
  keeping the active-project indicator visually separate.
- Makes successful trace IDs directly copyable and retains error investigation
  as an error-only action.

## Validation

- Passes the complete deterministic Playwright/API gate: 371 passed, zero
  failed, and zero skipped.
- Verifies both portable artifacts contain no diagnostics, tests, fake-provider
  assets, secrets, or local application data. Windows Production HTTP and Linux
  WSL package/runtime/setup/port-fallback smokes pass separately.
- Adds deterministic browser/API coverage for AnythingLLM health,
  authentication, library selection, retrieval-only behavior, Native and Codex
  context injection, explicit disablement, preserved selection, and fail-open
  recovery.
- Adds focused UI regression coverage for project targeting, card sizing and
  order, switches, history metrics, validation empty state, and direct project
  conversation creation.
- Records user-reported real AnythingLLM acceptance across three knowledge
  questions and an overnight integrated 15-step project run. Manual Benchmark
  Lab acceptance remains separate from that evidence.

# Agentic Router v0.9.19 alpha

This alpha removes the obsolete resident-model execution path and makes the
selected model + harness the direct owner of Chat and Execute reasoning. It also
stabilizes mixed-content Chat tool calls and refreshes the project/session UI for
the next large implementation cycle.

## Direct routing and simpler runtime

- Replaces router-model inference with deterministic Portuguese/English keyword
  classification while preserving the configured intent model and session route.
- Selects the harness from exact-model benchmark evidence, aggregate evidence,
  or the deterministic Native fallback; an Auto model selection therefore does
  not erase useful harness rankings.
- Removes FunctionGemma resident loading, coordination, takeover, and recovery
  from active paths. Compatibility settings remain readable, but the selected
  model + harness now owns the turn without a hidden second model.
- Removes generated Claude runtime state and obsolete prototypes/scripts while
  retaining historical validation evidence and versioned compatibility fields.

## Reliable Chat tool rounds

- Accepts valid structured tool calls even when a provider emits incidental
  assistant preamble in the same generation round.
- Withholds that ungrounded preamble, executes the canonical Host-validated tool,
  and publishes only the final grounded answer once tool use is complete.
- Preserves typed protocol failures for genuinely malformed or ambiguous calls
  instead of weakening Host validation.

## Projects, sessions, and Execute presentation

- Improves project/session persistence, navigation, search, rename/archive flows,
  and compact Git actions while keeping the active workspace explicit.
- Refines the docked composer, optional execution plan, context accounting, and
  approval presentation without making a plan mandatory for ordinary actions.
- Expands deterministic browser/API coverage for routing, session lifecycle,
  navigation, Execute review, and the corrected Chat tool protocol.

## Trace self-investigation

- Keeps the canonical sanitized Host trace ID visible in the terminal activity
  summary for successful and failed turns.
- Shows **Investigate error** only for a failed turn whose trace was persisted.
  The action submits one hidden Chat request for that exact trace and returns the
  analysis without filling the composer or retrying the failed objective.
- Successful turns expose no investigation shortcut; the user can copy the trace
  ID and request a later analysis explicitly.
- Serializes journal reads with append/rotation work so an immediate investigation
  cannot collide with the active JSONL writer on Windows.
- Removes the final unreachable resident-recovery branch from direct Execute.
  Recovery stays on the selected model + harness unless the user makes a new
  routing decision; Host-owned recovery checkpoints and bounded retries remain.

# Agentic Router v0.9.18 alpha

This alpha closes the automatic Web Search, persistent exact-command permission,
and Linux x64 release package. Web availability now follows the effective route
without a manual toggle, useful native harness capabilities remain available,
and an explicitly approved process command can be remembered for one workspace.

## Automatic Web Search

- Makes the composer Web indicator automatic: it is enabled or disabled from the
  effective model, provider, harness, and configured integration rather than a
  user-managed search toggle. Availability alone never starts a search.
- Adds the bounded Host `web_search` capability for eligible routes. Queries are
  validated, returned content is untrusted, and only absolute HTTPS citations are
  exposed to the visible answer.
- Exposes the shared Host bridge to every external harness while preserving useful
  native web paths: Codex receives live web-search configuration, Qwen Code keeps
  its native search/fetch tools, Claude Code keeps WebSearch/WebFetch, and OpenCode
  retains its native web tools.
- Avoids the Codex native-name collision by advertising the Host bridge under the
  exact `agentic_router_web_search` alias when both paths exist.
- Reports whether Web comes from the provider, harness, Host, or a combination in
  the route capability evidence. A harness-native path can therefore enable Web in
  Execute even when the optional Ollama Web Search key is not configured.

## Persistent exact process permissions

- Adds **Always allow exact command** to eligible process approvals. The saved
  identity contains the resolved executable, exact argument digest and count, and
  workspace-relative working directory; it is scoped to the active workspace.
- Resolves shell interpreters before matching and continues to validate the command
  and working directory on every use. Remembering one command does not grant a
  wildcard shell or executable permission.
- Shows the Host-authority warning before approval and lists saved permissions under
  **Settings > Execution and approvals**, where each permission can be revoked.
- Caps saved permissions per workspace and preserves the existing hard process,
  filesystem, Git, and trusted-workspace boundaries.

## Windows and Linux x64 packages

This release also integrates the Linux x64 portable build alongside Windows x64
from the same core codebase, with explicit, observable Linux Ollama acceleration
profiles and automatic loopback-port fallback.

- Preserves explicit URL configuration, uses loopback port 5000 when available,
  and automatically selects another loopback port when 5000 is occupied.

## Linux x64 support

- Adds a self-contained Linux x64 release from the same core codebase; Linux
  ARM64 and macOS remain out of scope.
- Routes GPU discovery, memory telemetry, folder integration, installer launch,
  path comparison, and protected-secret storage through OS-specific services
  while preserving the existing Windows implementations.
- Adds explicit Linux Ollama setup profiles: Standard/CUDA, Vulkan using
  `OLLAMA_VULKAN=1`, and ROCm using the official supplemental package. Hardware
  detection controls which choices are offered; GPU drivers and models are not
  installed automatically.
- Reports requested profile, managed package manifest, observed backend library,
  and CPU fallback separately instead of claiming acceleration from configuration.
- Adds an approval-gated profile-change workflow that revalidates expiring plans,
  reinstalls the official base package, removes only manifest-proven ROCm-only
  files, preserves model/data directories, and restarts Ollama only after visible
  confirmation.
- Adds reproducible Linux publish/runtime smoke validation under WSL while leaving
  final physical-Linux acceptance open for the packaged tar.gz.

## Durable supervised Execute

- Adds opt-in `/supervisor` execution with one serial focused supervisor context and
  recoverable worker contexts on one fixed local `model × harness` route.
- Persists bounded integrity-checked checkpoints, logical contexts, work queue,
  evidence revisions, recovery budgets, and a sanitized write-ahead Host action
  ledger when local history is enabled.
- Verifies worker claims against current artifacts, rejects stale evidence if a file
  changes during supervisor evaluation, and retries with a focused correction.
- Adds explicit `manual` and `auto-safe` restart policies. Auto-resume is denied for
  route or workspace drift, pending approval, unproven turns, and ambiguous actions.
- Keeps Host execution alive when SSE/browser disconnects and reattaches a resumed
  conversation to retained events and the accepted final answer.
- Keeps every supervised role local-only with no cloud route, fallback, concurrent
  context execution, recursive delegation, or hidden background inference.

## Execute and UI corrections

- Adds a browser-only message buffer for every Chat/Execute route. During a
  response, the ordinary Send button queues the draft while a detached circular
  control cancels the active response. Queued prompts expose rounded Edit,
  Delete, and supported Steer icon actions; an active edit blocks automatic
  dispatch, cancellation pauses the remaining queue, and no queue state is
  persisted.
- Adds explicit same-turn steering for Codex `turn/steer` and Qwen Code
  `mid-turn-message`, bound to the exact active Agentic Router conversation and
  native turn/prompt identity. Steer is offered only on queued items. Codex now
  consumes the App Server's direct `turnId` response field. Claude Code,
  OpenCode, and Native do not receive
  fabricated steering semantics; the disabled button explains the limitation.
- Moves context accounting out of the prompt panel into a backgroundless,
  right-aligned line immediately above it. Unsupported Steer actions now expose
  a reliable wrapper-owned tooltip naming the current harness and directing the
  user to Codex or Qwen Code, including keyboard focus support.
- Converts the bounded Chat workspace-read limit into a visible finalization
  boundary: an over-budget read is rejected as a tool result, read tools close,
  and the model receives one final bounded turn to answer from collected
  evidence instead of failing the entire request.
- Makes the Host-resolved effective context window the single Codex authority:
  model-catalog metadata, thread `model_context_window`, and the 98-percent
  `model_auto_compact_token_limit` now derive from the same configuration, with
  `total` active-context scope.
- Adds exactly one visible Codex continuation attempt for
  `codex-event-idle-timeout`, `codex-provider-stream-idle-timeout`,
  `codex-provider-stream-disconnected`, and `codex-app-server-exited`.
- Continues on the same selected model/provider/harness/workspace/approval
  contract and includes the actual failure cause plus Host-confirmed objective,
  changed paths, completed actions, and completed/pending plan steps.
- Avoids duplicating canonical conversation hydration in the continuation turn;
  repeated transient failure remains terminal after the single bounded attempt.
- Retries post-turn workspace observation exactly once after a transient local
  I/O/access race. Persistent observation failures now return the typed
  `<harness>-workspace-observation-failed` cause instead of a generic
  application error, without weakening Host effect verification.

# Agentic Router v0.9.14

This version combines the Execute effect-authority correction with a focused UI
reliability pass for conversation navigation, execution review, and the
resizable sidebar.

## Highlights

- Preserves the closed deterministic alias registry and adds a post-resolution
  effect contract: canonical tools can advance only semantically compatible
  Host-typed plan steps after the expected effect is independently observed.
- Blocks mutation objectives when no verified file, directory, or Git mutation
  occurred, even if a model or tool result claims success.
- Generates the terminal Execute response from authoritative Host review facts
  and rejects model output that begins with reserved internal protocol markers.
- Adds `delete_files` for explicit Host-validated paths, with mandatory approval,
  inline path-list editing, stale-hash checks, per-file deletion evidence,
  bounded text or binary rollback capture, partial-failure recovery, and undo.
- Makes pending process and structured file arguments editable in place. Clicking
  Approve atomically revalidates and executes the current text; no separate Save
  or Update action is required, and invalid edits remain pending and unexecuted.
- Adds `actionModel`, defaulting to `functiongemma:270m`, as the lightweight
  resident tool-action role. `coordinatorModel` remains an on-demand fallback;
  portable YAML exposes both as `models.action.primary` and `.fallback`.
- Adds deterministic effect-gate tests plus browser E2E proof that deletion does
  not occur before approval, affects only the explicit files, and restores both
  files through undo.
- Makes the recent-conversations sidebar keyboard- and pointer-resizable, stores
  the chosen width locally, aligns persistence content, and hides empty pinned
  and archived sections without allowing their grid styles to override `hidden`.
- Keeps saved-conversation details content-sized instead of stretching action
  controls to the modal height, while retaining the 95% viewport cap and
  internal scrolling for genuinely long content.
- Prevents New conversation from redundantly saving a conversation already
  marked `Saved locally`, and isolates new-session creation failures from
  non-blocking follow-up refresh failures.
- Resolves Undo against the active workspace profile rather than the deprecated
  `trustedWorkspacePath` compatibility field.

## Manual acceptance status

- File creation: acceptable in current real-use evaluation.
- File editing: poor and not accepted as reliable.
- File deletion: unacceptable in current real-use evaluation; reported as not
  working despite deterministic Host-side coverage.
- Automated fake-provider and filesystem tests do not override these manual
  findings. A real-model benchmark remains required and must only run after the
  user explicitly confirms GPU availability.

# Agentic Router v0.9.13

This version makes Execute failures traceable across the browser, Host,
provider usage ledger, and a bounded local incident journal, while preventing
coordinator action history from growing past the configured context budget.

## Highlights

- Uses the HTTP trace identifier as the canonical exact lookup key and keeps
  request, conversation, turn, execution-session, provider-attempt, and action
  identities as linked but independent authorities.
- Adds a versioned, ignored, publish-excluded JSONL incident journal with
  asynchronous writes, per-trace limits, UTC date/size rotation, retention,
  total-size limits, and tolerant malformed-record reads.
- Persists only typed operational milestones and Host-authored summaries; raw
  prompts, responses, file content, tool arguments/results, provider payloads,
  secrets, stack traces, and unrestricted paths are structurally absent.
- Links usage schema v2 events to the canonical trace and records typed runtime
  context failures with input, reserved output, required, maximum, and
  effective-context arithmetic while retaining schema v1 compatibility.
- Adds exact trace copy/details actions and a bounded, sanitized browser
  timeline, plus a read-only PowerShell maintainer lookup with Console, JSON,
  and Markdown output.
- Budgets coordinator requests with the provider's conservative estimator,
  including planner instructions and tool definitions, before every native
  planning call.
- Replaces older action history with a deterministic Host state summary while
  preserving the objective, project context, latest guidance, plan state,
  correction state, and latest assistant/tool pair.
- Allows exactly one materially smaller compaction retry for a context-fit
  rejection, then changes coordination path or returns a typed, reviewable
  partial terminal result without increasing resident context or memory.

# Agentic Router v0.9.12

This version restores target-first adaptive Execute coordination while keeping
all action authority, validation, and lifecycle transitions in the Host.

## Highlights

- Evaluates an approved target-native or target-structured path before resident
  eligibility, so a failed resident cannot block an independently conformant
  specialist.
- Stores independent `native-strict`, `native-adaptive`, `structured-action`,
  and `guidance-only` evidence keyed by exact provider/model revision, adapter,
  runtime, and benchmark contract identity.
- Lets a resident that fails strict semantic conformance qualify through an
  independent adaptive correction probe before the Host blocks all coordination
  paths; empty required arguments remain invalid and unexecuted.
- Adds a supervised structured coordinator that proposes exactly one action,
  receives the authoritative Host result, and only then proposes the next
  action; plan and step IDs remain Host-generated.
- Allows one precise Host-authored semantic repair, fingerprints repetition,
  and changes coordination path instead of issuing a third identical attempt.
- Keeps deterministic native parser failures turn-scoped and non-retriable on
  the same protocol.
- Combines conformance with observed runtime context, memory headroom, and
  metadata-derived coexistence evidence before resident use or bounded
  eviction/restoration.
- Shows target, effective coordinator, configured resident, execution path,
  conformance identity, and handoff reason separately in activity and review.
- Adds deterministic fake-provider E2E coverage for target-first Groq
  coordination, structured actions, semantic repair, repeated failure,
  exhausted paths, and exact-identity invalidation.
- Adds one closed deterministic tool-alias registry shared by native and
  structured proposals, using ordinal case-insensitive lookup, phase checks,
  preserved audit evidence, and no fuzzy or argument normalization.
- Lets the user edit a pending structured process command or Git stage/unstage
  path list before approval; the Host preserves the tool and action identity,
  reparses structured arguments, and reruns the existing policy validation.
- Keeps the terminal-styled command and a collapsed execution response in one
  approval card, then removes decision controls after approval or rejection.
- Adds browser coverage for valid revision, policy-rejected revision,
  cross-session rejection, terminal state, and collapsed execution output.

# Agentic Router v0.9.11

This corrective version consolidates application dialogs and improves Git,
provider, composer, and validation ergonomics without adding a frontend build
toolchain.

## Highlights

- Replaces the composer Web and Image text controls with accessible inline
  Microsoft Fluent/Windows-style SVG icons.
- Removes browser-native alert, confirmation, and input prompts in favor of one
  application-styled modal with a persistent footer and bounded scrolling.
- Adds dismissible top-center error toasts with a 30-second timeout and visible
  field/card error borders for settings validation.
- Makes Git Overview collapsible and initially open, Repository configuration
  collapsible and initially closed, and identity/origin fields read-only until
  Edit is selected.
- Adds an immutable, Execute-only Host flow for changing only the exact `origin`
  address through validated HTTPS or SSH values without embedded credentials.
- Guides repository initialization from Chat to Execute by closing the Git modal
  first, then requires a separate initialization review and confirmation.
- Increases the bounded Changes viewport and color-codes file status markers.
- Consolidates provider configuration and observed health/statistics into one
  accordion per provider, normalizes compatible field styling and sizing, and
  preserves the open provider after Save, Test, or Refresh.
- Adds deterministic E2E coverage for the new modal, toasts, icon-only controls,
  protected Git configuration, origin mutation, collapsible sections, provider
  consolidation, and accordion persistence.

# Agentic Router v0.9.10

This development version adds Host-owned Ollama runtime context and memory
profiles without guessing hardware-sensitive runner settings.

## Highlights

- Adds typed context profiles for router, resident coordinator, specialist,
  primary, fallback, benchmark, model test, web-search synthesis, and vision
  requests. The resident coordinator defaults to 8,192 context tokens.
- Resolves every local request from role defaults plus an optional exact
  provider/model/digest override, caps it by provider and model limits, and
  sends the selected context as native Ollama `num_ctx`.
- Calculates request fit from bounded input, tool schema/results, image
  overhead, and reserved output. Context grows only through a configured
  discrete ladder and fails with a typed error when the request cannot fit.
- Verifies resident preload and context through `/api/ps`, unloads and reloads
  mismatched runners only while idle, and surfaces requested versus actual
  context, digest, VRAM, estimated RAM, offload, and shared-model warnings.
- Adds metadata-only analysis that must not load a model plus explicit,
  permission-gated real measurement with bounded context, prior-state
  restoration, and atomic measured records under
  `data/runtime-profiles/ollama-model-memory.json`.
- Invalidates measured evidence when exact model digest, Ollama version,
  hardware signature, or relevant runtime signature changes. Parallelism,
  flash attention, and KV-cache type remain visibly unknown instead of being
  guessed or changed.
- Adds Runtime settings for per-role profiles, exact overrides, memory
  headroom, metadata analysis, and confirmed measurement. Portable YAML
  includes policy and overrides but excludes measured hardware evidence.
- Compacts resident coordination to the current objective, project context,
  specialist guidance, and bounded current tool state instead of unrelated
  conversation history.
- Adds deterministic fake-Ollama E2E coverage for defaults, native payloads,
  `/api/ps` verification, shared warnings, analysis without load, explicit
  permission, measurement persistence/restoration, exact overrides, and YAML
  exclusion.

# Agentic Router v0.9.9

This development version adds pre-1.0 recovery, safe backup and restore,
schema-migration hardening, safe mode, and maintainer-only diagnostics.

## Highlights

- Adds a tracked read-only maintainer diagnostics tool with sanitized JSON and
  Markdown reports, optional deterministic build/test/publish checks, and a
  minimal support package outside the published product.
- Adds an explicit publish verifier and project exclusions for diagnostics,
  PowerShell scripts, tests, fake providers, secrets, local settings, sessions,
  usage ledgers, and other local data.
- Adds full local ZIP backup with a versioned manifest, application version,
  creation time, per-entry SHA-256 hashes, and optional conversations,
  summaries, usage history, and bounded review data.
- Always excludes API keys, encrypted secret blobs, approvals, processes,
  pending tools, rollbacks, temporary permissions, handles, and workspace file
  contents from backup.
- Adds inspect-before-apply, hash validation, conflict reporting, selective
  category restore, current-data backup, atomic replacement, and rollback.
- Adds small sequential schema migration with backup, staged validation,
  atomic replacement, persistent result/failure state, and no automatic retry
  loop after failure.
- Adds explicit and failure-triggered safe mode with a visible banner,
  read-only settings, disabled Execute/cloud/provider activity, no automatic
  history loading, no resident-model startup, and backup/export availability.
- Adds deterministic coverage for optional backup categories, secret
  exclusion, manifest hashes, corruption rejection, selective restore,
  current-data backup, migration backup, original preservation, safe mode, and
  publish exclusion.

# Agentic Router v0.9.8

This development version adds local conversation productivity tools and a
transparent context-usage indicator without introducing background inference.

## Highlights

- Adds literal, bounded, cancellable local search over conversation titles,
  visible persisted messages, workspace, exact provider/model, changed files,
  validation, dates, archive state, and pin state.
- Adds pin/unpin with a stable pinned section and protects pinned conversations
  from automatic retention cleanup while preserving explicit deletion.
- Adds explicit structured session summaries with a pre-generation token
  estimate and per-request provider/GPU permission. Summary facts exclude
  hidden prompts, raw process output, incomplete responses, credentials, and
  approval state.
- Stores summaries separately so they can be regenerated, edited, or deleted
  without rewriting visible conversation history.
- Adds safe conversation duplication with new Host identity and reset runtime,
  execution, model-lock, approval, rollback, archive, and pin state.
- Adds readable bounded Markdown export with optional summary and model
  metadata, secret and absolute-path redaction, and no internal runtime
  authority.
- Adds compact estimated/exact context usage with visible, included, omitted,
  system, current-request, provider, configured, application, and reserved
  response details plus 70%, 85%, 95%, and trimming warnings.
- Adds deterministic browser/API coverage for search, highlights, pin-aware
  retention, summary consent and persistence, safe duplication, sanitized
  Markdown, context trimming, and exact provider usage.

# Agentic Router v0.9.7

This development version adds local model organization, authoritative
capability filters, execution-chain previews, and reusable model configuration
profiles.

## Highlights

- Adds provider-qualified aliases, favorites, hidden state, and optional notes
  while preserving the exact provider/model identity used by every request.
- Keeps hidden and unavailable saved references repairable, groups models by
  provider, orders favorites deterministically, and exposes hidden models only
  through an explicit toggle.
- Adds Local, Cloud, Tools, Web, Vision, Structured output, exact conformance,
  context, availability, favorites, and alias/exact-ID search filters using
  provider metadata rather than model-name heuristics.
- Shows the effective primary, fallback, router, and coordinator chain with
  provider, exact ID, alias, availability, conformance, tool path, Web, Vision,
  affected workspaces, and mandatory local-fallback validation.
- Adds bounded global profiles for model roles, Web preference, cost
  comparison, and usage window. Save and preview never infer; applying requires
  confirmation and atomically updates settings without changing the active
  browser lock.
- Stores only a preferred global profile reference per workspace and reports
  affected workspaces before applying profile changes.
- Persists organization metadata atomically in a schema-versioned local store
  while keeping aliases, notes, hidden state, profiles, secrets, workspace
  paths, and conversation state outside portable YAML.
- Adds deterministic fake-provider E2E coverage for identities, ordering,
  hidden repair, authoritative filters, exact conformance, profile validation
  and application, workspace references, secret exclusion, and unchanged
  routing.

# Agentic Router v0.9.6

This development version adds application-owned provider health, bounded
provider-aware retries, strict usage validation, and immutable-ledger
reconciliation.

## Highlights

- Adds compact health views for Ollama Local, Groq, Google AI Studio, and
  Cerebras based on observed calls and explicit tests rather than key presence.
- Adds sanitized latency, freshness, rate-limit, quota, usage-accuracy,
  adapter, model, status, and retry diagnostics without request content or
  credentials.
- Adds three-attempt/eight-second retry limits with jitter, `Retry-After`,
  cancellation, and no retry for authentication, invalid requests, unsupported
  capability, security, parser, or tool-protocol failures.
- Records every real provider attempt separately and preserves the existing
  mandatory local-fallback rules.
- Validates usage records and excludes rejected or duplicate events from
  derived totals without altering exact provider counts.
- Adds explicit and schema-triggered reconciliation that streams immutable
  JSONL events, reports validation counts, and atomically rebuilds only derived
  aggregate files.
- Adds deterministic E2E coverage for health transitions, staleness,
  authentication, bounded timeout and rate-limit retry, cancellation, request
  accounting, corruption rejection, duplicate detection, immutable source
  preservation, sanitized diagnostics, and browser presentation.

# Agentic Router v0.9.5

This development version adds capability-aware chat with explicitly enabled
web search, safe citations, and bounded image understanding across verified
provider paths.

## Highlights

- Adds one unified capability contract for chat, streaming, advertised tools,
  structured output, reasoning, vision, provider-native and
  application-mediated search, citations, image count/byte limits, and MIME
  types while keeping behavioral tool conformance separate.
- Shows compact Local, Cloud, Tools, Web, Vision, Structured, Primary, and
  Fallback tags beside the active provider/model and keeps the composer
  responsive on narrow viewports.
- Adds explicit Off, Available, Enabled, and Unavailable Web states. Supported
  Gemini requests use Google Search grounding, supported Groq Compound systems
  use provider citations, and Cerebras never receives invented search support.
- Adds a separate DPAPI-protected Ollama Web Search integration for local
  models. Results are bounded, treated as untrusted data, limited to HTTPS
  citations, and cannot trigger local tools or restore Ollama Cloud models.
- Adds file-picker, drag/drop, clipboard paste, preview, and removal for
  verified JPEG, PNG, WebP, and GIF attachments with signature, count, decoded
  byte, MIME, and practical dimension checks. SVG is rejected.
- Requires a non-persisted, browser-session/provider-specific confirmation
  before cloud image upload. Local vision needs no confirmation; text-only
  primaries and fallbacks never receive silently stripped images.
- Maps multimodal messages to Ollama, compatible Groq models, and Gemini.
  Cerebras image input remains disabled unless authoritative model metadata
  confirms it.
- Extends metadata-only usage events with media tokens when reported, image
  count/bytes, search queries, grounded requests, citation count, provider
  search cost when available, and exactness without storing image or search
  content.
- Adds deterministic E2E coverage for capability accuracy, search/citations,
  unsafe URLs, cancellation, image validation and persistence, privacy
  approval, multimodal mapping, vision-aware fallback, and responsive composer
  behavior.

# Agentic Router v0.9.4

This development version adds a Host-owned cloud usage dashboard and requires a
verified Ollama Local fallback whenever an intent primary resolves to cloud.

## Highlights

- Rejects missing, cloud, unavailable, or ambiguous fallback identities for a
  cloud primary and verifies the exact local model through Ollama discovery
  before settings are saved.
- Performs at most one explicit cloud-to-local fallback for eligible provider
  unavailability, timeout, rate-limit, quota, or transient request failures.
  Cancellation, malformed requests, policy failures, and non-retryable errors
  do not trigger fallback.
- Records the local attempt with the `fallback` model role and exposes the
  strategy change in activity instead of retrying the cloud request
  indefinitely.
- Adds a compact clickable cloud-usage card to the left sidebar above Recent
  conversations and a 95%-viewport dashboard with fixed controls and central
  scrolling.
- Shows configured-provider connection state, exact/estimated/unavailable quota
  accuracy, provider windows and resets, costs, latest request, observed 429
  warnings, per-model totals, roles, and capability metadata.
- Adds user-labelled expected billing modes and local visual quota thresholds.
  A Free tier label is explicitly an expectation and never a billing guarantee.
- Builds the dashboard exclusively from local provider cache and the bounded
  usage ledger; it does not make background cloud calls or switch providers
  proactively.

# Agentic Router v0.9.3

This development version adds protected, provider-qualified cloud inference
through Groq, Google AI Studio, and Cerebras while preserving Ollama Local
behavior.

## Highlights

- Adds a provider registry and collision-safe `provider::model` identities with
  grouped model selectors, capability metadata, and repairable unavailable
  saved references.
- Adds official HTTP adapters for Groq's OpenAI-compatible API, the Gemini
  Developer API, and Cerebras Inference, including streaming, native tool or
  function calls, provider token usage, rate-limit snapshots, and typed errors.
- Protects API keys with Windows DPAPI for the current user. Settings retain
  opaque references only; keys never return to the browser, portable YAML,
  usage ledger, logs, or conversation history.
- Adds focused cloud-provider settings cards for masked key state, connection
  tests, model refresh, last refresh, model count, quota source, diagnostics,
  key replacement, and confirmed removal.
- Caches non-secret provider model metadata locally so qualified selections
  survive application restarts without automatically spending cloud quota.
- Requires explicit permission before a cloud behavioral conformance
  benchmark and keys results by qualified model revision and adapter protocol
  version rather than trusting advertised tool capability alone.
- Records each completed cloud provider call exactly once in the v0.9.2 usage
  ledger, including exact/estimated token source, price snapshot, failure or
  429 state, and observed rate-limit metadata.
- Adds deterministic fake-provider E2E coverage for encryption at rest,
  secret exclusion, model discovery, restart persistence, grouped selection,
  streaming, tools/functions, usage, rate limits, and cloud conformance.

# Agentic Router v0.9.2

This development version adds local token-usage analytics and transparent
equivalent paid-cloud cost estimates.

## Highlights

- Records metadata-only usage events at the Ollama provider boundary, using
  authoritative terminal `prompt_eval_count` and `eval_count` values when
  available and a visibly marked centralized estimate otherwise.
- Stores bounded daily JSONL files under `data/usage/` with concurrency-safe
  append, partial-tail recovery, configurable retention, streaming aggregation,
  filters, windows, and confirmed purge support.
- Separates input and output tokens, model roles, provider/model breakdowns,
  success, failure, cancellation, exactness, and event-time price snapshots.
- Adds Runtime views for selected and pinned windows, top models and roles,
  local/cloud totals, last update, and equivalent paid-cloud cost.
- Adds a versioned official-source pricing catalog and decimal cost calculation
  against an explicitly selected Google comparison model.
- Treats local Ollama inference as zero provider token cost and presents
  Free/Pro/Max only as subscription references without inventing token quotas
  or claiming exact Ollama Cloud savings.
- Extends portable YAML with usage preferences while deliberately excluding
  usage history.

# Agentic Router v0.9.1

This corrective development version makes the existing Git and conversation-persistence capabilities discoverable and safe in the main browser interface.

## Highlights

- Adds a sidebar Git card and dedicated panel with authoritative overview plus bounded current-session, working-tree, staged, and last-commit diffs.
- Supports explicit repository initialization on `main` and explicitly approved repository-local `user.name` and `user.email` without creating commits, staging files, or mutating remotes.
- Gives every conversation a stable Host-generated identity, saves before switching when history is enabled, and preserves the visible conversation when persistence fails.
- Adds explicit save, discard, and cancel choices for meaningful unsaved conversations and visible persistence status in the main interface.
- Makes Recent conversations identify the current session and safely persist the current conversation before resume.
- Reorganizes Settings into a responsive near-full-viewport interface with section navigation, dirty-state protection, focused validation errors, and persistent save controls.
- Simplifies workspace management with consistent accordions, section titles outside their content panels, information tooltips for static warnings, and an explicit `+` flow that reveals the new-workspace form only when requested.
- Keeps modal headers and action footers visible, lets dialogs grow to at most 95% of the viewport, and confines overflow scrolling to the central content area.
- Adds portable YAML import/export for global settings, with only `primary` and `fallback` model roles, strict field-and-line validation, atomic application, and deliberate exclusion of workspace paths, conversations, validation commands, and approvals.
- Adds an explicit Host-owned real-Ollama conformance endpoint and sequential PowerShell runner that reuse the production simple-call, nested-plan, and read-result-edit probes.
- Records the v0.9.1 release benchmark for all 17 locally installed model digests on Ollama 0.32.5: 10 passed and 7 failed protocol conformance.

# Agentic Router v0.9.0

This development version adds a narrow, host-owned Git delivery workflow to Execute review.

## Highlights

- Shows fresh branch, HEAD, upstream, ahead/behind, operation, conflict, staged, unstaged, and untracked state.
- Separates current execution-session files from pre-existing user changes and stages only explicit selections.
- Binds successful validation to selected file hashes and blocks stale or missing validation unless an allowed override is explicitly approved.
- Creates one exact commit, optional annotated tag, current-upstream branch push, and exact-tag push through structured operations.
- Requires immutable explicit approval for every Git write, including with the automatic execution policy.
- Records commit, tag, branch-push, and tag-push facts separately and disables history-contradicting internal undo after commit.

# Agentic Router v0.8.1

This maintenance release stabilizes the supervised Execute workflow introduced after v0.8.0.

## Highlights

- Separates the lightweight intent router from the execution coordinator.
- Adds behavioral tool-protocol conformance checks per model, Ollama version, and model digest.
- Treats malformed XML, truncated JSON, missing native tool calls, and related parser failures as typed recoverable protocol failures.
- Changes strategy after deterministic protocol failures and bounds retries, recovery, iterations, tool calls, and elapsed execution time.
- Makes execution plans host-owned, with host-generated identifiers and validated dependencies.
- Strengthens trusted-workspace confinement, file-conflict handling, validation evidence, execution review, and undo state.
- Expands browser-driven E2E coverage for planning, approvals, tools, recovery, persistence, validation, and protocol incompatibilities.

## Compatibility note

Ollama's declared `tools` capability is not treated as proof that a model can coordinate tools reliably. Direct coordination is enabled only after the exact installed model passes the host's behavioral conformance benchmark.
