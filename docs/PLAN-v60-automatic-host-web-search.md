# Automatic Host web search

## Problem

Web availability is currently exposed as a manual per-conversation toggle. For
local models the enabled flag also performs an eager search using the complete
user message, even when the model does not need current external information.
Execute harnesses do not share one Host web-search contract.

## Product decision

- Web availability is automatic for the effective model/provider/harness route.
- Availability does not perform a search. The active model decides whether a
  search materially improves the answer and calls a tool only then.
- Prefer the Host search tool on routes that can call it. External adapters
  suppress their native search for that turn while retaining unrelated tools.
  A native fallback is identified in activity and by the Web icon's yellow
  border and source tooltip.
- A harness-native web path makes Web automatically available for that effective
  Execute route even when the separately configured Host search integration is
  unavailable. The UI and turn activity identify the effective source.
- When the configured Host search integration and model tool protocol are
  available, the Host offers canonical `web_search` through the same tool
  catalog used by Native and every registered external harness.
- `web_search` is pathless and read-only. It never passes through filesystem
  target validation or mutation approval.

## Host contract

Input is one focused `query` string of 1 to 1,000 characters. The existing
`IHostWebSearchService` implementation owns transport, timeout, result
limit, response-size bound, untrusted-data envelope, HTTPS citation validation,
usage evidence, and typed failures.

The Host advertises the tool only while that integration is available. Calls,
results, citations, failures, and their source (`host-mediated`,
`provider-native`, or `harness-native`) remain visible in turn activity.

## Compatibility

The existing `webSearchEnabled` request field remains readable for older
clients, but the browser and Host derive effective availability from current
capability evidence. No frontend framework, new provider family, model download,
or unrestricted network/filesystem capability is introduced.

## Validation

- Browser E2E: the Web control is automatically active/inactive with capability
  evidence and cannot be manually toggled.
- Native Chat and Native Execute: the fake model may call `web_search`, receives
  bounded untrusted results, and completes with rendered HTTPS citations.
- External harness: the canonical Host tool is projected through the shared
  MCP bridge or the Codex dynamic tool interface only when available. Installed
  CLI conformance tests verify the tool inventory, call count, and returned
  evidence against simulated inference and search services.
- A capable route that does not call `web_search` causes no search request.
- Invalid query, timeout, cancellation, quota, and unsafe citation remain typed
  and observable.

## Local SearXNG

In **Settings → Providers → Busca na web**, choose **Instalar SearXNG neste computador**
once per OS user. Filter or browse the catalog, check the desired engines and
choose **Save changes** in the settings footer. Before saving, **Testar busca com LLM** runs the chosen model and search engines with the entered query and displays its answer and sources. Chats use the last saved selection. Selections survive filtering. Installation fetches
upstream revision `b5605b8f2fa2591108ab8e3f4fc16e88f7d66fe4`, its Python
dependencies and Waitress 3.0.2. Subsequent launches use the installed runtime.

Windows uses the Ubuntu WSL distribution. Linux starts Python directly.
Both paths require Git, flock, Python 3.12+ and venv on the Linux side.
The worker and dependencies live under `~/.local/share/agentic-router/searxng`.
AR starts a private loopback listener on an OS-assigned port and verifies its
identity before use. Closing AR closes the worker's parent pipe. Each running
copy of AR owns its worker. Settings store the logical value `managed` and
engine names, so a port change on restart preserves the selection.

**Conexão com o SearXNG → Outra instância local** accepts a loopback URL.
That instance has its own lifecycle and requires JSON output enabled and the
categories preference unlocked. In either mode AR checks the engine catalog
before sending the terms. A missing engine or bang override produces a typed
error. Configuring SearXNG disables the legacy Ollama search route.

The opt-in browser test `InstalledSearxngStartsWithHostAndRestoresEngineSelection`
installs the per-user runtime if needed and checks automatic readiness before
requesting the catalog after a Host restart. Set
`AGENTIC_ROUTER_TEST_MANAGED_SEARXNG=1` to run it. The separate
`InstalledHarnessSearchesLiveSearxngThroughLocalMcp` test accepts
`AGENTIC_ROUTER_LIVE_SEARXNG=managed` or an existing loopback URL and searches
GitHub through Claude Code with simulated inference.
See the [SearXNG installation guide](https://docs.searxng.org/admin/installation.html)
and [search API](https://docs.searxng.org/dev/search_api.html).
