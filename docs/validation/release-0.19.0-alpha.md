# Agentic Router 0.19.0 alpha validation

Validated on November 26–27, 2026. Packaged source revision `6401281`.

## Scope

- Direct requests from three clients can reuse a compatible resident Ollama model. A request for another model waits for preceding requests, including when a later request selects the original model again. Ollama controls GPU concurrency.
- With the Agent Browser panel closed, Chat can search, open a source, inspect it and verify expected text. The specialist can show the current page to the user. Browser E2E coverage includes live display over HTTP/2 CONNECT.
- Saved conversations created by another client appear in the project list. A workspace with history disabled skips persistent turn and timeline writes.
- The release also includes the explicit workspace API, Codex and OpenAI transport, and hybrid supervision changes since the previous public release.

## Validation environment

The .NET 10 solution was built in Release configuration with zero warnings and errors. The browser/API suite uses MSTest and headless Edge with three class-level workers and isolated Host data. Tests use simulated provider boundaries except for the separately identified local Qwen and live search checks. Paid OpenAI inference was outside this release run.

All **1,033 of 1,033** deterministic release tests passed in 38 minutes 33 seconds. The workspace history, model reuse and queue ordering, WebSocket, closed-panel browser and web search scenarios passed through the running Host. C# whitespace verification, syntax checks for all 11 changed JavaScript files and Git diff checks also passed.

The packaged Windows executable passed all 42 opt-in integration cases, covering installed Codex, Claude Code, OpenCode and Qwen Code with isolated inference, as well as managed SearXNG startup and search engine selection. These tests included Host tool discovery, native tool results, approval, workspace confinement and preservation of provider errors.

## Local Qwen with the panel closed

The packaged Windows executable used `qwen3.8:27b-q4_K_M` on local Ollama. The prompt asked for the latest published AR version and explicitly requested verification against the GitHub releases page. The panel was closed before sending and after completion. Trace `0HNQC6F3025PP:00000013` contained 46 events. The following times are local to São Paulo on November 27.

| Time | Observed event |
| --- | --- |
| 00:10:10 | Navigation to the public releases page completed. |
| 00:10:15 | The Host completed the model's `verify` action for the page text `Agentic Router 0.17.0_alpha`. |
| 00:10:23 | The first answer chunk arrived and the turn completed. The answer identified the version published at the time of the test. |

The trace contained no missing-session warning with history disabled. The prompt exercised explicit verification. The separate closed-panel E2E cases exercise search, recovery from an unsupported capability denial and optional presentation.

## Portable packages

| Target | Bytes | SHA-256 |
| --- | ---: | --- |
| Windows x64 ZIP | 123150756 | `eed6704f67df05d258a9d7eb3e09048f5670c1404474ee1cc792f7c398820f89` |
| Linux x64 tar.gz | 142010764 | `a1e600a3f1c7492be5750d4d719d1e19fd48ce63881e8679cc0e7e86fcda985f` |

The Windows test extracted the ZIP, checked the embedded source revision and static asset hashes, then received HTTP 200 from the UI and settings API. On Ubuntu under WSL, the Linux archive passed permission, startup, setup and occupied-port fallback checks. The packaging script inspected both distributions for unintended files.
