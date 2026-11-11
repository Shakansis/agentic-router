# Agent Browser validation — 2026-11-11

The published [0.17.0 release](release-0.17.0-alpha.md) was closed and pushed
before this increment. Browser work starts from clean source `3bdf8c2` on
`codex/agent-browser`; it is not part of the published 0.17.0 packages.

## Results

Release solution build: **zero warnings and errors**. Changed C# files pass
folder-mode whitespace verification. JavaScript syntax checks and `git diff
--check` pass. The intended diff was inspected, including Host authority,
transient browser payloads and exact canonical tool registration.

The final deterministic selection passed **96/96**, no skips, in 2.40 minutes:

| E2E group | Passed |
| --- | ---: |
| Agent Browser | 22 |
| Shared tool workspace | 15 |
| Storytelling Editor | 52 |
| Chat presentation | 3 |
| Live/sticky execution status | 3 |
| Closed canonical tool registry | 1 |

The tests run Edge headless against the actual API. Only external provider and
harness boundaries are faked. Browser fixtures are real HTTP pages, including a
cross-origin frame and a top-level page that denies iframe embedding using CSP
and X-Frame-Options.

Browser coverage includes the caret menu and specialist selection, tools closed
by default, two open tool tabs, retained drafts, shared composer and mobile
layout; screenshot mouse coordinates; DOM refs, cross-origin frames, fill/select
value verification, keyboard submission and navigation; ownership and rejection
before inference; stale snapshots and detached elements after approval; Ask/Auto
in Chat and Execute; Native tool calling and structured guidance; Host bridges
for Codex, Claude Code, OpenCode and Qwen Code; explicit Chat output after browser
updates; supervised context/output continuity; explicit remote dialog decisions;
and cancellation that closes a pending browser operation and permits reopening.
The suite also verifies that raw browser payloads do not enter Chat history.

Opt-in acceptance with **local Ollama `qwen3.8:27b-q4_K_M` passed 1/1**, twice
(about 1.26 minutes per run). The real model used the shared composer and Host
browser to click Increment. The page independently recorded exactly one remote
effect, the observation showed Counter: 1, the assistant response appeared in the
tool and Chat retained the action/delivery evidence. The first run also visibly
recovered from rejected malformed arguments before executing a valid call.
No paid-provider inference was used.

Earlier failing development runs are retained, not counted as passing: fixtures
initially skipped Native schema discovery and used an unregistered Codex tool
name; regression exposed a missing browser grant in the Native planner and a
removed editor destination grant; narrow Chat status could cover approval
buttons. These were corrected without weakening assertions. The final run uses
named layout containers to keep narrow-header styling independent of the
conversation-wide tool-pane breakpoint. Summary assertions inspect the actual
persisted timeline contract rather than an absent top-level history field.

## Reproduction and local artifacts

```powershell
dotnet build AgenticRouter.slnx -c Release --no-restore -m:1 -nr:false -p:BaseOutputPath=bin/agent-browser/
dotnet format whitespace . --folder --verify-no-changes --include <changed C# files>
node --check AgenticRouter.Api/wwwroot/agent-browser.js
node --check AgenticRouter.Api/wwwroot/tool-workspace.js
node --check AgenticRouter.Api/wwwroot/story-editor.js
node --check AgenticRouter.Api/wwwroot/conversation.js
node --check AgenticRouter.Api/wwwroot/conversation-stream.js
git diff --check
```

The local runner `.artifacts/agent-browser/validate.ps1` points
`AGENTIC_ROUTER_REPOSITORY_ROOT`, `AGENTIC_ROUTER_E2E_API_PATH` and all five
`AGENTIC_ROUTER_E2E_FAKE_*_PATH` variables at the matching isolated build.
It runs the compiled test DLL using `playwright.runsettings` with three
class-level workers. Final filter:

```text
FullyQualifiedName~AgenticRouter.EndToEndTests.AgentBrowserEndToEndTests|FullyQualifiedName~AgenticRouter.EndToEndTests.ToolWorkspaceEndToEndTests|FullyQualifiedName~ChatPresentationEndToEndTests|FullyQualifiedName~AgenticRouter.EndToEndTests.StoryEditorEndToEndTests|FullyQualifiedName~ToolAliasRegistryIsClosedCompleteAndCollisionFree|FullyQualifiedName~ExecutionStatusSticksWhileRunningAndClosesWithOneStaticCopy
```

Real acceptance additionally requires explicit authorization and
`AR_TOOL_REAL_OLLAMA_URL`, `AR_TOOL_REAL_MODEL`, `AR_TOOL_REAL_OUTPUT`, selecting
`RealAgentBrowserEndToEndTests`. Its API settings and workspace are isolated test
data; it does not replace the user's application settings or service.

Local evidence is ignored by Git:

- `.artifacts/agent-browser-build.log`
- `.artifacts/agent-browser/format-final.log`
- `.artifacts/agent-browser/TestResults/browser-accepted.trx`
- `.artifacts/agent-browser/TestResults/real-browser-final.trx`
- `.artifacts/agent-browser/browser-desktop.png`
- `.artifacts/agent-browser/real-model-final/agent-browser-real-model.png`
- `.artifacts/agent-browser/real-model-final/browser-acceptance.json`

## Boundaries

This is a screenshot/DOM tool, not embedded remote HTML or a continuous video
stream. Dynamic pages can require another snapshot. Browser file uploads,
browser-managed downloads, arbitrary evaluation and personal browser profiles
are not capabilities of this increment. Existing Host file/download tools keep
their own authority and approval rules. A dispatched click alone is not proof
that the user's business objective succeeded.

The browser increment was tested on Windows/Edge. Linux browser launch, arbitrary
public-site/login compatibility, paid-provider browser flows and installed real
external CLIs against this new browser capability were not exercised. External
browser bridge coverage here uses protocol fixtures; installed-CLI acceptance
for the previous release is separate historical evidence. The full repository
suite was not rerun for this browser increment.

The running user application, data and services were preserved. No second release,
Browser deployment or Browser branch push is part of this validation.
