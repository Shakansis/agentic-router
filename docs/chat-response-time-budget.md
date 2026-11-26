# Chat response time budget

Approved on 2026-11-12: remove the eight-call Chat tool limit and replace it with
a configurable active-time budget. This applies to Chat, independently of selected
provider and tool kind. Execute retains its existing execution/recovery policy.

- `runtime.chatConclusionAfterSeconds`: 300 by default. The Host emits
  `chat.conclusion-requested`, allows the current call to finish and requests a
  final answer from collected evidence at the next model call, with no Host tools.
- `runtime.chatResponseTimeoutSeconds`: 600 by default. The Host cancels unfinished
  work and emits the typed terminal error `chat-response-deadline`. Already visible
  answer content and activity remain; reasoning is never substituted for an answer.
- Waiting for an explicit approval or user decision pauses the clock. Resuming the
  decision resumes the remaining budget rather than granting a fresh full budget.
- Both values are positive seconds; the total must exceed the conclusion
  threshold. Settings are atomically validated and available in Runtime and memory,
  JSON settings and portable YAML (`chat_conclusion_after_seconds` and
  `chat_response_timeout_seconds`). Existing settings inherit the defaults.

The clock spans the entire Chat request, including routing, model loading, reads,
search and browser actions. Meaningful progress does not reset this deadline.
Inactivity warnings remain a separate mechanism and keep their existing behavior.

There is no portable provider control to end thinking mid-inference and force a
final answer. At the conclusion threshold the current inference may keep running
until it returns or reaches the hard deadline. A new tool call returned after the
threshold receives an explicit rejected result; it is not executed. The following
generation receives a natural completion instruction and no Host tool schemas.
Provider-hosted tools already running within that inference are not independently
interceptable. A model violating finalization retains the existing typed failure.
The existing one-shot empty-response and protocol corrections remain bounded.

There is no replacement tool-count ceiling. File, observation, aggregate context,
approval and trusted-workspace limits still apply. An expired turn is stopped,
not reported as a successful objective; the next user turn remains usable.

Deterministic browser/API coverage exercises twelve useful reads, late tool
rejection and synthesis, local/cloud hard deadlines, continuation after timeout,
approval waiting beyond the configured deadline, settings validation/persistence,
and the existing empty-response finalization cases.

## Validation on 2026-11-12

Release solution build and final API build passed with zero warnings/errors;
whitespace verification and intended-diff checks passed. The broader browser/API
matrix passed 92 cases, with four opt-in real-model browser cases skipped.
After the final deadline/terminal cleanup adjustment, 15 focused cases passed on
the final binary, including local/cloud deadlines, approval waits, OpenAI recovery,
continuity, settings, inactivity warnings and viewport pixel/geometry checks.
Providers were simulated at their external boundaries; no new real-model or
paid-provider acceptance was performed for this change. The running user Host
was not restarted or replaced.

Receipts: `.artifacts/agent-browser/TestResults/chat-time-acceptance.trx` and
`chat-time-final-acceptance.trx`; the viewport screenshot is
`.artifacts/agent-browser/browser-responsive-tall.png`.
