# Browser page and Chat experience — 2026-11-11

This change applies the user's correction to the initial Agent Browser increment:
conversation text belongs in Chat; the auxiliary pane is for browsing the page.
It supersedes the browser response destination/presentation in the earlier
[validation](agent-browser.md), which remains historical evidence for `b521e18`.

## Behavior

- All browser observations intended for the user, commentary and answers stream
  into Chat. The live browser remains the turn's interaction context. This holds
  for Native tool calling, structured guidance, external Host bridges and
  supervised results. A model's `agent-browser` response destination is resolved
  to Chat by the Host; the page has no assistant response box.
- The visible DOM inspector and field/reference/value/Fill/Select/Enter controls
  are removed. Bounded DOM observations remain internal to the Host/agent.
- Direct user navigation, clicks, typing and scrolling do not post action notices
  in Chat and are not attributed to the agent. Routine agent scrolling and
  snapshots have technical/Host evidence without individual visible action cards.
  Meaningful agent actions, failures and approval controls remain available.
- A page field accepts text directly after clicking it. Input/composition text is
  batched and pending text can be coalesced; key/navigation commands stay ordered.
  Wheel events are coalesced without waiting for the whole gesture to finish.
  In-flight requests do not simply discard incoming user input. Escape returns
  focus to the address bar. Finishing a Chat turn preserves focus in the browser.
- `browser_action` keeps the same canonical identifier and approval rules. `press`
  can type text when a key is absent; an explicit key preserves its prior behavior.
  Host ownership, snapshot validation, stale-handle checks and Ask/Auto remain
  authoritative. Typed values are excluded from retained activity metadata.

Storytelling Editor retains its document/proposal destination and explicit Apply
workflow. Learning from a browsing session and creating skills remain subsequent
work. The current display is still the Host browser projected into the pane,
not a native embedded browser engine; its existing file-transfer and viewport
limitations are unchanged.

## Validation

Release solution build passed with zero warnings/errors. Changed C# whitespace,
JavaScript syntax and intended-diff checks passed.

The deterministic regression passed **99/99**, no skips, in 3.78 minutes:
25 Browser, 15 tool workspace, 52 Storytelling Editor, three Chat presentation,
three sticky execution status and one closed canonical tool registry scenarios.
It exercises the real browser and running API; providers and external harnesses
are faked only at their external boundaries.

New coverage checks that technical controls are absent, direct Unicode typing
and Backspace/Enter affect the real remote page in order, a burst of 20 manual
wheel events leaves Chat empty, routine agent scrolling produces no visible work
cards, and both default/explicit browser destinations deliver answers to Chat.
Existing coverage still checks Chat/Execute Ask approvals and stale snapshots,
external Host bridges, supervision, cancellation and editor behavior.

The authorized local Ollama acceptance passed **1/1** with
`qwen3.8:27b-q4_K_M` in about 1.41 minutes. The real model clicked the fixture once;
the page independently recorded one effect and Counter: 1. Its answer and action
were visible in Chat and no assistant response surface existed in the browser.
A malformed call was rejected before a corrected call succeeded. No paid model
was invoked. Captures of the real-model and manual interaction runs were inspected.

After the final toolbar/keyboard presentation adjustments, the focused Browser
rerun passed **25/25**, no skips, in 1.46 minutes. A final composer-hint wording
correction was syntax checked; it changes no interaction or routing behavior.

## Commands and artifacts

```powershell
dotnet build AgenticRouter.slnx -c Release --no-restore -m:1 -nr:false -p:BaseOutputPath=bin/agent-browser/
dotnet format whitespace . --folder --verify-no-changes --include <changed C# files>
node --check AgenticRouter.Api/wwwroot/agent-browser.js
node --check AgenticRouter.Api/wwwroot/tool-workspace.js
node --check AgenticRouter.Api/wwwroot/conversation.js
git diff --check
```

The same isolated runner/environment setup described in the earlier validation
was used. Full regression selects Browser, ToolWorkspace, ChatPresentation,
StoryEditor, ToolAliasRegistryIsClosedCompleteAndCollisionFree and
ExecutionStatusSticksWhileRunningAndClosesWithOneStaticCopy. Focused rerun selects
`AgenticRouter.EndToEndTests.AgentBrowserEndToEndTests`. Real acceptance selects
`RealAgentBrowserEndToEndTests` with explicit `AR_TOOL_REAL_*` variables.

Local ignored evidence:

- `.artifacts/agent-browser/cleanup-build.log`
- `.artifacts/agent-browser/cleanup-format-verify.log`
- `.artifacts/agent-browser/TestResults/browser-chat-cleanup.trx`
- `.artifacts/agent-browser/TestResults/browser-chat-final.trx`
- `.artifacts/agent-browser/TestResults/real-chat-cleanup.trx`
- `.artifacts/agent-browser/browser-clean-direct-interaction.png`
- `.artifacts/agent-browser/real-chat-cleanup/agent-browser-real-model.png`

No full-repository suite, Linux browser session, paid-provider acceptance or
installed real external CLI browser run was executed for this correction.
The user's running instance, browser session, application data and services were
preserved. The Host process must be restarted to load updated server code; this
change does not publish another release or deploy a replacement instance.
