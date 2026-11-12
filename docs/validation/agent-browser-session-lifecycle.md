# Agent Browser ownership and reopening — 2026-11-11

The reported reference `0HNQ0C9EDT8C0:000001F3` failed with
`browser-session-unavailable` while the Host read the attached browser context,
before routing or model inference. The persisted incident alone cannot distinguish
a closed context from an ownership mismatch and does not prove a rollback caused
that particular incident.

Source inspection found a reproducible ownership mismatch: editing a Chat message
rewinds history and returns a new `browserSessionId`, while the live browser tab
retains its original owner. Manual browser interactions used the original owner;
Chat inspection and agent actions used the new conversation identity. Selecting
Agent Browser from the menu also trusted a cached view without checking the Host.

## Correction

- Capture the browser's original owner in the live tool context. The common Host
  inspection/action path validates that owner, while approval requests remain
  associated with the current Chat identity. Native, structured, external bridges
  and supervised turns share this behavior. Legacy API clients retain the existing
  request-identity fallback; a supplied invalid owner is rejected.
- Revalidate an already open tab when the user selects Agent Browser from the
  caret. An unavailable context can be explicitly reopened. A failed turn clears
  the matching stale screenshot and pending input, exposing the reopen control.
- Await the previous close request before opening again. The Host detects a dead
  context instead of returning its cached view. If the selected page closed but
  another page survives, select that remaining page in the same context.

No action is automatically replayed, ownership transferred, approval policy changed
or closed browser state restored. Conversation text remains in Chat. The user's
running instance and application data were preserved; loading the server correction
requires a new Host build/restart. This change does not publish a release.

## Validation

Release solution build passed with zero warnings/errors. Changed C# whitespace,
JavaScript syntax and intended-diff checks passed.

The targeted regression passed **51/51**, no skips, in 1.75 minutes: 32 Browser,
15 tool-workspace, three Chat-presentation and one history-rewind cases.

The targeted regression exercises the real browser and running API, with provider
and harness fakes only at their external boundaries. Coverage includes rollback
with the same live browser in Chat, native Execute and structured Execute, Ask
approval after identity rotation, external bridge and supervised ownership,
foreign-owner rejection before inference, unavailable-context reopening and
immediate close/reopen. Shared-composer, Chat presentation and history-rewind
regression coverage is included.

No real-model inference or paid-provider validation was run for this correction.
The full repository suite, Linux browser session and installed external CLI
acceptance were not rerun.

## Commands and local evidence

```powershell
dotnet build AgenticRouter.slnx -c Release --no-restore -m:1 -nr:false -p:BaseOutputPath=bin/agent-browser/
dotnet format whitespace . --folder --verify-no-changes --include <changed C# files>
node --check AgenticRouter.Api/wwwroot/agent-browser.js
node --check AgenticRouter.Api/wwwroot/tool-workspace.js
node --check AgenticRouter.Api/wwwroot/conversation-stream.js
git diff --check
```

The isolated runner described in the earlier [acceptance](agent-browser.md) selects
`AgentBrowserEndToEndTests`, `ToolWorkspaceEndToEndTests`,
`ChatPresentationEndToEndTests`, and
`ChatEditRewindsImmediatelyWithoutProviderCallAndRemainsRewoundAfterReload`.

Ignored local evidence:

- `.artifacts/agent-browser/session-build.log`
- `.artifacts/agent-browser/session-format-verify.log`
- `.artifacts/agent-browser/browser-session-recovery.log`
- `.artifacts/agent-browser/TestResults/browser-session-recovery.trx`
