# Model GPU affinity and managed Ollama coexistence

Approved behavior, 2026-09-16:

- An explicit model GPU affinity overrides every role, intention, supervisor,
  worker and benchmark GPU selection.
- Model affinity `Auto` uses Settings > General > Default GPU directly. Legacy
  intention and coordinator GPU values remain readable but do not control placement.
- The supervisor uses its own model affinity. Selecting the same model in an
  intention does not configure a global model affinity; use GPU Affinity in the
  model organization card.
- Each managed backend/device selection has its own deterministic loopback port,
  process and lease. Switching roles reuses these processes. A context change
  replaces only the server for the affected selection, never other selections.
- Discovery, diagnostics, setup status, runtime-profile listing and analysis do
  not start or replace Ollama servers. Residency observations use active endpoints.
- The configured Ollama keep-alive remains applicable to the selected model.
  Selecting another model does not trigger an AR-directed unload on its own.
- Existing external Ollama endpoints, including the embedding service on 11435,
  remain separate from managed endpoints.

## Residency under VRAM pressure

The managed Ollama ports, the Strata managed loopback range 37000 to 37999,
and the dedicated Seppia loopback port (38003 by default) are reserved for
AR-managed runtimes. Before starting a replacement on Windows, the Host verifies
the listener PID for the reserved IPv4 endpoint, stops that listener and waits
for the port to become free. An unverified or inaccessible owner produces a
port conflict. Active instances the Host already controls are reused when
compatible. Configured external endpoints and the AR web listener retain their
own lifecycle.

The Host preserves compatible residents and lets different engines keep models
loaded at the same time. For a verified deficit or a GPU allocation failure, it
considers idle managed residents on the affected physical GPU. A native request
or external harness turn holds a lease while it can consume the model. The Host
verifies the model disappeared and dedicated GPU memory increased before
retrying the load. Ambiguous device mapping, including a Vulkan split without
per-device allocation evidence, cannot justify eviction. The provider error
remains visible if the Host cannot recover safely.

The Host admits up to three simultaneous Chat/Execute turns. Local Direct turns
can share a model across clients and harnesses when the selected endpoint, GPU,
model revision, context and runtime options match. Chat and Execute both supply
the context when starting a managed server. A matching resident model observed
in `/api/ps` appears in activity as `runtime.model-resident`. A concurrent
turn that joins an already prepared Ollama selection reports
`runtime.model-shared`.

A fourth compatible turn waits for a slot. The Host queues turns in the order
they enter model processing, before asynchronous model selection. A later turn
cannot bypass a queued switch even if its model is still resident. Direct turns
using different engines and endpoints may share admission. Incompatible turns
on the same engine and model removal wait for active turns to finish.
Supervised turns can share admission with each other. Completion, failure and
cancellation release a slot. Provider-side inference parallelism depends on
the serving profile and available resources.

An external service's own eviction policy remains outside AR's control.

## Engine connections

Settings > General > Seppia and Strata each have two connection modes.

- **Managed locally** uses an installed profile. AR starts and reuses the
  listener it manages and can restart it when the profile or process requires
  it. Use the reserved local ports for managed instances.
- **Existing server** uses the configured HTTP or HTTPS server address, without
  `/v1`. Use loopback, a private network address, or a loopback SSH forward.
  **Test server** checks the protocol and lists models without generation.
  The operator supplies the server process, port, GPU placement, and engine settings.

In the local AR UI, **Find** checks PATH and known installation directories.
Enter an absolute path if the installation is elsewhere. **Verify** runs the
engine's version command and shows whether its directory is on the user PATH.
**Add to user PATH** asks for confirmation before appending the directory.
Windows updates the user environment. Linux appends to `~/.profile` for login
shells that read it. Start a new applicable session to pick up the change.
AR can use the selected absolute path immediately after saving.

## Strata Terminal

Settings > General > Strata lists models discovered through the Strata catalog.
On Windows, AR automatically finds the standard Strata Terminal under
`%LOCALAPPDATA%\Strata\terminal\current`. Use Installation paths for a custom Terminal entry
point or directory containing `strata-*.json` profiles. A custom entry point
can be the packaged `strata.cmd` launcher, `strata.py`, or a native executable. AR uses the engine, context, batch, KV and draft
settings of the selected profile. It starts installed profiles in Strata's
offline serving mode. Text profiles with `lazy_load` configured start without
their weights. Strata can unload weights while keeping the API alive. In
existing server mode AR uses `/v1/status` and `/props` for discovery and
capabilities. If the model is unloaded, AR uses server auto-load when enabled
or requests `/v1/load` and checks the resulting model status. For a
configured external service with authentication, set
`AGENTIC_ROUTER_STRATA_API_KEY` in the Host environment. Portable settings export
the URL and retain local executable and installation paths in machine settings.
The first Strata integration supports Chat and Native Execute. The benchmark
uses per-request Strata timings for prefill, generation and speculative drafts
when the selected engine reports them.

