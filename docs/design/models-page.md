# Models workspace

<picture><source media="(prefers-color-scheme: dark)" srcset="../images/models-dark.png"><img src="../images/models-light.png" alt="A running local model, its assignments and capabilities, and a paged library"></picture>

The running model and library share a page on Windows, macOS and Linux. Use the controls beside the running model to change context and compute, test speed or unload. Assignments show which jobs a model handles. Capabilities separate what a model declares from what Mason has observed.

- **Your library** groups model files by job. Search or filter before paging. Select a name for details, **Load** to review settings, or **Run test** to compare coding behavior. A test can switch the running model.
- **Find models** opens a tray with five recommendations per page. Select a candidate for its build and download size. Search Hugging Face for other repositories and inspect a build before downloading.
- **Downloads** tracks transfers. A download leaves the current model running. Open a finished download to review setup.
- **Engines** manages the runtime and local connections. Return to setup after installing a missing runtime.

## Terminal

| Command | Result |
| --- | --- |
| `/models` | Running model, jobs and first library page |
| `/models library [code\|pages\|search\|other] [--page N]` | Six matching files at a time |
| `/models picks [smallest] [--page N]` | Five recommended downloads at a time |
| `/models tests [--page N]` | Six eligible models with local results and failed scenario names |
| `/models test [NUMBER or NAME]` | Run the [coding test](../../shared/model-test/README.md) with a local coding model. Omit the argument for the running model. |
| `/models search TEXT` | Find other builds |
| `/models connections` | Show local servers |

Use the number printed in the most recent listing. Page numbers start at one. Add `--page N` after the job or sort option.

## Setup and fit

Review the current model and its replacement side by side. **Advanced** shows memory estimates and cache settings. The running model stays active until you confirm the switch.

<picture><source media="(prefers-color-scheme: dark)" srcset="../images/models-switch-dark.png"><img src="../images/models-switch-light.png" alt="Model switch dialog comparing the running and selected models above launch settings"></picture>

Use the model number from `/models list` or a matching name. Bare `/models setup` still offers discovery.
These examples assume model 2 is a local coding model.

```text
/models setup 2 32k gpu
/models start 2 128k gpu --thinking planning --dry-run
/models start 2 16k cpu --thinking off
/models start 2 64k gpu --kv q8_0 --dry-run
/models setup 2 32k gpu --kv q4_0 --gpu-layers 12
```

Setup with a model previews the settings and asks before loading in an interactive terminal. In a pipe it only
previews. The dry run prints the plan without initiating a model load, download or preference change. Thinking
accepts `off`, `on` and `planning`. A successful interactive setup remembers the context and device for that file.

### Cache and GPU settings

Managed GGUF setup accepts `--kv f16` (default), `q8_0` and `q4_0`. The quantized choices request Flash Attention
and set both key and value cache types. They require a compatible runtime, model and device. Check performance
and answer quality on your own work before keeping a change. `--gpu-layers N` requests a positive number
of layers up to the block count. The desktop offers quarter, half and three-quarter choices when available.
With neither flag, setup can reuse a remembered configuration. Supplying an advanced flag starts from the
defaults for the other flag. A CPU-only launch uses the standard cache settings.

The lower estimate includes all resident expert weights, even when a token uses a subset of experts.
The attention calculation uses KV heads and key/value widths. Explicit per-block head counts, recurrent
masks, shared KV layers, sliding-window masks and loop bounds refine it. Quantized blocks store a two-byte
scale with 32 values. On discrete GPUs partial offload estimates proportional weight and cache placement,
keeping the runtime workspace and selected projector on the GPU. Individual layers vary in size and llama.cpp
can place tensors differently. On Metal, moving layers to the CPU leaves total unified memory unchanged.

### Local calibration

The setup screen and command previews distinguish the recommended context, a possible tight fit and a
verified start. Verification means the server passed readiness at that configuration. It makes no prediction
about a full conversation. A previous start can be verified even when current memory availability is lower.

Mason stores up to 24 recent observations per configuration under `fit-history` in the data directory.
Only the past 30 days participate. The key includes model and shard paths, sizes and modification times,
the projector if attached, the runtime file version, device identity and cache/offload choices. Each record
contains the context, memory measurement when available and time. A context stepped down after an allocation
failure counts only at the size that started. GGUF draft and adapter launches on Windows are excluded.

For a known GGUF profile, the last two or three usable measurements at the same context must agree within
15 percent. Measurements outside 65 percent of the lower through 150 percent of the upper estimate are
ignored. A consistent group yields a range from 97 percent of the smallest observation to 110 percent of
the largest. Current headroom is checked separately. Windows and Linux use the change in GPU usage, which
can include other processes. macOS uses the model server's process footprint. Static catalog comparisons
remain estimates until a local file and launch configuration are available.

### Reading the estimate

For a known profile, the lower estimate includes weights, token cache and working memory. The upper estimate
adds allowances for runtime overhead. A likely fit leaves a reserve beyond that upper estimate. A tight fit
means the lower estimate fits but the full allowance and reserve may not. Larger manual choices remain possible.
An unknown cache layout cannot establish a likely fit from file size alone. Catalog sizes before download
are approximate. On macOS the comparison uses a share of unified memory, which CPU and GPU share.

For the tested Inkling 2 Mini GGUF, blocks 6 through 17 repeat three times. Eight global layers retain 128K
tokens each. Forty local layers retain 2,048 cells each with a 1,024-token window and 1,024-token microbatch.
With eight KV heads and 128-wide FP16 keys and values this yields 4,096 MiB of global cache and 320 MiB of
window cache. A single-slot llama.cpp b13034 CUDA launch confirmed those allocations. The measured startup
delta of 21.67 GiB includes memory outside the KV cache. Filling the context, concurrent workloads, different
runtimes and other cache formats can change the result.
