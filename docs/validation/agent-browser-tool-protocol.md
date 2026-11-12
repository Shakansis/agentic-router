# Browser tool protocol recovery — 2026-11-12

Reference `0HNQ0CR7HIT4G:000000E7` reached the local `muse-glimmer:30b`
Chat tool path and failed with Ollama's response error:
`parse Glimmer call to browser_action: malformed ATEM parameter` (HTTP 200).
No browser action was recorded. The classifier recognized tool-protocol failures
for planning/conformance stages, but not Chat, and did not recognize this ATEM
parameter error. The result became a generic terminal provider failure.

The user explicitly approved one format correction in Chat before the existing
text fallback. The same selected model receives the existing Host correction
packet, with unchanged tool availability and approval policy. This applies to the
first tool inference; another protocol failure falls back once to the existing
text Chat path. No identical request retry, raw-output repair, action replay,
provider/model substitution or additional recovery loop is introduced. The
existing bounded Chat inference loop remains authoritative. Other provider errors
are not reclassified as tool protocol failures.

The text fallback receives explicit final Host facts: neither rejected call ran,
tools are unavailable for the rest of the turn, and the answer must explain the
unperformed interaction using only already supplied evidence. This prevents the
fallback prompt from continuing to advertise tools that are no longer attached;
model compliance remains part of real acceptance rather than an assumed effect.

The Ollama adapter now classifies Glimmer parsing/name-contract errors as `ToolProtocolException`
in the Chat tool stage as well as the existing planning/conformance stages.
Execute consumes the classification through its existing Host correction path.
The Host correction is visible in activity; it does not contribute to the answer.
The shared correction requests the provider's native format and complete arguments,
instead of specifying JSON as the wire format. Tool argument contracts stay intact.
The [upstream Glimmer parser](https://github.com/ollama/ollama/blob/main/model/parsers/glimmer.go)
wraps multiple ATEM failures with this prefix, including malformed parameters and
missing wrappers, and separately reports empty/undeclared names and mismatched
recipient/invoke names. The adapter classifies those facts without parsing or
repairing Glimmer markup or accepting invented tool aliases.

## Repeated rollback report

The later reference `0HNQ0CR7HIT4G:000002CD` failed while resolving the attached
browser context, before inference. It has the same generic unavailable/foreign
owner message, so retained evidence cannot distinguish a missing context from an
owner mismatch. The user reports that rollback consistently triggers the error.
The running Host binary contains the earlier owner-separation correction and
serves JavaScript with `browserOwnerId`; that does not establish which script is
already loaded in an existing client page. No live browser context was closed or
Host restarted during this investigation.

Coverage now also rewinds a provider-failed Chat turn, changes model, completes
against the same browser, and repeats the rewind/model change, with history both
enabled and disabled. Earlier ownership,
Ask approval, structured Execute, supervision and bridge tests remain included.

## Validation

Release solution build passed with zero warnings/errors. Changed C# whitespace
verification and intended-diff checks passed. Final deterministic regression
passed **59/59**, no skips, in 2.11 minutes: 39 Browser, 15 tool-workspace,
three Chat-presentation, one history-rewind and one rejected Native-batch case.

Changed implementation and coverage:

- `AgenticRouter.Api/Providers/Ollama/OllamaClient.cs`: typed parser facts.
- `AgenticRouter.Api/Chat/ChatStreamService.cs`: one Chat correction, accurate
  fallback context, provider-native correction wording.
- `tests/AgenticRouter.EndToEndTests/FakeOllamaServer.AgentBrowser.cs`: external
  HTTP-200/500 parser and unrelated-provider failure fixtures.
- `tests/AgenticRouter.EndToEndTests/AgentBrowserEndToEndTests.cs`: correction,
  approval, fallback and repeated-rollback coverage.
- `tests/AgenticRouter.EndToEndTests/RealAgentBrowserEndToEndTests.cs`: retain
  bounded diagnostics and screenshot before asserting real page effects.
- `docs/agent-browser.md` and this validation record: behavior and evidence.

New real-browser/API cases inject the observed HTTP-200 error at the external
Ollama boundary, recover through Chat and Execute with Ask approval before any
effect, verify exactly one page effect, bound a repeated failure to the text
fallback, and preserve the browser through repeated rollback/model changes after
an unrelated provider failure. They also verify that unrelated provider failures
do not initiate protocol correction or fallback. The persistent-failure fixture
returns a different ATEM wrapper or recipient error over HTTP 500 after the first
HTTP-200 parameter error, exercising both provider response paths. A first-call
HTTP-500 recipient error also receives the same bounded correction.

Four intermediate real Glimmer runs failed acceptance with no page effect. The
second captured one Host correction followed by an HTTP-500 failure and no text
fallback, motivating classification of the upstream error prefix and the native
format wording adjustment. The third captured a first-call HTTP-500 recipient
mismatch: `browser_action` versus the invented `browser_action.action`, motivating
the remaining upstream name-contract classifications. The fourth completed one
correction and one text fallback with no errors or page effects, but its answer
still promised a click; this motivated the final Host facts added to the text
fallback prompt.

The final real Glimmer acceptance **failed (0/1)** in 2.12 minutes: no browser
action or page effect occurred. Its diagnostic records one protocol correction,
one text fallback, no terminal errors, and a final answer explicitly explaining
that the requested interaction and verification were not performed. This verifies
the intended recovery/fallback behavior for that run; it is not passing acceptance
for Glimmer browser interaction. No assertion or timeout was weakened to accept a
text fallback as a successful click. The real test retains its effect requirement.

A deterministic fixture proves Host behavior, not that Glimmer will always produce
a valid call after receiving a correction. The full repository suite, Linux
browser session and installed external CLI acceptance were not rerun. No further
real-model runs were made after capturing the final bounded fallback behavior.

## Commands and ignored local evidence

```powershell
dotnet build AgenticRouter.slnx -c Release --no-restore -m:1 -nr:false -p:BaseOutputPath=bin/agent-browser/
dotnet format whitespace . --folder --verify-no-changes --include <changed C# files>
git diff --check
```

The existing isolated `.artifacts/agent-browser/validate.ps1` runner selects
`AgentBrowserEndToEndTests`, `ToolWorkspaceEndToEndTests`,
`ChatPresentationEndToEndTests`, and
`ChatEditRewindsImmediatelyWithoutProviderCallAndRemainsRewoundAfterReload`, plus
`NativeRejectsAmbiguousDuplicateIdsBeforeEffectsAndRecovers` after updating the
shared correction wording. The authorized real test selects only
`RealAgentBrowserEndToEndTests` with `AR_TOOL_REAL_*` variables and the installed
local `muse-glimmer:30b`. No paid provider is used.

This correction was built and tested in isolated output. The user's running Host
was not replaced or restarted. The updated Host and a refreshed client page are
both required to load the server changes and earlier browser-owner client fix.

- `.artifacts/agent-browser/protocol-build.log`
- `.artifacts/agent-browser/protocol-format-verify.log`
- `.artifacts/agent-browser/browser-protocol-completion.log`
- `.artifacts/agent-browser/TestResults/browser-protocol-completion.trx`
- `.artifacts/agent-browser/TestResults/real-glimmer-completion.trx`
- `.artifacts/agent-browser/real-glimmer-completion/browser-diagnostic.json`
