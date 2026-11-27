# Agentic Router

<img src="AgenticRouter.Api/wwwroot/img/brand/agentic-router-full.png" alt="Agentic Router" width="480">

A **GPU-agnostic** local-first chat application that routes each user message to the most appropriate LLM through intent classification and model selection. Works with **1 to N GPUs**, CPU-only Ollama, or explicitly configured OpenAI, Groq, Google AI Studio, and Cerebras models.

Version `0.19.0_alpha` adds background web browsing, local SearXNG search and reuse of compatible resident models across clients. Windows and Linux x64 portable packages share the same Host.

## Download

| Current version | Platform | Package | Checksum |
| --- | --- | --- | --- |
| `v0.19.0_alpha` | Windows x64 | [Download ZIP](https://github.com/Shakansis/agentic-router-releases/releases/download/v0.19.0_alpha/AgenticRouter-0.19.0_alpha-win-x64.zip) | [SHA-256](https://github.com/Shakansis/agentic-router-releases/releases/download/v0.19.0_alpha/AgenticRouter-0.19.0_alpha-win-x64.zip.sha256) |
| `v0.19.0_alpha` | Linux x64 | [Download tar.gz](https://github.com/Shakansis/agentic-router-releases/releases/download/v0.19.0_alpha/AgenticRouter-0.19.0_alpha-linux-x64.tar.gz) | [SHA-256](https://github.com/Shakansis/agentic-router-releases/releases/download/v0.19.0_alpha/AgenticRouter-0.19.0_alpha-linux-x64.tar.gz.sha256) |

[View all versions and release notes](https://github.com/Shakansis/agentic-router-releases/releases).

Download the archive and its matching `.sha256` file. On Windows, extract the
ZIP and run `AgenticRouter.exe`. On Linux x64, extract the tar.gz and run
`./run-agentic-router.sh` (use `chmod +x AgenticRouter run-agentic-router.sh`
when required by the filesystem).

`0.19.0_alpha` is a pre-release intended for evaluation. The package is
self-contained and does not require a separate .NET installation. Ollama,
models, and optional harnesses can be installed from the onboarding experience
or Settings > Local resources. The initial setup screen appears before new
conversations by default and can be disabled or reopened from Local resources.

### What's new in 0.19.0_alpha

- Search with the Agent Browser panel closed. The specialist can read a source in the background, verify page text and show you the page. Hide keeps the page available.
- Configure Host web search with a managed SearXNG instance or an existing loopback instance, and select its search engines.
- Send up to three compatible Direct turns from different clients. AR can reuse the resident model and queues conflicting model switches in arrival order. Ollama controls inference parallelism.
- Saved conversations created by another client appear in the project conversation list on refresh.

The [0.19 release validation](docs/validation/release-0.19.0-alpha.md) records the browser/API tests, real-model trace and package checks.

Also included for users upgrading from 0.17

- API clients must supply a registered `workspaceId` when starting Chat or Execute,
  preparing supervision, proposing an editor change or deciding Git snapshot initialization.
  See [Selecting a project through the API](#selecting-a-project-through-the-api).
- Open [Agent Browser](docs/agent-browser.md) from the composer to inspect a page,
  interact with it and review the browser activity in the conversation.
- Use Codex with OpenAI and configure supported supervisor/worker combinations.
  See [cloud harnesses and hybrid supervision](docs/cloud-harnesses-and-hybrid-supervision.md).
- Configure the [Chat response time budget](docs/chat-response-time-budget.md).
  Time spent waiting for an approval or a user decision pauses the budget.

### Known issues

- **Qwen Code 0.25.0: incomplete inference metrics.** When a native request is
  cancelled before reporting usage, timing/token metrics may remain unavailable
  even if the answer finishes. Observed once; not reproduced in two subsequent
  checks. Frequency in normal use is unknown.

### What's new in 0.17.0_alpha

- Work in Chat and the Storytelling Editor with one shared composer, an initially
  closed tool pane, adjustable divider and compact editor controls. The Host records
  output-target decisions and keeps proposals reviewable before Apply.
  See [tool workspace](docs/tool-workspace.md).
- Configure OpenAI Responses, hosted web search and reasoning controls through
  the existing protected provider settings. Recovery reports provider progress and
  preserves tool continuity. See [OpenAI provider](docs/openai-provider.md).
- Clean up removed local models' saved configuration and expose throughput
  estimates separately from measured generation.
- Preserve the Codex/Ollama interrupted-reasoning correction from 0.16.1.

Included from 0.16:

- Keep a specialist fixed for the conversation, or let Automatic route each turn.
- Use the Storytelling Editor with RPG storytelling: review or rewrite a selection,
  compare changes before Apply, undo edits, and open/save Markdown in the trusted project.
- Type `@` in the composer to find project files and insert relative-path badges.
  File contents are not attached automatically.
- Accept every Native tool call in a response. Execution remains sequential by
  default; optional parallel reads retain individual Host validation and evidence.
- Manage installed Ollama models from the library, including explicit installation,
  verified removal, aliases, notes, favorites and last recorded use in AR.
- Use the active role's requested context, capped by the local model's declared
  capacity, and coordinate Direct model residency without stopping external models.
- Rewind Chat immediately to the original prompt; Execute rollback also restores
  captured file effects while preserving conflicting external changes.

See [release notes](RELEASE_NOTES.md) for scope and validation evidence.

Local settings, Benchmark results, usage records, and other files created under
`AgenticRouter.Api/data/` stay on this machine. That directory is ignored by
Git and is not part of the source or portable release archives. The local
`Properties/launchSettings.json` developer profile is ignored as well.

The public distribution repository contains its own README, the evaluation
license, reviewed brand image and screenshots, and downloadable release assets.
Source code, development documentation, diagnostics, tests, and local
application data are not included.

## 🎯 Project Mission

Agentic Router is a local-first application that routes conversations and supervised software-development tasks to local Ollama models or explicitly configured cloud providers.

The product has two user-visible modes:

- **Chat** routes a turn to a configured expert and streams one continuous answer. An expert is a configured combination of intent, model, optional device preference, and system prompt—not an autonomous process, agent graph, or tool-using worker.
- **Execute** lets the selected model + harness work directly inside a trusted workspace through Host-governed tools, approvals, validation, recovery, and reviewable evidence. A model-authored plan is optional and does not gate ordinary actions.

The Host, not the model, owns security boundaries, approval decisions, recovery budgets, persistence, tool execution, effect proof, and any plan identity used by an execution flow.

## 🏗️ Architecture Overview

The Host routes to configured specialists and resolves the selected provider, model and harness independently of GPU count:

### Hardware Flexibility

- **Single GPU**: Works seamlessly with one graphics card
- **Multi-GPU**: Supports multiple GPUs for distributed workloads
- **No GPU**: Runs on CPU-only systems
- **Remote Providers**: Connects to Ollama, OpenAI, Groq, Google AI Studio, or Cerebras through provider-specific HTTP contracts

### Multiple-GPU scope

The application detects and monitors mixed-vendor adapters. On Windows, NVIDIA
telemetry comes from `nvidia-smi`; AMD and other adapters are merged from DXGI
and Windows GPU performance counters. An explicit local GPU selection uses an
Agentic Router-owned headless Ollama server: `ollama:N` isolates CUDA N,
`rocm:N` isolates a single authoritatively indexed AMD adapter, and
`vulkan:all` opts into an experimental Vulkan server with scheduler spreading
across all Vulkan devices. A `Vulkan combined · prioritize <device>` option is
generated for every selectable physical GPU; it keeps all Vulkan devices
available while placing the chosen GPU first in the managed server's Vulkan
order. The saved preference identifies the discovered device/backend index,
not a hardcoded model name, and is remapped to Vulkan enumeration whenever the
server starts. `auto` preserves the configured user-managed Ollama endpoint.

Each managed server uses a separate loopback endpoint and a forced Ollama
backend. The Host verifies backend discovery before routing a request and never
falls back from an explicit selection to a different backend. On Windows all
owned servers share a Job Object with `KILL_ON_JOB_CLOSE`; persisted leases let
the next startup collect a prior orphan only when PID, start time, executable,
and listening-port ownership all match. External Ollama tray or service
processes are never stopped.

Combined Vulkan uses both VRAM pools by splitting model data; it does not create
physically unified memory. Heterogeneous Vulkan remains opt-in because current
Ollama allocation can be slower or less stable than native CUDA or ROCm. A
preferred Vulkan device is a scheduler priority hint, not a guarantee that it
will be filled completely before another visible device is used.

### Execution Pipeline

The application follows a flexible pipeline that adapts to available hardware:

1. **User Request**: User sends a prompt (e.g., "Create a dialogue for the tavern keeper based on campaign history")
2. **Specialist Selection**: Honor the fixed specialist, or use ordered local keyword rules to select an intent (e.g., "rpg-storytelling") without an inference call
3. **Model Resolution**: System resolves the target model based on configuration precedence
4. **Device Resolution**: System selects the appropriate device (auto, specific GPU, or CPU-only)
5. **Provider Connection**: Application connects to Ollama Local or an enabled cloud provider through the provider registry
6. **Inference**: Provider processes the request and streams the response
7. **Response Streaming**: Response streams in real-time to the UI with routing activity visible

**Key Point**: On the standard local Windows endpoint, explicit GPU selection is
Host-enforced through an isolated managed Ollama process. Custom/remote Ollama
endpoints remain user-managed. Cloud providers own their remote hardware
allocation and require an explicitly saved protected API key (Windows DPAPI or
Linux Secret Service).

### Execute Mode

Execute mode gives the selected specialist a direct, iterative tool loop inside a user-approved trusted workspace:

**Core Concepts:**
- **Trusted Workspace**: A user-approved directory where all file operations are confined
- **Specialist Ownership**: The selected specialist reasons, calls tools, observes each Host result, and continues without a resident translation model
- **Optional Progress**: A semantic plan is not required before ordinary workspace actions
- **Effect-Based Completion**: Actions count as completed only after the Host observes the required effect
- **Completion Report**: After a finished Execute attempt, one tool-free review by the selected model lists what was done, missing, or not verified in a collapsed report. It never starts corrections or changes Host status. See [report behavior and limits](docs/execution-completion-report.md).
- **Boundary-Based Approval**: Trusted-workspace actions are automatic by default; real external or elevated-risk effects remain explicit
- **Exact Process Permission**: An eligible approved process can be remembered only as its resolved executable, exact arguments, and workspace-relative working directory; saved permissions are scoped to one workspace and revocable in Settings
- **Tool Effect Registry**: Post-resolution effect typing (inspection, file creation, modification, deletion, etc.)
- **Codex Context Authority**: The Host-resolved effective context window is passed unchanged to the isolated Codex model catalog and thread; automatic compaction starts at 98% of that same total active-context limit
- **Bounded Codex Continuation**: One visible continuation on the same model, provider, thread, workspace, and approval policy is allowed after an idle/disconnected stream or an unexpected App Server exit; the recovery prompt includes the exact cause and Host-confirmed plan/effect state
- **Browser Message Buffer**: During an active response the ordinary Send button queues follow-up prompts locally in the current browser; a detached composer control cancels the response, queued items can be edited or removed inline, and the next ready item submits automatically after completion; drafts being edited never auto-submit and the queue is not persisted
- **Project File References**: Type `@` in the composer to search the active workspace and insert a filename badge. The model receives the relative path at that position in the message; file contents are not attached automatically. See [file reference behavior](docs/composer-file-references.md).
- **Native Tool Batches**: Every emitted call receives its own validation and result. Execution is sequential by default; optional bounded parallel reads use the existing Host authority. See [multi-tool execution](docs/native-multi-tool-execution.md).
- **Same-turn Steering**: Queued items can steer the exact active Codex, OpenCode or Qwen Code turn; Native and Claude Code remain queue-only and the disabled queued-item action explains that distinction
- **Context Accounting**: Live context usage remains fixed directly above the composer as backgroundless text, outside the prompt panel, while retaining its detailed usage popover

### Specialists, writing and model library

Choose Automatic routing or fix a specialist in the conversation header. With
RPG storytelling fixed, open the Storytelling Editor to work on a separate
Markdown draft. Review or rewrite a selection, inspect the comparison and apply
explicitly. Workspace open/save, conflict checks, preview and Markdown export
keep the draft under user control. Unsaved drafts live in the current tab.
See [the editor contract](docs/rpg-specialist-editor.md).

![Storytelling Editor comparison before Apply](distribution/screenshots/13-storytelling-editor.png)

Project file references stay inline with the prompt and send relative paths.

![Project file reference in the composer](distribution/screenshots/14-project-file-references.png)

These captures use deterministic test content; they illustrate the interface.

Settings > Models and routing includes the installed model library: explicit
installation/removal, aliases, notes, favorites, visibility and last recorded
successful use in AR. Removal is verified against Ollama's installed registry.
See [model library behavior](docs/model-library.md).

For local inference, the active role or exact-model context preference is capped
by the model's declared capacity. The context display distinguishes requested
and effective values; these estimates do not prove that available hardware can
allocate that window. See [runtime settings](docs/model-runtime-performance.md).

### Execute strategy on the Send button

In Execute mode, the Send button becomes a split control. Click its small right-hand
segment—the current `A`, `D`, `S`, or `∞` indicator—to choose the strategy for the
next request, then use the main Send segment or Enter normally:

| Strategy | Use it when | Behavior |
| --- | --- | --- |
| **Auto (`A`)** | You want the Host to choose the smallest adequate execution path. | Keeps bounded work in Direct; a structured objective or accepted plan above the configured direct-plan limit uses Supervisor. |
| **Direct (`D`)** | The request is focused and should stay in one execution context. | Runs the selected model + harness directly, without the durable supervisor queue. |
| **Supervisor (`S`)** | The task benefits from decomposition and independent verification. | Creates one durable local run with serial supervisor/worker contexts and uses the selected approval policy. |
| **Autonomous (`∞`)** | You explicitly want an eligible local task to continue without discretionary approval pauses. | Uses the same durable supervisor flow and delegates every decision the user could approve for that run. Hard Host boundaries still apply. |

The strategy is part of the request, not a global default. `/direct` and
`/supervisor` remain input aliases. Autonomous is deliberately available only
through the explicit `∞` selection: it does not turn the approval selector into a
general unrestricted policy, cannot escape the trusted workspace, and cannot bypass
process, Git, provider, capability, validation, or recovery limits.

### Durable supervised and autonomous execution

Supervisor and Autonomous keep one Host-owned durable run while the selected
harness alternates serially between independently configured local or cloud supervisor and
recoverable worker contexts. They do not create concurrent agents or delegate
recursively.

- The supervisor decomposes a bounded queue, verifies current Host evidence against
  explicit criteria, rejects discrepancies, and sends a focused correction back to
  the active worker.
- Worker and supervisor default to the same model; Settings can select a different
  supervisor, including cloud/local or local/cloud. Both providers must be supported
  by the selected harness. Native supports the configured providers; Codex supports
  Ollama Local and OpenAI API using AR's protected credentials through the Host.
- Provider/model identities, available revisions, endpoints, harness/version,
  workspace and approval policy are fixed for the run. Local models retain digest
  and GPU checks. Cloud catalog revisions do not pin immutable model weights.
  No route is switched silently. See the [route contract](docs/cloud-harnesses-and-hybrid-supervision.md).
- Autonomous disables the ordinary approval selector for that request and authorizes
  only actions that the user could otherwise approve. Hard rejections remain hard
  rejections, and ambiguous or unsafe actions do not become permitted.
- The Host persists sanitized checkpoints and a write-ahead action ledger when local
  history is enabled. Hidden reasoning, raw provider payloads, secrets, and full file
  contents are not checkpointed.
- Closing or reloading the browser does not cancel the run. Reopening the saved
  conversation replays retained activity and reattaches to the same Host run.
- A cancellation stays in progress until the execution task settles. If settlement
  takes longer than 30 seconds, the Host reports that delay and retains workspace
  ownership until the task actually ends.
- Restart policy is explicit: `manual` waits for Resume; `auto-safe` continues only
  from a proven committed boundary. Route drift, workspace drift, pending approval,
  or ambiguous action state waits for the user instead of replaying blindly.
- A failed checkpoint write pauses a durable run without replaying model actions;
  explicit resume reconciles the workspace against the last valid checkpoint.
- Direct Execute remains available explicitly and has no supervision/checkpoint
  overhead. Verified actions and new Host observations can continue beyond 20
  tool calls; the configured limit now counts consecutive attempts without new
  evidence. A repeated successful read of unchanged data does not reset it.
- A required recovery decision is shown in the active conversation. If the live
  event stream stops delivering events, the browser reconnects from its last
  received sequence without submitting the prompt again.

### Effort by supervised phase

Open **Settings > General** to configure `low`, `medium`, or `high` effort for each
supervised phase. These are reasoning-effort levels—not Benchmark scoring weights—and
they never change permissions, available tools, the selected route, trusted-workspace
boundaries, validation criteria, or recovery budgets.

| Phase | Default | Where it influences the run | Why this default |
| --- | --- | --- | --- |
| **Plan** | `high` | Decomposition, criteria, and bounded work queue. | Early planning errors propagate through every later step. |
| **Work** | `medium` | Each focused worker implementation turn. | Balances execution quality with repeated-turn cost and latency. |
| **Verify** | `medium` | Review of current Host-observed artifacts and criteria. | Verification needs care but starts from concrete evidence. |
| **Complete** | `low` | Final synthesis after the Host has accepted the work. | Completion should summarize proven facts, not re-solve the task. |
| **Recovery** | `high` | A materially different correction after failure or discrepancy. | Recovery is the phase most likely to need deeper diagnosis. |

The Host records the requested level and each harness maps it to its reviewed native
control when available. Native Ollama, Codex, OpenCode, and Qwen Code receive their
protocol-specific effort setting; Claude Code through Ollama uses explicit prompt
guidance because that compatibility path has no reviewed effort field. Unsupported
native controls fall back visibly to prompt guidance. `low` never means disabled
reasoning, and unknown values are rejected atomically when settings are saved.

**Available Tools:**
- `list_files` - List directory contents
- `read_file` / `read_files` - Read one file or a bounded group of files
- `get_file_info` - Get file metadata
- `search_text` - Search for text within files
- `create_file` - Create new files
- `create_files` - Create 1-50 new UTF-8 text files as one validated batch
- `write_file` - Write to existing files
- `replace_text` - Replace text in files
- `apply_patch` - Apply multiple text replacements
- `create_directory` - Create directories
- `run_process` - Execute allowed processes with policy validation
- `delete_paths` - Delete explicit bounded paths with hash checks and undo evidence
- `run_validation_profile` - Run configured validation profiles
- `web_search` - Search current external sources when the effective route and configured Host integration support it
- `download_file` / `download_files` - Save one or up to 50 public HTTPS files to trusted workspace paths (1 GiB per request) in interactive Execute. A transfer requires explicit approval, including Auto and Autonomous. Existing files receive a keep-or-replace choice; Autonomous keeps them and reports the replacement URL. Benchmark runs do not offer downloads because they cannot request an interactive decision.

**Security Boundaries:**
- All file paths are canonicalized and confined to the trusted workspace
- Direct filesystem access to `.git` metadata is rejected; structured Git services remain separate
- Protected instruction files require explicit mention in the user objective
- Process execution uses an allowlist policy
- Remembered process approvals never create wildcard shell or executable permissions
- File writes use observed hashes to detect stale or external changes
- Batch creation validates every target before the first write, verifies every
  result, and rolls back files created by a failed batch
- Deletion requires explicit paths, hash validation, and bounded recovery evidence
- Downloads show every URL and destination before approval, require public IPv4 destinations (including redirects), stream with a byte limit, verify saved bytes, and preserve completed files while reporting failures in a batch

**Git Delivery:**
Execute mode includes a safe Git workflow for committing changes:
- Bounded status, diff, log, and commit data inspection
- Structured staging, unstaging, commit, annotated-tag, and push operations
- Repository initialization on `main` (Execute mode only, requires approval)
- Repository-local `user.name`, `user.email`, and `origin` configuration
- History-contradicting undo is disabled after commit

## 🛠️ Tech Stack

### Backend
- **.NET 10** - Latest .NET platform
- **ASP.NET Core Web API** - Minimal hosting model with controllers
- **Provider registry** - Ollama Local, OpenAI, Groq, Google AI Studio, and Cerebras
- **Protected secrets** - Windows DPAPI or Linux Secret Service with opaque references in ordinary settings
- **Server-Sent Events (SSE)** - Streaming mechanism for real-time updates
- **CancellationToken** - Proper async cancellation throughout the pipeline
- **GPU Discovery Service** - Windows SetupAPI/DXGI/NVIDIA SMI or Linux NVIDIA SMI/DRM sysfs

### Frontend
- **Vanilla HTML, CSS, JavaScript** - No frameworks, no build pipeline
- **Server-Sent Events** - Real-time streaming of chat responses
- **Collapsible activity panels** - Routing and inference details in secondary UI area

### Testing
- **Playwright for .NET with MSTest** - Browser-driven end-to-end tests
- **Fake Ollama Server** - Deterministic test double for provider boundary
- **Fake Cloud Provider Server** - Deterministic OpenAI Responses, Groq, Gemini, and Cerebras contracts without quota use

### Dependencies
- `HtmlSanitizer` (9.1.973) - Safe HTML rendering
- `Markdig` (1.3.2) - Markdown parsing

## 📁 Project Structure

```
/
  AGENTS.md                    # Project mission and architectural rules
  README.md                    # This file
  AgenticRouter.slnx           # Solution file
  AgenticRouter.Api/
    Controllers/               # HTTP endpoints (Chat, Settings, Models, Devices, Execute, Git, etc.)
    Chat/                      # Chat turn coordination and streaming
    Configuration/             # Settings store, validation, and defaults
    Devices/                   # GPU discovery service
    Markdown/                  # Safe markdown rendering
    Execution/                 # Execute mode: plans, tools, approvals, validation, Git delivery
      ApprovalCoordinator.cs
      ExecutionPlanService.cs
      LocalActionService.cs
      LocalActionPlanner.cs
      ToolEffectRegistry.cs
      ToolProtocolConformanceService.cs
      ValidationProfileService.cs
      GitDelivery/             # Git workflow integration
    Providers/
      Ollama/                  # Ollama HTTP communication
      Cloud/                   # OpenAI, Groq, Gemini, Cerebras, registry, and protected keys
      CapabilityServices.cs    # Capability detection and metadata
      ProviderDispatchClient.cs
      ProviderHealth.cs
    Contracts/                 # Typed request/response contracts
    Runtime/                   # GPU/memory metrics, request tracking, context profiles
      OllamaRuntimeProfileService.cs
      OllamaManagedServerManager.cs
      ModelRequestTracker.cs
      RuntimeStatusService.cs
    Usage/                     # Token usage analytics, pricing, reconciliation
      UsageLedger.cs
      PricingCatalog.cs
      UsageReconciliationService.cs
    WorkspaceProfiles/          # Trusted workspace configuration
    ProjectAwareness/           # Repository instruction detection
    Recovery/                  # Backup, restore, safe mode, diagnostics
    Observability/             # Incident journal, trace tracking
    Models/                    # Model organization, favorites, profiles
    Routing/                   # Intent classification and model resolution
    Sessions/                  # Conversation persistence and management
    wwwroot/
      index.html               # Main chat UI
      styles.css               # Application styling
      app.js                   # Frontend logic
    data/                      # Local JSON configuration store
  tests/
    AgenticRouter.EndToEndTests/
      ExecuteCoreEndToEndTests.cs # Core browser/API Execute scenarios
      ProviderAndUiEndToEndTests.cs # Provider and browser UI scenarios
      FakeOllamaServer.cs      # Test double for Ollama
      FakeCloudProviderServer.cs # Test double for cloud providers
      TestEnvironment.cs       # Test setup utilities
    FakeOllamaCli/             # Managed-process lifecycle/backend test double
  docs/                        # Decision documents and benchmarks
  tools/
    diagnostics/               # Maintainer diagnostics scripts
```

## 🚀 Getting Started

### Prerequisites

- **.NET 10 SDK** - Latest .NET runtime and SDK
- **Ollama** - Local LLM provider running on `http://localhost:11434` (or remote Ollama instance)
- **GPU** (optional): Any graphics card or multiple GPUs - application is GPU-agnostic
- **No GPU**: Application works on CPU-only systems

### Installation

1. Clone the repository:
```bash
git clone <repository-url>
cd agentic-router
```

2. Restore dependencies:
```bash
dotnet restore
```

3. Configure local resources:
- On Windows and Linux x64, the empty conversation screen reports whether Ollama, compatible
  local models, and each optional harness are available.
- On Windows, missing tools can be installed on demand from that screen. Ollama, Codex, and
  Claude Code use fixed WinGet package identifiers; OpenCode and Qwen Code use
  their fixed official npm packages.
- On Linux, guided Ollama setup uses only official packages. AMD users choose
  Vulkan (base package plus `OLLAMA_VULKAN=1`) or ROCm (base plus the official
  ROCm supplemental package). GPU drivers and models are never installed
  automatically. Optional harnesses are discovered from Linux paths/PATH and
  remain manual installs in this release.
- After core readiness is reached, the welcome checklist disappears. The same
  validator and actions remain available under **Settings > Harnesses**, where
  Codex is marked as the recommended (but never mandatory) Execute harness.
- Model recommendations use the largest detected GPU's dedicated memory and
  keep headroom for context/runtime allocation. Downloads run through Ollama's
  `/api/pull` endpoint and expose provider progress.
- **Remote Ollama**: configure the Ollama URL in settings (for example,
  `http://remote-server:11434`). Guided Ollama installation applies only to the
  local machine.

4. Run the application:
```bash
dotnet run --project AgenticRouter.Api
```

5. Open browser at `http://localhost:5000`

The Host never accepts an executable or package command from the browser. Setup
actions select a reviewed resource identifier, and availability is reported only
after the normal Ollama or harness discovery path observes the resource.

### Hardware Requirements

The application is designed to work with any hardware configuration:

- **Minimum**: CPU-only system with Ollama
- **Recommended**: Single GPU for better performance
- **Advanced**: Multiple GPUs for distributed workloads
- **Remote**: No local GPU required if using remote LLM providers

### Configuration

Configuration is stored in a local JSON file in the `data/` directory. The application supports:

- Ollama base URL
- Compatibility specialist-profile identity (`coordinatorModel` on the version-1 wire contract); the selected request model + harness owns current Execute routing
- Global default expert model
- Global default device (or `auto`)
- Configurable intent profiles
- Model override per intent
- Device override per intent or model
- System prompt per intent
- Slow-request warning threshold (`T`, with a stronger warning at `2T`); warnings do not cancel an active turn
- Heartbeat interval for long-running streams
- Auto-to-Supervisor direct-plan limit (default `5` accepted structured steps)
- Per-phase supervised reasoning effort for Plan, Work, Verify, Complete, and Recovery

Default intents include:
- `general-chat`
- `documentation`
- `software-development`
- `software-architecture`
- `rpg-storytelling`
- `review-and-testing`

The **Advanced** settings section can export and atomically import a portable
`agentic-router.yaml` backup. It includes the Ollama connection, default and
intent models, compatibility model fields, GPU choices, system prompts, context,
runtime, execution, retention, project-awareness, and Git-delivery limits.
Ollama runtime role profiles, memory headroom, and exact model/digest overrides
are portable too. Workspace paths, conversations, validation commands,
approvals, and measured hardware evidence remain local and are intentionally
excluded.

Each model group uses only `primary` and optional `fallback` values. The
version-1 portable schema still round-trips legacy `router`, `action`, and
`coordinator` groups so existing backups remain readable; `router` and `action`
do not participate in current routing, and `coordinator` does not override the
model explicitly selected for an Execute request.

```yaml
schema_version: 1
models:
  coordinator:
    primary: qwen3-coder:30b
  software-development:
    primary: qwen3-coder:30b
    fallback: qwen3.6:latest
  review-and-testing:
    primary: devstral-small-2
    fallback: gemma4:12b
execution:
  max_direct_plan_steps: 5
  plan_effort: high
  work_effort: medium
  verify_effort: medium
  complete_effort: low
  recovery_effort: high
```

Unsupported roles and keys are rejected with field and line diagnostics; the
existing configuration is not modified when parsing or validation fails. The
same operations are available at `GET /api/settings/yaml` and
`PUT /api/settings/yaml`.

### Ollama runtime context and memory profiles

Local Ollama requests use native `/api/chat` with a Host-selected `num_ctx`.
Profiles are resolved per specialist, primary, fallback, benchmark, model-test,
web-search-synthesis, and vision role. An
optional override applies only to one exact local model ID and digest. The
provider context and model-declared context remain hard ceilings.

Request fit reserves output and accounts for bounded messages, tool state, and
image overhead. It grows only through the configured discrete context ladder.

`GET /api/runtime/profiles` exposes policy and evidence.
`POST /api/runtime/profiles/analyze` reads metadata without loading a model.
`POST /api/runtime/profiles/measure` requires explicit permission because it
loads a real model and restores the measured target's prior loaded state when
possible. Measured records stay local under
`data/runtime-profiles/ollama-model-memory.json` and are never included in
portable YAML.

### Token usage and equivalent cost

Runtime settings show token usage for rolling, daily, seven-day,
calendar-month, provider-specific, and bounded custom windows. Up to four
windows can be pinned. Events are stored locally as bounded daily JSONL under
`data/usage/`; the ledger contains usage metadata only and deliberately excludes
prompts, responses, images, tool arguments, file contents, and secrets.

Ollama terminal token counts are authoritative when present. Missing counts use
one conservative estimator and remain labeled as estimated. Local Ollama
inference has zero provider token cost. The optional cloud value is an
equivalent estimate against the explicitly selected comparison model and its
versioned official-source price snapshot; it is not an Ollama Cloud token quota
or an exact savings claim. Usage history can be queried through
`GET /api/usage/overview` and `GET /api/usage/summary`, while
`DELETE /api/usage?confirmed=true` explicitly purges it. Portable YAML includes
usage preferences but never exports the ledger.

### Cloud usage and mandatory local fallback

Configure OpenAI in **Settings > Providers > OpenAI**, using a protected API key.
The card supports organization/project IDs, service tier, output token limit,
and verbosity; reasoning controls remain in **Inference profiles**. Generation
uses the Responses API. See [OpenAI provider](docs/openai-provider.md) for
capability evidence, supported options, and validation limits.

When an intent primary resolves to OpenAI, Groq, Google AI Studio, or Cerebras, its
fallback must resolve to one exact installed Ollama Local model. Settings reject
a missing, cloud, unavailable, or ambiguous fallback before saving. At runtime,
an eligible timeout, provider outage, rate limit, quota failure, or supported
transient provider error can switch once to that local model. Cancellation,
invalid requests, policy denials, and non-retryable failures never trigger the
fallback.

The clickable **Uso cloud** card is in the left sidebar above Recent
conversations. Its dashboard reads only the local provider cache and bounded
usage ledger. It shows quota accuracy, provider/model totals, observed roles,
cost estimates, reset information, 429 warnings, and local threshold alerts.
The expected Free tier, Paid, or Unknown billing mode changes display labels
only and is not a guarantee from the provider.

### Web search, citations, and image input

The composer shows the active provider/model plus compact Local, Cloud, Tools,
Web, Vision, Structured, Primary, and Fallback tags when supported. Capability
evidence comes from provider metadata, Ollama `/api/show`, explicit adapter
contracts, and separate behavioral tool conformance; model names alone do not
prove support.

The active model decides when to search. Chat and Execute prefer the configured
Host `web_search` tool wherever the route supports it. Native calls the Host
directly, Codex uses a dynamic tool, and Claude Code, Qwen Code, and OpenCode
use the local MCP bridge. In **Settings → Providers → Busca na web**, run the
one-time **Instalar SearXNG neste computador** if needed, check the desired
engines, and click **Save changes** in the settings footer to apply them to chats. To try the selection first, open **Testar busca com LLM antes de salvar**, choose a model and enter a query. AR starts its private loopback instance on launch
and stops it on exit. Windows runs it in Ubuntu on WSL. Linux runs it directly
under the signed-in user. **Conexão com o SearXNG** also accepts an existing local
installation. The Host sends search terms only when a tool
call requests them. SearXNG forwards them to the selected engines. This path
requires no Ollama Web Search key. Existing Ollama search settings remain
available for installations that explicitly use that integration.

For an externally managed instance, enable `json` in `search.formats` and leave the `categories`
preference unlocked so SearXNG honors per-request engine selection. The Host
checks the catalog before sending terms. A missing engine or an unavailable
instance produces an actionable failure on that route.
See the [local setup and validation example](docs/PLAN-v60-automatic-host-web-search.md#local-searxng).

When the Host tool is unavailable, a route with native search uses the harness
or model provider. A yellow border and the Web icon's tooltip identify this
source. Host results carry bounded untrusted excerpts and absolute HTTPS
citations. Selecting a route alone does not issue a search.

JPEG, PNG, WebP, and GIF images can be selected, dropped, or pasted into the
composer. The Host verifies signatures, count, decoded byte limits, dimensions
where practical, and the selected model's vision contract; SVG and mismatched
content are rejected. Before a cloud provider receives image bytes, the user
must confirm that upload for the current browser session and provider. History
stores only bounded attachment metadata with a `missing-attachment` marker;
image bytes and cloud-upload approvals are never persisted.

### Project Knowledge / RAG

Agentic Router can use AnythingLLM as an optional project-scoped knowledge
source. Configure the AnythingLLM server and developer API key in the selected
project, choose one or more AnythingLLM workspaces, and explicitly enable
Knowledge/RAG for that project. The key is protected by the platform secret
store and is never returned to the browser after saving.

Before an enabled turn, Agentic Router performs bounded vector retrieval and
injects relevant chunks into its own managed context. AnythingLLM remains
responsible for documents, embeddings, chunking, indexing, and vector storage;
it never owns Agentic Router generation, routing, model selection, execution,
security, or persistence. Disabling Knowledge/RAG preserves the configured
provider and libraries. Retrieval failure is visible in activity evidence and
does not terminate an otherwise valid turn.

## 🎮 Usage

### Interface Overview

The application provides a clean, dark-themed interface with real-time status monitoring:

![Main Interface](screenshots/main-interface.png)

**Main Interface Features:**
- **Sidebar Status**: Shows Ollama connection status, available local models, detected graphics devices, trusted workspace, authoritative Git state, token usage, and clickable cloud usage
- **Chat Workspace**: Main conversation area with streaming responses
- **Specialist selector**: Keep Automatic keyword routing or fix a specialist for the conversation, independently of the model picker
- **Storytelling Editor**: Available when RPG storytelling is fixed. Open text/Markdown drafts, review selected passages, compare contextual synonyms, inspect repeated words, explicitly apply replacements, and export `.md`; unsaved drafts stay in the current tab, with explicit workspace saving and Markdown export. See [the editor contract](docs/rpg-specialist-editor.md)
- **Model Selector**: Choose "Auto" for intent-based routing or select a specific model
- **Execute Send Strategy**: In Execute, use the split Send control to select Auto, Direct, Supervisor, or Autonomous per request
- **Projects and conversations**: Groups bounded conversation history by project, provides direct new-chat and project-edit actions, and keeps the active workspace explicit
- **Focused project settings**: Shows profile, optional AnythingLLM Knowledge/RAG, local history, and validation settings for only the selected project
- **Benchmark Lab**: Compares selected Model × Harness pairs through the production Execute path, preserves each sequential repetition, and renders structured recommendation reports
- **Collapsible Activity**: Routing and inference details in expandable panels
- **Recent Conversations**: Shows saved sessions for the active workspace and supports explicit resume
- **Git Panel**: Shows repository overview and bounded current-session, working-tree, staged, and last-commit diffs

### Configuration Dialog

Open **Settings** to access the configuration interface:

![Settings Dialog](screenshots/settings-dialog.png)

**Configuration Options:**
- **Section Navigation**: Uses a near-full-viewport desktop menu and a compact selector on narrow screens
- **General Settings**: Ollama URL, default model/GPU, Auto direct-plan limit, supervised phase effort, runtime limits, and local-resource preferences
- **Intent Configuration**: Per-intent model overrides, device preferences, and system prompts
- **Model Selection**: Choose from installed Ollama models for each intent
- **Workspace and Git Summaries**: Opens the trusted-workspace, project Knowledge/RAG, history, validation, and read-only Git configuration surfaces
- **Portable YAML**: Import, copy, download, and restore global configuration without exporting workspace-local or conversation data

### Sending a Message

1. Type your message in the composer at the bottom
2. In Execute, click the small strategy segment on the right side of Send and choose `A`, `D`, `S`, or `∞`; Chat does not show this control
3. Press **Enter** or the main Send segment to send (Shift+Enter for line break)
4. While a response is active, Send or Enter adds the draft to the browser-only queue; use the separate upper-right control to cancel the active response
5. Edit, delete, or—on Codex, OpenCode and Qwen Code—steer a queued item with its inline icon actions
6. The router resolves the requested model, harness, and execution strategy
7. Response streams in real-time with routing and Host activity visible in collapsible details

Refreshing or closing the browser detaches it from an accepted Chat turn or
durable supervised Execute run; opening the same conversation reattaches to
surviving Host activity. **Stop**
cancels the matching run. A prompt that was already accepted is not submitted a
second time during reconnection.

### Model Resolution Precedence

The expert model is resolved in this order:
1. Model explicitly selected for the current request
2. Configured model override for the detected intent
3. First installed and available model in intent's preferred-model list
4. Configured global default model
5. Fail with actionable configuration error

### Device Resolution Precedence

The device preference is resolved in this order:
1. Request-level device override (when supported)
2. Detected intent's configured device override
3. Selected model's configured device override
4. Global default device
5. `auto`, delegated to the provider

**Important**: `Auto` delegates allocation to the configured Ollama endpoint.
On Windows with the standard local endpoint, CUDA, ROCm, and combined Vulkan
choices are enforced by Agentic Router-owned headless servers. Startup fails
explicitly when the requested backend cannot be verified; an exact selection
never silently degrades to another GPU or CPU.

### Configuration UI

Open **Settings > Models and routing** to:
- Set model overrides per intent
- Configure device preferences from the adapters available on this machine
- Customize system prompts for each intent
- Manage preferred model lists

Press **Escape** to close the configuration dialog.

## 🧪 Testing

### Run End-to-End Tests

```bash
dotnet test tests/AgenticRouter.EndToEndTests/AgenticRouter.EndToEndTests.csproj -c Release --settings playwright.runsettings --filter "FullyQualifiedName!~AgenticRouter.EndToEndTests.Real&FullyQualifiedName!~InstalledHarnessUpgradeEndToEndTests"
```

The complete deterministic suite runs a real browser and Host API with providers
simulated at their external boundary. Installed-CLI integration and real-model
acceptance are separate opt-in groups; passing deterministic tests does not
establish real inference quality or GPU capacity. Real-model runs require explicit
authorization. When a local AR instance is running, use isolated build outputs
and `AGENTIC_ROUTER_E2E_*_PATH` overrides for the API and fixture executables.
Keep the user's running instance and data directory separate from validation.

The 0.16.1 Windows portable binary passed all **13/13** opt-in real-model/history
cases with the installed `qwen3.8:27b-q4_K_M` and all five harnesses, including
Native multi-tool execution and Storytelling Apply/Undo. The
[acceptance record](docs/validation/release-0.16.1-alpha.md) records the exact
versions, results and validation limits.

### Benchmark Lab production scenarios and repeated runs

Use **Help** in the Benchmark Lab header for the local
[Benchmark Lab guide](AgenticRouter.Api/wwwroot/benchmark-help.html): controls,
test criteria, failure explanations, ranking, recommendations, routing impact,
history and the advanced evidence glossary. Failed tests show plain-English
summaries; **Advanced details** retains technical evidence.

Benchmark Lab keeps CRUD and Agent Behavior scenarios versioned and adds a Real
Life Problem suite that exercises the same production Execute entry point used
by an ordinary request. Its external validator checks preserved project files,
the requested new artifacts, browser startup, missing assets, console errors,
and the Host terminal result without introducing a benchmark-specific agent
loop. Operational diagnostics such as tool calls, repeated actions, recovery,
duration, and token provenance remain separate from pass/fail acceptance.

The Benchmark Lab **Sequential runs** control accepts 1–20 repetitions. The
browser starts the complete selected Model × Harness matrix again only after
the preceding run reaches a terminal state. Every repetition receives its own
run ID and immutable history record, so repeated measurements remain available
for comparison and recommendation analysis instead of being collapsed into a
single averaged result. Canceling the active run prevents remaining repetitions
from starting.

If live Benchmark events fall outside the retained event journal, the dashboard
rebuilds from a Host snapshot. An infrastructure failure stops the matrix while
preserving earlier cells; an ordinary test failure may be followed by the next
test. If final-result storage fails, the current Host retains the result for
inspection and export. The next cell never starts while a timed-out Execute task
is still active.

### Run the real Ollama protocol benchmark

Start the Release Host against the intended Ollama instance. After confirming
that the GPU is available, run:

```powershell
.\scripts\run-real-tool-protocol-benchmark.ps1 `
  -BaseUrl http://127.0.0.1:5294 `
  -TimeoutSeconds 1500
```

The benchmark uses the Host's production conformance service and records a
machine-readable JSON report plus a Markdown summary under the ignored
`artifacts/benchmarks/` directory. It runs models sequentially and keys each
result by exact model, digest, and Ollama version. The v0.9.1 release evidence is
documented in
[`docs/benchmarks/v0.9.1-ollama-0.32.5.md`](docs/benchmarks/v0.9.1-ollama-0.32.5.md).

### Test Coverage

The E2E suite covers:
- Application and chat UI load successfully
- Configuration loads, validates, saves, and survives page refresh
- Documentation request resolves to configured documentation model
- Request-level model override wins over automatic resolution
- Single-device environment works without GPU prompting
- Streamed tokens build one continuous assistant response
- Activity events remain collapsible while answer streams
- Next user message retains prior session context
- Unavailable model produces useful visible error with trace ID
- Provider failure reaches UI without generic silent fallback
- Explicit native tool-protocol conformance uses the installed model digest and typed failures

**Note**: Each test has a maximum timeout of 60 seconds. Tests exceeding this limit indicate implementation or synchronization issues that must be resolved.

## 📡 Streaming Contract

### Selecting a project through the API

List registered projects with `GET /api/workspaces`. Send the chosen profile's `id` as
`workspaceId` in the JSON body of every `POST /api/chat/stream` (Chat and Execute),
`POST /api/supervision/runs/prepare`, `POST /api/story-editor/proposals` and the Execute
snapshot preflight at `POST /api/history-files/git-decision`.
This is a breaking change for existing clients. An omitted, blank or unknown ID
rejects the request before inference or execution. The selected project stays bound
to the run, including subsequent approvals, validation and undo. Sending a turn to
another registered project leaves the UI's project selection intact.

The application uses Server-Sent Events (SSE) to stream typed events:

### Chat Mode Events
- `turn.started` - Turn processing begins
- `intent.detected` - Router identifies user intent
- `route.selected` - Model and device resolved
- `model.started` - Expert model begins inference
- `response.delta` - Text token for assistant answer
- `heartbeat` - Keep-alive during token gaps
- `response.completed` - Turn finished successfully
- `turn.failed` - Turn failed with error

### Execute Mode Events
- `execution-plan-created` - An optional Host-owned execution plan was created
- `execution-plan-revised` - An optional plan was revised while preserving completed steps
- `action.proposed` - The selected specialist proposes a tool action
- `action.approved` - User approved the action
- `action.rejected` - User rejected the action
- `action.started` - Tool execution begins
- `action.completed` - Tool execution succeeded
- `action.failed` - Tool execution failed
- `git.staged` - Files staged for commit
- `git.committed` - Commit created
- `git.pushed` - Changes pushed to remote

Only `response.delta` contributes to the visible assistant answer. Routing, model, device, timing, heartbeat, and all Execute events appear in a secondary collapsible activity area.

## ⚠️ Explicit Non-Goals

The following are explicitly out of scope unless a later approved specification requests them:

The current product deliberately excludes:

- unrestricted filesystem or operating-system access;
- recursive autonomous delegation and unsupervised agent graphs;
- background schedulers or distributed execution;
- automatic model downloads without an explicit user action;
- authentication, billing, telemetry platforms, installers, and auto-update;
- cross-host or utilization-aware GPU scheduling beyond the managed local
  CUDA, ROCm, and Vulkan profiles;
- frontend frameworks and JavaScript build pipelines;
- destructive Git history rewriting.

Bounded Host capabilities, approved process execution, conversation persistence,
optional cloud providers, and the harness MCP bridge are implemented product
behavior and are therefore not listed as non-goals.

## Key Architectural Insights

### GPU-Agnostic Design

The application is built to be completely hardware-agnostic:

- **GPU Discovery**: `WindowsGpuDiscoveryService` combines NVIDIA SMI with DXGI, uses SetupAPI as a fallback, and gracefully degrades when a telemetry source is unavailable
- **Always Available "Auto" Option**: The `auto` device is always present, delegating hardware selection to the provider
- **Managed Local Affinity**: explicit Windows selections route to Host-owned,
  backend-forced Ollama servers; `Auto` and custom/remote endpoints remain
  provider-managed

### HTTP-Based Provider Architecture

The `IOllamaClient` interface demonstrates a clean HTTP-based provider pattern:

- **Standard HTTP Client**: Uses `HttpClientFactory` for provider communication
- **Extensible Design**: The interface can be implemented for any HTTP-based LLM provider (OpenAI, Anthropic, etc.)
- **Streaming Support**: Full async streaming support via `IAsyncEnumerable`
- **Error Handling**: Provider-specific exceptions with stage, message, and recoverability information

### Configuration-Driven Routing

- **Intent-Based Routing**: Router classifies requests into predefined intents (general-chat, documentation, software-development, etc.)
- **Model Precedence**: Clear precedence rules for model selection (explicit → intent override → preferred list → global default)
- **Device Precedence**: Clear precedence rules for device selection (request-level → intent → model → global → auto)
- **JSON Configuration**: All settings stored in local JSON, no database required
- **Portable YAML**: Export/import global configuration without workspace-local or conversation data

### Tool Protocol Conformance

Tool-protocol benchmarks record compatibility for the exact installed model and harness. Declared Ollama `tools` capability is evidence of availability, not proof that the model will emit correct calls. Tool-protocol failures (malformed XML, truncated JSON, missing native tool calls) are treated as typed recoverable protocol failures, not generic provider failures.

## Development Guidelines

### Code Quality

- SOLID principles applied pragmatically
- Focused classes and methods with clear names
- Prefer clear code over explanatory comments
- No comments unless explaining non-obvious reasons or constraints
- Avoid `#region` blocks and premature abstractions
- Prefer immutable records for contracts
- Keep I/O at edges
- Zero errors and zero warnings in Release build

### Change Discipline

Before editing:
1. Inspect repository structure and relevant files
2. Review current build and test commands
3. Inspect the production DOM, CSS, browser tests, and applicable UI plan when changing presentation
4. State smallest implementation slice

While editing:
- Preserve existing working behavior
- Make smallest coherent vertical change
- Do not refactor unrelated code
- Do not add future features as scaffolding

After editing:
1. Run formatting if configured
2. Run `dotnet build` in Release configuration
3. Run relevant Playwright E2E tests
4. Respect scenario deadlines and investigate timeouts without weakening assertions
5. Report changed files, commands, results

## Maintainer diagnostics and recovery

The production UI creates and inspects full local recovery archives from
Settings > Advanced. Conversations, summaries, usage, and bounded review facts
are optional; secrets and active runtime authority are always excluded.

The default maintainer diagnostic is read-only and does not invoke a model, GPU,
or cloud provider:

```powershell
.\tools\diagnostics\Run-AgenticRouterDiagnostics.ps1
```

Every terminal Chat/Execute footer keeps its trace ID visible. A
failed turn with a persisted sanitized incident offers one **Investigate error**
action: it submits a hidden Chat request for that exact trace and returns the
analysis without visually filling the composer. Successful turns show the trace
ID but no investigation button; users can copy the ID and ask for analysis in a
later message.

See `tools/diagnostics/README.md` and
`docs/pre-1.0-readiness-checklist.md` for opt-in validation and release gates.

## 📄 License

Agentic Router alpha binary releases are proprietary and provided only for
personal or internal evaluation, testing, and feedback. Redistribution,
commercial use, modification, and derivative works are not permitted. See the
[Agentic Router Alpha Evaluation License](LICENSE.md) for the complete terms.

## 🤝 Contributing

This repository is maintained as evaluation software. Proposed changes must
follow `AGENTS.md`, preserve public and persisted contracts unless explicitly
versioned, and include applicable browser/API evidence.

## 📞 Support

For issues and questions, please refer to `AGENTS.md` for detailed architectural rules and implementation guidelines.
