# Manual browser input and planning continuity — 2026-11-12

## Report and evidence

The user reported inert manual clicks and the terminal reference
`0HNQ0N2J389LQ:00000013` in the visible test instance.

Two independent causes were confirmed:

1. The running Host was an older `page-verification` binary while the page loaded
   the updated viewport UI. Resize requests returned HTTP 404, the old view lacked
   viewport dimensions, and the screen's actual CSS `pointer-events` was `none`.
   The displayed frame remained 1280 x 800 while its panel had different dimensions.
2. The retained Host log for the exact trace ended with
   `InvalidOperationException: Action planning ended without a result or failure.`
   Native Execute processed browser results inside its proposal loop. Successful
   browser actions did not end that planning cycle, so reaching 20 proposals could
   fall through without either a pending filesystem action or a planning failure.

## Correction

Native browser results now end the current planning cycle. Successful browser
actions reset the existing no-progress/planning-failure counters; unsuccessful
actions continue through the existing bounded recovery mechanism. No approval,
workspace, ownership or revision policy was changed.

The known test Host on port 5296 was replaced with the validated binary using the
same data directory. Its browser context was closed and reopened; the AR document
was not reloaded, preserving the user's in-memory conversation with history off.
The browser then reported actual panel-sized frames and accepted pointer input.

Manual verification through the visible AR page used the public D&D Beyond site:
clicking **Reject Non-Essential Cookies** closed the consent overlay. This was a
direct user-style click through the page image, without an LLM or provider call.
The full-page proof is `.artifacts/agent-browser/manual-click-live.png`.

## Validation

- Release solution build: zero warnings/errors.
- Seven focused browser/API E2E passed, including 25 successive navigations plus
  final page verification through both Native tool and structured protocols,
  direct typing/clicks/scrolling, viewport resizing and modal recovery.
- The complete deterministic Agent Browser regression passed 60 cases; four
  opt-in real-model cases were skipped. Whitespace verification and intended-diff
  checks passed. No new real-model inference was needed for the manual click test.
- Receipts: `.artifacts/agent-browser/TestResults/browser-progress-focused.trx`;
  `browser-progress-regression.trx`; runtime marker:
  `.artifacts/agent-browser/page-visible-host.json`.

The older failed turn remains visible as historical evidence. No claim is made
that the original Google/D&D Beyond objective was rerun with a real model.
