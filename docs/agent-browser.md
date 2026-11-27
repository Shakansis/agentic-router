# Agent Browser

The new-conversation button retains its primary action and gains a caret menu:
Agent Browser and Storytelling Editor. Opening the editor selects the existing
`rpg-storytelling` specialist. Opening either tool retains the conversation and
shared composer. Tools start closed; opening a menu alone does not start them.

Agent Browser runs Playwright in the Host using an installed Chromium-compatible
browser. Its auxiliary tab displays the page and navigation controls. The DOM observation
is internal context for the agent, not a visible inspector or field-control form.
The visible page uses a live Chromium screencast over a Host-owned WebSocket.
HTTP/1.1 GET upgrade and HTTP/2 extended CONNECT enforce the same origin and
window ownership checks. Animations and loading progress update without another agent command or DOM
snapshot. The stream stops while the browser tool or the AR document is hidden,
and resumes when visible. It does not embed remote HTML or relax CORS, CSP or frame restrictions. The UI
communicates only with AR. No browser or model is downloaded automatically.

The page viewport follows the available tool-pane width and height, including
split-divider, composer and window resizing. The Host changes the actual Chromium
viewport; it does not stretch a fixed 1280 x 800 image. Resize notifications are
coalesced and serialized with manual inputs. Mouse coordinates and the agent
pointer use the current viewport dimensions. The display streams viewport-sized
frames in memory, without adding screenshot files or a frame backlog. A resize
refreshes the DOM observation and revision, so existing stale-action recovery
continues to protect interactions. The owner-checked `/viewport` endpoint accepts
dimensions from 1 to 4096 pixels per axis to bound frame memory; it grants no new
agent action or arbitrary evaluation capability.
Static pages receive a fresh display connection after resize, including a priming
frame at the new dimensions. E2E coverage checks real page pixels as well as pane
geometry, window/divider resizing, coordinate input and ownership rejection.
See the [2026-11-12 validation](chat-response-time-budget.md#validation-on-2026-11-12)
for this increment's build and browser/API evidence.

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
With a background browser, the composer carries its ID, owner and observed
revision in `ChatRequest.backgroundBrowser` across rewinds, independently of the selected tab.

## Host capability

`browser_action` is available to browser-capable Chat and Execute tool routes
with a window identity, even with the panel closed. The first browser call
opens or reuses the owner's isolated context. A first navigation can use the
revision just observed by the Host. Subsequent interactions use the returned
revision. Opening the panel manually displays the same page. The specialist
can use the read-only `show` action to request that the live client present
it. Ordinary searches and page reads do not open the panel. Hide stops the
display stream and retains the page for the specialist or later inspection.
Close ends the browser context.

When a Chat answer explicitly denies browser access, or reports insufficient
evidence after a search returned sources, the Host can remind the specialist
of its unused browser once. The English and Portuguese checks apply before
publishing the answer and respect the turn budget. Activity records
`chat.browser-capability-corrected`. A repeated false capability denial
produces `browser-capability-unused`. A real browser failure is returned
through the ordinary tool and recovery path.

The Host validates the browser owner and exact action name. It supports snapshots,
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

An active HTML modal scopes the observation to its text and controls. Inert
background controls and frames outside that modal are excluded. HTML dialogs
remain part of the page image; JavaScript alert/confirm/prompt dialogs retain
their existing explicit Host controls.

The user authorized browser interactions in both Chat and Execute using the
current Ask/Auto policy. Inspection, navigation and viewport scrolling are reads;
clicks, fill, select, keys and accepting dialogs use the common approval service.
Direct user interaction in the browser pane is already an explicit user action.
After each Native Execute browser result, the Host closes that planning cycle.
A successful page action/observation records progress before asking the specialist
for the next action. Useful browsing therefore does not exhaust a counter intended
for planning proposals. Unsuccessful actions still consume the existing bounded
no-progress/recovery budget; Ask/Auto and browser ownership/revision checks remain.
Click a page field and type directly; text/composition input and key commands
are serialized so an in-flight request does not discard keystrokes. Escape sends
the page its Escape key and returns local focus to the address bar. Manual wheel
events are coalesced. Manual navigation, typing and scrolling do not create Chat
activity entries or appear as actions performed by the agent. Errors and page
transfer notices remain visible.
The model cannot claim a business result from a dispatched click: it receives
the resulting observation. Fill/select additionally verify the resulting value.

Before claiming a page result, the specialist uses `browser_action` with action
`verify` and `expectText` and/or `expectUrl`. The Host takes
a fresh observation and checks an ordinal text substring in its bounded DOM
observation (up to 8,000 characters), and an exact normalized HTTP(S) URL match.
Both supplied conditions must pass. This read-only check follows the same owner
and URL boundaries as other browser actions and needs no mutation approval.
Like `snapshot`, it inspects the current page without requiring an earlier
revision or DOM reference. Interaction commands retain their revision guards.
It grants no arbitrary evaluation capability. A passing assertion proves those
page conditions at that observation, not every possible business outcome.

An unsuccessful assertion returns `browser-verification-failed` and one fresh
recovery observation to the same specialist. No mutation is replayed. The
specialist can inspect and correct the interaction or expectation within the
existing budget. A failed final check cannot become a verified completion.
Subsequent browser operations invalidate the earlier turn's assertion. Review
retains only state, observation revision and check kinds, not expected values,
URLs or DOM content. The browser pane remains a normal browsing surface;
verification evidence and responses stay in Chat/review.

Browser-only turns use page evidence independently of workspace validation,
even if a workspace profile exists. They do not run that profile or show
workspace-validation warnings by default. Without an assertion, completion
reports page observation without claiming a verified result. Actual workspace
actions or an explicit request to run project tests/build/validation retain
workspace completion rules; a passing page assertion cannot satisfy them.

For workspace work, an absent validation profile is neutral unless workspace
validation was explicitly requested or attempted. Merely saying "test the
fields", mentioning the absence of a profile, or a model adding a validation
step to its plan does not create that request. No-profile turns omit the
routine `Validation: not-run` footer. Configured validation, actual validation
failures and explicitly requested but unavailable validation remain visible.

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

A stale snapshot/reference or action timeout triggers one bounded, read-only
Host observation before returning the tool failure to the specialist. The tool
result contains that fresh revision and guidance to resolve covering dialogs,
check possible effects and choose an available interaction. The Host does not
retry the mutation. An action timeout has an unknown effect, rather than a claim
that nothing happened. This guidance uses the common Host browser path; Ask/Auto
and the existing agent turn budgets remain authoritative.

The display uses fixed internal Chromium screencast commands, allowing rendered
fallback fonts while external fonts are still loading. Frames are JPEG bytes in
memory, not files or a recording. Host and client each retain at most one pending
frame and discard superseded frames, rather than accumulate a playback backlog.
The UI decodes the next image before replacing the previous one. Stream failures appear as
actionable errors in Chat and the browser status, instead of a broken-image
strip. A retained older image cannot receive clicks after a stream failure or
while reconnecting. Closing/reopening cancels pending image delivery and releases
the old image. The WebSocket requires the existing browser owner and same origin;
it delivers display state only. Actions retain their validated HTTP tool path.
This mechanism grants no model access to arbitrary CDP commands. The existing
single-screenshot endpoint remains available for inspection.

An overlaid Agent cursor moves to the Host-observed target of an approved agent
click and highlights the attempt. It is display feedback, not evidence that the
click's intended effect occurred. Manual clicks retain the user's normal cursor.
There is no autonomous mouse-movement/hover tool in this increment. Live display
removes the per-action screenshot fetch; model inference and action/DOM inspection
still contribute to agent latency. The stream is a bounded JPEG screencast,
not an audio/video session or WebRTC connection.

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
Host guidance for modal/timeout recovery is covered in the
[modal and visual recovery validation](validation/agent-browser-modal-and-visual-recovery.md).

The browser increment is separate from the published `v0.17.0_alpha` packages.
See [validation evidence](validation/agent-browser.md) for its acceptance scope.
See [session lifecycle validation](validation/agent-browser-session-lifecycle.md)
for ownership across rollback and unavailable-context recovery.

Playwright references: [Page](https://playwright.dev/dotnet/docs/api/class-page),
[isolated contexts](https://playwright.dev/dotnet/docs/api/class-browsercontext).
