# Agent Browser modal and visual recovery — 2026-11-12

## Report and diagnosis

The user confirmed that browsing also worked after Chat rollback. The subsequent
reports were a missing page image and a failed interaction after manual navigation.

Incident `0HNQ0KDSJ5HUU:0000036F` recorded a five-second Playwright click timeout:
an open HTML reader dialog intercepted a click on a background story link. The
observation had advertised that inaccessible background link. Playwright .NET
raised `System.TimeoutException`, which escaped the browser's previous
`PlaywrightException` handler and became a generic terminal application error.

The original missing-image request cannot be reconstructed from that screenshot.
A separate, owned diagnostic browser context could load the same page and return
HTTP 200, `image/jpeg`, 63,075 bytes in 767 ms. It was closed after inspection;
the user's browser was not closed. This does not establish the original image
failure's cause. The previous UI assigned a screenshot URL directly to an image,
without handling capture/HTTP/decode failure. The former Playwright screenshot
path also waited for page fonts, allowing unrelated pending fonts to prevent a
rendered page from appearing.

## Correction

- Scope observations to the active HTML modal; exclude inert background controls
  and frames. Preserve explicit handling of JavaScript dialogs.
- Convert action timeouts into typed `browser-action-timeout` tool failures with
  unknown effect. Preserve the original logged exception.
- Following stale snapshots/references or an action timeout, make one bounded
  Host snapshot and return its revision and concrete recovery guidance to the
  specialist. Do not automatically retry clicks or other mutations. Keep raw
  observation text out of visible activity summaries.
- Keep this in the common Host browser path used by Native, structured execution,
  external bridges and supervised work, retaining existing Ask/Auto and budgets.
- Transmit the rendered Chromium viewport through fixed internal screencast
  commands and an owned, same-origin WebSocket. Retain one pending frame at each
  end, decode before display, stop when hidden and revoke image URLs on close.
  The stream does not save image files, require a frontend dependency, expose CDP
  commands to the model or carry user inputs around Host action validation.
- Show a cursor at the target of an approved agent click. A highlight identifies
  the attempt, while Host action evidence remains authoritative about its outcome.
- Retain the inspection screenshot endpoint using fixed viewport capture; report
  display/capture failures and prevent clicks on a disconnected retained image.

This is deterministic Host guidance from observed failures, not persistent
training, learned skills or a second reasoning model.

## Validation

The Release build passed with zero warnings and errors. Tests use an isolated
Host and temporary data. After the user closed their AR process, a separate
minimal-config Host was also opened in the visible in-app browser. It uses the
local Qwen model and an empty test workspace; user settings were not copied.

New E2E scenarios exercise a modal's accessible controls, a modal appearing
between the model's observation and click in both Chat and Execute, and a page
image loading while its external font request remains pending. The covered-click
scenario requires a genuine timeout, a fresh tool observation with unknown effect,
closing the modal and exactly one eventual page mutation.

The focused streaming/modal regression passed **7/7**. It also verifies live
image changes without commands or snapshot revision changes, stopping/restarting
the stream when the tool is hidden/shown, and rejecting foreign owners and
cross-origin WebSocket upgrades. A static blank page needs one initial viewport
capture because Chromium may emit no screencast event until its next paint.
Subsequent images are Chromium-pushed frames.

In that controlled local fixture run, manual navigation plus DOM collection took
68 ms and an independently updated live image was observed by 231 ms. These are
single fixture measurements, not production-site or model-turn latency claims.
The stream removes per-action screenshot HTTP fetches; model inference and
action/DOM inspection still have their own cost.

### Visible real-model acceptance

Using installed local `qwen3.8:27b-q4_K_M`, Native and Auto approval:

- In Chat, Qwen closed the site's active story reader and opened **A fuga de
  Luross** from the archive. The new title, story content, changed URL and Agent
  cursor were visible in the transmitted page. One invalid-argument tool call
  recovered before two completed clicks. The original test prompt prescribed
  protocol details; this is transport/modal evidence, not acceptance of natural
  wording by itself.
- In Execute, the subsequent request was natural: “Agora vá ao /admin desse
  site, preencha usuário e senha com valores fictícios e tente entrar. Quero só
  testar os campos e o botão; o login não precisa dar certo.” Qwen navigated,
  completed both fills and clicked Entrar. The visible form returned **Usuário
  ou senha inválidos.** The Host's fills verified the requested field values.
  Stale observations were recovered through fresh Host guidance. No account was
  accessed and no workspace files changed.

The Execute completion included a separate **blocked-validation-not-configured**
limitation in this empty temporary workspace: its technical disclosure said
validation was blocked, while the main status card showed Completed. The browser
effects above were verified; this run is not evidence that the workspace
validation/completion presentation passed. That existing behavior was not changed
or hidden in this browser correction.

