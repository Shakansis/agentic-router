# Agent Browser

The new-conversation button retains its primary action and gains a caret menu:
Agent Browser and Storytelling Editor. Opening the editor selects the existing
`rpg-storytelling` specialist. Opening either tool retains the conversation and
shared composer. Tools start closed; opening a menu alone does not start them.

Agent Browser runs Playwright in the Host using an installed Chromium-compatible
browser. Its auxiliary tab displays the page and navigation controls. The DOM observation
is internal context for the agent, not a visible inspector or field-control form.
Screenshots update after actions or Refresh view. Dynamic pages can
be inspected again once they finish updating. It does not embed remote HTML or relax CORS, CSP or frame restrictions. The UI
communicates only with AR. No browser or model is downloaded automatically.

Each browser window owns an isolated, nonpersistent browser context. AR does not
attach to the user's personal browser/profile. Closing the tool or resetting the
conversation requests context closure. Leaving the page sends a best-effort close
request; Host shutdown closes remaining contexts. An abrupt client crash can leave
a context in memory until the Host stops. Cookies, DOM observations
and screenshots are not saved in Host conversation history or checkpoints.

Browser ownership remains tied to the window identity captured when the context
opened. Editing/rewinding a Chat message rotates the conversation identity without
closing or transferring that browser context. Live `toolWindow.browserOwnerId`
carries the original window identity; older API clients that omit it use
`ChatRequest.browserSessionId`. The Host validates that identity on inspection,
preparation and execution. Approvals still bind to the current Chat identity.

## Host capability

`browser_action` is offered only when a live Agent Browser is attached to the
turn. The Host validates its owner and exact action name. It supports snapshots,
HTTP(S) navigation, back/forward/reload, DOM-reference or viewport clicks, filling,
selecting, key presses, scrolling, page selection and explicit dialog decisions.
`press` accepts a key or text to type into the focused page field; an explicit
key retains precedence for compatibility. Both forms use the same ownership,
revision and approval rules.
DOM references are bound to a snapshot revision and actual element handles;
stale revisions, detached elements and changed element names return actionable
errors, including after an approval wait. Observations include up to eight frames,
60 visible interactive elements and 8,000 characters of page text. Page data is
untrusted input. Input values are omitted from DOM observations; fill text is
excluded from retained activity metadata.

The user authorized browser interactions in both Chat and Execute using the
current Ask/Auto policy. Inspection, navigation and viewport scrolling are reads;
clicks, fill, select, keys and accepting dialogs use the common approval service.
Direct user interaction in the browser pane is already an explicit user action.
Click a page field and type directly; text/composition input and key commands
are serialized so an in-flight request does not discard keystrokes. Escape sends
the page its Escape key and returns local focus to the address bar. Manual wheel
events are coalesced. Manual navigation, typing and scrolling do not create Chat
activity entries or appear as actions performed by the agent. Errors and page
transfer notices remain visible.
The model cannot claim a business result from a dispatched click: it receives
the resulting observation. Fill/select additionally verify the resulting value.

The same Host implementation serves Native, external harness bridges and
supervised workers. Browser actions do not pass through filesystem validators
or obtain filesystem authority. File uploads and browser downloads are not file
capabilities in this increment; requested transfers are reported as unavailable.
Existing explicit Host download tools retain their own workspace/approval rules.
There is no arbitrary JavaScript-evaluation capability.

Cancellation closes a browser context if necessary to stop its pending operation;
already delivered remote effects cannot be undone. Inspection has a bounded
timeout; an unresponsive context is closed. The UI detects an unavailable context
after a turn and exposes reopening, clearing its stale screenshot and pending
input. Selecting Agent Browser from the caret also checks an already open tab
against the Host and opens a fresh context when the old one is unavailable.
Closing and immediately reopening waits for the earlier close request. Reopening
does not replay pending interactions or recover cookies from a closed context.
If only the selected page closed, the Host selects another remaining page in the
same context instead of discarding the other pages and their session state.
Browser failures are typed, preserve their logged cause, and return to the active
specialist for recovery within the existing turn budget. An unchanged deterministic
failure is not evidence of a successful action.

An invalid native tool protocol on the first Chat inference receives one bounded
Host format correction, with the same model, tools and Ask/Auto policy. A repeated
protocol failure uses the existing text-only Chat fallback and reports that
transition. Its final prompt receives Host facts that both calls were rejected,
tools are unavailable, and the requested interaction was not performed; it must
explain that limitation without promising another action or inventing results.
Other provider failures retain their existing handling. Execute uses
its existing native protocol correction and recovery budget. A format failure is
not evidence that a browser action ran.

Agent Browser supplies the interaction context; all assistant observations,
explanations, commentary and answers remain in Chat, in direct and supervised
turns and with every Host bridge. A model destination declaration for
`agent-browser` resolves to Chat. The browser has no assistant response area.
Storytelling Editor retains its document/proposal behavior.

Meaningful agent actions and approvals remain in Chat. Routine agent scrolling
and snapshots retain Host/technical evidence without separate visible action
cards. Raw DOM and field values are not dumped into the conversation. Queued
messages retain their captured interaction context. Browser activity summaries
are bounded and omit page bodies and filled text. Chat summaries count browser
actions and typed browser failures separately from workspace reads and searches.

Learning from a browsing session and authoring skills from that learning are
subsequent work, not implemented by this presentation change. See the
[Chat/browser experience validation](validation/agent-browser-chat-experience.md).

The browser increment is separate from the published `v0.17.0_alpha` packages.
See [validation evidence](validation/agent-browser.md) for its acceptance scope.
See [session lifecycle validation](validation/agent-browser-session-lifecycle.md)
for ownership across rollback and unavailable-context recovery.

Playwright references: [Page](https://playwright.dev/dotnet/docs/api/class-page),
[isolated contexts](https://playwright.dev/dotnet/docs/api/class-browsercontext).
