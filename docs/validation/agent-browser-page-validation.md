# Browser page verification and optional workspace validation

Date: 2026-11-12.

The accepted behavior separates browser-only work from workspace validation.
Testing page controls must not produce a missing-workspace-profile warning.
An absent profile is neutral for workspace work unless validation was explicitly
requested or attempted. Existing configured validation and its failures remain
visible. This supersedes the missing-profile limitation recorded in the earlier
modal/visual acceptance; it does not change those earlier test results.

The common Host browser tool now accepts the read-only `verify` action with
expected page text and/or URL. The Host independently observes and checks those
conditions. A failed assertion returns a typed error and a fresh observation
to the active specialist; no click is replayed. Review stores only check kinds,
state and observation revision. A later browser operation clears prior proof.
The proof covers the asserted conditions at that revision, not arbitrary
business outcomes. Text checks use the existing bounded DOM observation.
Like `snapshot`, `verify` observes the current page without targeting an older
element reference, so it requires neither a revision nor a DOM reference.
Interactions retain their existing stale-revision guards. Common Host results
lead with the exact browser revision for the next interaction and distinguish
it from the separate `workspaceRevision` in the Host action envelope.

Completion distinguishes observed pages, verified page results and failed page
checks. Workspace actions or explicit project-validation requests preserve their
own completion rules. Page verification cannot satisfy project tests/builds.
The routine no-profile `Validation: not-run` footer is omitted. External harness
automatic validation runs only when a workspace profile is actually configured.
Meaningful unrelated warnings are still included in the response.

Deterministic E2E coverage exercises the running API, real Chromium pages and
the actual UI. Provider fakes remain at the external model/harness boundary:

- Native and structured-tool browser completion, with and without a configured
  workspace profile; no workspace process runs for browser-only checks.
- An explicit project-test request remains pending even after a passing page check.
- False page assertions, recovery followed by a new passing assertion, invalid
  expectations and non-HTTP(S) URLs.
- All four external harness bridges use the same Host page verification.
- Natural-language page testing, absent-profile mentions and negated test requests
  do not become mandatory workspace validation.
- File-change evidence, configured Host validation, review, rollback and completion
  presentation retain their respective contracts.

Build/test artifacts are isolated under `bin/browser-validation/`,
`bin/page-verification/` and
`.artifacts/agent-browser/`, preserving the earlier visible test Host and user
configuration. Test outputs and temporary settings are not release content.

Real acceptance used the authorized installed local model
`qwen3.8:27b-q4_K_M`, Native, Execute/Auto and thinking None, through the shared
composer in the visible in-app browser. The natural request was:

> Abra a história A fuga de Luross para eu ler. Confira se abriu a história certa.

The final run completed in 1 min 27 s, with one click, one completed page
verification and zero tool failures. Chat showed the independently verified page
status, with neither a missing-profile warning nor `Validation: not-run`.
The temporary workspace had no validation profile and no files were changed.
The updated test instance remains visible on its own local port; user settings
and the earlier Host were preserved. No paid provider was used.

An earlier real attempt exposed repeated stale-revision rejections and was
cancelled. Verification was then corrected to take a fresh read without an
interaction revision, and common results were made explicit about browser versus
workspace revisions. The successful run above is the new attempt after that fix.

Validation results:

- Release solution build: zero warnings/errors (`page-final-build.log`). The final
  assertion-only test update was rebuilt with `BuildProjectReferences=false`, also
  with zero warnings/errors (`page-final-tests-build.log`).
- Broad intermediate regression: 318/321 passed. Three fixtures still assumed the
  old no-profile behavior or inherited a prior profile. They were corrected to
  assert neutral absence, actual configured validation and isolated profile state.
- Final targeted coverage: 83 distinct E2E cases confirmed. The first final run
  passed 81/83; the two modal-recovery cases still asserted the previous wording
  "refreshed observation". Their assertion now checks fresh guidance and the
  explicit `workspaceRevision` distinction, retaining timeout, unknown-effect,
  dialog, exact interaction-count and recovery assertions. Both passed on rerun;
  application code was unchanged between these runs.
- Changed C# whitespace verification, JavaScript syntax and intended-diff checks
  passed. The complete repository suite, Linux, installed real external harnesses
  and the opt-in automated real-model class were not rerun. The real acceptance
  above was performed through the visible UI with the installed Qwen model.

Logs and TRX receipts are under `.artifacts/agent-browser/`:
`page-validation-regression`, `page-final-regression`, `page-final-guidance`,
`TestResults/` and `page-visible-acceptance.json`. The final coverage selects
`AgentBrowserEndToEndTests`, `ToolWorkspaceEndToEndTests`,
`ChatPresentationEndToEndTests`, plus the changed missing-profile, Codex validation,
file-review/undo and browser-game benchmark cases. The two-case rerun selects
`CoveredClickGetsFreshHostGuidanceAndRecoversWithoutAnUnchangedRetry`.

Commands:

```powershell
dotnet build AgenticRouter.slnx -c Release --no-restore -m:1 -nr:false -p:BaseOutputPath=bin/page-verification/
dotnet build tests/AgenticRouter.EndToEndTests/AgenticRouter.EndToEndTests.csproj -c Release --no-restore -m:1 -nr:false -p:BaseOutputPath=bin/page-verification/ -p:BuildProjectReferences=false
dotnet format whitespace . --folder --verify-no-changes --include <changed C# files>
node --check AgenticRouter.Api/wwwroot/conversation-review.js
git diff --check
```

E2E uses the compiled Release test DLL with `playwright.runsettings`, and API/fake
executable paths explicitly set to `bin/page-verification/Release/net10.0`.
Implementation is in `Browser/AgentBrowserService.cs`, common browser dispatch
in `Chat/ChatStreamService.Browser.cs`, Host completion and scope in
`Execution/ExecutionSessionStore.cs` and `ExecutionTurnToolPolicy.cs`, the response
footer in `Chat/ChatStreamService.cs`, additive review contracts and
`wwwroot/conversation-review.js`. Feature rules are in `docs/agent-browser.md`.