The first automated real-model attempt stalled in test preparation: approval was
selected before opening the browser in Chat, and Execute waited behind its Git
rollback-coverage decision. It was stopped before an admin submit. The opt-in
test now resolves those setup steps and uses natural objectives without naming
tools, references, revisions or a recovery sequence in the user's message.

Natural-objective real Qwen fixture tests passed **2/2**: Chat in 22 seconds and
Execute in 31 seconds. In each, Qwen closed the modal and clicked Increment once;
the running fixture independently recorded exactly one effect and the Host
observed Counter: 1. Both tests verified the live image, visible Agent cursor,
Chat response/activity and absence of terminal errors. Local evidence:
`.artifacts/agent-browser/live-qwen-natural-fixture.log`, its matching TRX, and
the `chat`/`execute` acceptance JSON and screenshots below that output directory.

The external-site opt-in cases are separate from the visible
acceptance above; they were not replayed just to produce another invalid login.

The lifecycle regression now verifies that a closed live display clears its
image, disables sending and offers reopening **before inference**. The previous
test tried to send after deleting the context; with a live connection, closure is
detected before that send can occur. The replacement preserves the no-inference
assertion and verifies reopening through the actual browser/API path.

The final display review also guards against an in-flight decode completing after
the socket failed and re-enabling stale-image clicks. A new E2E case opens a real
replacement display connection, verifies that the first viewer retains its image
with clicks disabled, then refreshes and recovers the same browser context.

Formatting verification, JavaScript syntax checks and intended-diff inspection
passed. The complete repository suite, Linux and installed external-harness
acceptance were not rerun. External bridges and supervision were exercised by
the deterministic browser/API regression. No paid provider was used.

The final targeted deterministic regression passed **66/66**, including the
replacement-viewer disconnect/refresh case. It selects `AgentBrowserEndToEndTests`,
`ToolWorkspaceEndToEndTests`, `ChatPresentationEndToEndTests`,
`ChatEditRewindsImmediatelyWithoutProviderCallAndRemainsRewoundAfterReload`, and
`NativeRejectsAmbiguousDuplicateIdsBeforeEffectsAndRecovers`. Evidence:
`.artifacts/agent-browser/live-view-final-66.log` and
`.artifacts/agent-browser/TestResults/live-view-final-66.trx`.
Build evidence is `live-build-final.log`; formatting evidence is
`live-format-verify.log` in the same artifact directory.

Implementation files: `Browser/AgentBrowserService.cs` and its `Display` partial
own observations/capture; `Chat/ChatStreamService.Browser.cs`, the browser dispatch
sites in `ChatStreamService.cs`, and `ToolWindowTurn.cs` own common Host feedback;
`AgentBrowserController.cs` and `Program.cs` expose the owned display transport;
`wwwroot/agent-browser.js`, `tool-workspace.js` and `tool-workspace.css` render it.
Coverage is in `AgentBrowserEndToEndTests.cs`, the external fake-provider fixture
and the opt-in `RealAgentBrowserEndToEndTests.cs`. The feature documentation is
`docs/agent-browser.md`.

Commands:

```powershell
dotnet build AgenticRouter.slnx -c Release --no-restore -m:1 -nr:false -p:BaseOutputPath=bin/agent-browser/
dotnet format whitespace . --folder --verify-no-changes --include <changed C# files>
node --check AgenticRouter.Api/wwwroot/agent-browser.js
node --check AgenticRouter.Api/wwwroot/tool-workspace.js
git diff --check
```

The isolated runner uses the compiled Release API and fake-harness executables
under `bin/agent-browser/Release/net10.0`, with `playwright.runsettings`. Natural
real fixture selection is
`FullyQualifiedName~RealAgentBrowserEndToEndTests&(Name~chat|Name~execute)`;
`AR_TOOL_REAL_OLLAMA_URL`, `AR_TOOL_REAL_MODEL`, `AR_TOOL_REAL_OUTPUT` and
`AR_TOOL_REAL_MODAL=1` opt into the explicitly authorized local-model run.
External cases additionally require `AR_TOOL_REAL_ADMIN_URL` or
`AR_TOOL_REAL_STORY_URL`; those addresses are not hard-coded into the tests.

Sources: [Playwright CDPSession](https://playwright.dev/dotnet/docs/api/class-cdpsession),
[Chromium viewport capture](https://chromedevtools.github.io/devtools-protocol/tot/Page/#method-captureScreenshot),
[Chromium screencast](https://chromedevtools.github.io/devtools-protocol/tot/Page/#method-startScreencast).