## Seppia

In managed mode AR uses the settings profile or reads the optional legacy
`seppia-runtime/profile.json` under its data directory. The profile specifies the installed `executable`,
first GGUF shard `model`, DFlash2 `drafter` directory, GGUF `vision` projector,
`contextTokens`, CUDA `gpuIndex`, `minimumVramMib`, and optional `engineVersion`
and `idleTimeoutSeconds`.
Settings > General > Seppia lists the discovered profile and its configured routes.
The model picker exposes the profile for Chat and Execute. Native connects to
the local provider directly. Qwen Code, Codex, Claude Code and OpenCode use the
Host inference bridge, which exposes the exact selected model on a local proxy.
AR starts the profile
on loopback with hybrid DFlash2, SealKV and W4A8 vision. It releases the managed
process when shared GPU residency needs that device or after 900 seconds of
inactivity by default. The timeout starts when inference ends. The next request
loads the model again. On Windows, the owned process is also tied to the Host
through a Job Object so an abrupt Host exit releases it. Web search uses the Host
integration and its configured search provider.

In managed mode, the composer’s Options menu includes the Seppia context window. The slider
applies to requests for that selected Seppia model in Chat and Execute. The
Host uses that window to fit history and starts the worker with the same
`--ctx` value. Qwen Code, Codex and OpenCode receive that window in their model
configuration. Claude Code receives its documented compaction setting for
windows of at least 100,000 tokens. The Host still enforces smaller selections
at inference admission. Changing the window can require a fresh model load. The
override stays in the current conversation window. Use default restores the
machine profile’s `contextTokens` value. AR reads the declared context of the
model architecture from the first GGUF shard without loading the weights. The
slider and Host API cap overrides at the lower of that declaration and the
Seppia runtime ceiling. A profile default above that cap is reduced in memory.
When the declaration is unavailable, the profile default remains available and
the override is disabled. Whether a window fits in dedicated VRAM depends on the
machine and the workload.

The composer also reports read-only limits for the other providers. Ollama
reports the model's architecture context from `/api/show`. Strata reports the
selected serving window. Groq and Cerebras report a context window, and Google
AI Studio reports an input token limit. OpenAI reports a limit when the catalog
provides one. Otherwise the composer displays that the provider did not report
a value. These limits are distinct from the Host's request budget and response
reserve.

The Host dispatches one inference at a time to each owned Seppia worker. When
an active inference is cancelled, the Host stops that worker and waits for its
exit to release its GPU memory. Pending Seppia requests stay in the Host and
can start a replacement worker. Other endpoints keep their own requests and
reservations.

After reclaiming the dedicated port in managed mode, the Host verifies that `/v1/models` returns
the unique ID assigned to the newly launched worker before admitting inference.
If another listener takes the port during startup, the Host reports a port conflict.

In **Existing server** mode, discovery reads the exact served model ID,
`max_model_len`, and input modalities from `/v1/models`. The optional
fallback context is used when the catalog omits the window. The composer
shows the fixed window and disables its slider. An API request with an
override that differs from the fixed window is rejected. AR applies its
request, output, and history budgets within that reported ceiling.
Cancellation closes the inference request. The listener stays available.
The v0.5.0 server exposes no model load or unload operation. Keep-alive and
GPU controls are owned by the server's operator.

### Mesa on Khitai

On the PC, run the Seppia Qwen4 service on loopback with
`--model-id qwen4-35b-a3b-dflash2-hybrid --ctx 500000` and `--quant kv=seal2`
(keep the vision quantization in the same option if enabled). For example,
for Seppia on PC port 8003, open the private reverse forward from the PC.

```sh
ssh -NT -o ExitOnForwardFailure=yes -R 127.0.0.1:43803:127.0.0.1:8003 rodrigo@172.31.103.2
```

In AR on Khitai, choose **Existing server** and
`http://127.0.0.1:43803`. Test the server and select
`seppia::qwen4-35b-a3b-dflash2-hybrid`. A full 500,000-token AR budget also
requires the relevant AR context budget settings to allow that value.

The forward carries inference HTTP. Execute tools use the trusted workspace
on Khitai and external harnesses, when selected, must be installed on Khitai.
The Seppia executable stays on the PC. Start and restart it on the PC or
through a separately operated service on that host.

For real local model performance comparisons, provision at least 131,072 context
tokens per candidate and use an identical prompt that fills at least half of that
window. Record the effective context and the input token count reported by each
runtime alongside the timing measurements.

The per-model `Native file creation · local model` editor is removed. Settings >
General now exposes one optional global Native file-creation output limit. Blank
preserves the normal output limit; a configured value applies to `create_file` and
`create_files` generation for every model. Legacy per-model JSON/YAML values are
ignored. Ordinary context limits and bounded output-limit recovery remain in force.
