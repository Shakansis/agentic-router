# Cloud harnesses and hybrid supervision

Approved scope: 2026-11-12 user request. Start external cloud support with
Codex + the existing OpenAI API provider and credentials configured in AR.
Other external harness/provider combinations remain explicitly unsupported until
their adapters are implemented. Existing Native cloud providers remain available.

The Host retains exact provider/model selection, protected credentials, trusted
workspace boundaries, Ask/Auto, action validation, effect verification, recovery,
cancellation, usage evidence and completion authority. No implicit provider,
model or harness fallback is introduced.

Codex uses the existing Host inference transport for OpenAI Responses calls.
The actual key is read from AR's protected provider store, used only by the Host
for the selected upstream and never written into Codex configuration, prompts,
activity, checkpoints or browser state. The Host validates the upstream model
and route. Ollama compatibility transformations remain local-only; cloud requests
use the provider's native protocol. Native Codex permissions and Host tools keep
their existing approval and workspace enforcement.

Supervised Execute supports independently configured supervisor and worker models
from existing enabled providers: local/local, cloud/local, local/cloud and
cloud/cloud. Same as Worker remains the default. Both roles must be compatible
with the selected harness; incompatible combinations fail explicitly. No new
provider family, extra agent, scheduler or supervisor harness selector is added.
The existing Auto model/harness benchmark selector remains local-only; cloud
pairs are selected explicitly and never replaced with a local pair.

Local route identity continues to pin the installed model digest, endpoint and
GPU configuration. Cloud route identity pins provider, exact model identifier,
configured endpoint and available catalog revision; a catalog revision is not
proof of immutable cloud weights. Credentials are resolved at execution time.
Resume checks provider/model availability and route drift for each role, while
preserving the existing history, approval and recovery rules. Cloud roles never
request local GPU placement or managed Ollama startup.

Validation uses running API/browser E2E with provider/harness fakes only at their
external boundaries. Paid cloud inference is not part of the authorized test
scope. Required coverage includes Codex OpenAI credential forwarding, isolation,
exact route, Ask/Auto, cloud usage, provider/model substitution, local regression,
both hybrid directions, unsupported harnesses, resume drift and missing credentials.

Protocol references: [Codex advanced configuration](https://learn.chatgpt.com/docs/config-file/config-advanced),
[authentication](https://learn.chatgpt.com/docs/auth) and
[App Server](https://learn.chatgpt.com/docs/app-server). The isolated custom provider
uses the Responses wire protocol and a Host loopback base URL, with a placeholder
transport token. OpenAI organization/project, service tier and output ceiling use
AR settings; storage and background persistence remain disabled for this route.

## Validation — 2026-11-12

- Release solution build, isolated `bin/cloud-hybrid/` output: zero warnings and errors.
- `dotnet format whitespace --no-restore --verify-no-changes` for changed C#,
  `node --check AgenticRouter.Api/wwwroot/settings-runtime.js`, and `git diff --check`: passed.
- Running API + Playwright browser: all 18 acceptance cases passed, covering the
  Codex/OpenAI Host transport, credentials/options isolation, exact model and path,
  provider-reported usage, Ask/Auto and rejection, both hybrid directions in Native
  and Codex, independent Codex sessions, cloud/cloud Supervised and Auto execution,
  persisted checkpoints and missing credentials after restart, and incompatible routes.
- Broader regression: 163/167 passed. The four failures were reproduced with the
  previous `page-verification` binaries, with identical assertions: Claude Code's
  canonical final text and Supervisor turn count, OpenCode's validation-started UI
  event without a configured profile, and Qwen Code's old final-answer wording.
  Their expectations were not weakened as part of this change.
- Local receipts: `.artifacts/agent-browser/TestResults/cloud-regression.trx`,
  `cloud-baseline-check.trx`, and `cloud-baseline-autonomous.trx`.

Providers and external harnesses were simulated only at their external boundaries;
Host policy, routing, persistence, execution and browser code ran together. No paid
provider calls were made. Actual paid OpenAI model + installed Codex acceptance
remains unexecuted; provider/model compatibility cannot be inferred from these fakes.
