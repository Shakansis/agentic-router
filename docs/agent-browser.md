# Agent Browser

The new-conversation button retains its primary action and gains a caret menu:
Agent Browser and Storytelling Editor. Opening the editor selects the existing
`rpg-storytelling` specialist. Opening either tool retains the conversation and
shared composer. Tools start closed; opening a menu alone does not start them.

Agent Browser runs Playwright in the Host using an installed Chromium-compatible
browser. Its auxiliary tab displays Host screenshots and a bounded DOM inspector;
screenshots update after actions or an explicit DOM inspection. Dynamic pages can
be inspected again once they finish updating. It does not embed remote HTML or relax CORS, CSP or frame restrictions. The UI
communicates only with AR. No browser or model is downloaded automatically.

Each browser window owns an isolated, nonpersistent browser context. AR does not
attach to the user's personal browser/profile. Closing the tool or resetting the
conversation requests context closure. Leaving the page sends a best-effort close
request; Host shutdown closes remaining contexts. An abrupt client crash can leave
a context in memory until the Host stops. Cookies, DOM observations
and screenshots are not saved in Host conversation history or checkpoints.

## Host capability

`browser_action` is offered only when a live Agent Browser is attached to the
turn. The Host validates its owner and exact action name. It supports snapshots,
HTTP(S) navigation, back/forward/reload, DOM-reference or viewport clicks, filling,
selecting, key presses, scrolling, page selection and explicit dialog decisions.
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
after a turn and exposes reopening. The user can reopen the tool.
Browser failures are typed, preserve their logged cause, and return to the active
specialist for recovery within the existing turn budget. An unchanged deterministic
failure is not evidence of a successful action.

The active tool is the initial output target. The selected specialist can declare
`chat` through `set_response_target` when the request calls for another output.
The Host records actions and target decisions in Chat; tool responses appear in
the active tool. Queued messages retain their captured destination/session.
Browser activity summaries are bounded and omit page bodies and filled text.
Chat summaries count browser actions and typed browser failures separately from
workspace reads and web searches.

The browser increment is separate from the published `v0.17.0_alpha` packages.
See [validation evidence](validation/agent-browser.md) for its acceptance scope.

Playwright references: [Page](https://playwright.dev/dotnet/docs/api/class-page),
[isolated contexts](https://playwright.dev/dotnet/docs/api/class-browsercontext).
