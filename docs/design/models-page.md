# Models

Mason uses one model at a time for chat and code. You pick it in the title bar or on the Models page. There are no
models "by job": no reviewer, visual, code search or draft model to set up, on any screen or in the terminal.

## The model in use

- One choice for the whole app. Chat, code, reviews and page checks all use the model in the title bar.
- A request that is running keeps the model it started with until it ends.
- Picking a model that is not loaded loads it and stops the one in use. That is the default everywhere.
- **Load alongside** on the Models page keeps both loaded. Loaded models switch instantly from the title bar.
  Unloading the one in use moves to another loaded model if there is one.
- Nothing stops a load that spills out of graphics memory. The page says how much spills before you load.

## Title bar

The model button sits in the title bar on every screen: a state dot, the name and a chevron. It opens a list, 440 wide:

- Heading **Model**, with "Chat and code both use this one".
- One row per runnable model: name, quant, **In use** or **Loaded**, and the context that fits ("Up to 64K", "Spills at 16K").
- Footer: "Picking one loads it and stops the other.", or "Loaded models switch instantly." when more than one is loaded.
  **Open Models** on the right.
- Models served by a connected server (LM Studio, Ollama and others) are in the list too, under **Connected**. Picking
  one uses it and leaves the models Mason loaded alone.

## Models page

One column, 880 wide, centred. A single card, top to bottom:

1. State line: "Not loaded", "Loading", "Ready", "Not loaded · NAME is running" or "Loaded · NAME is in use".
2. The model name as a dropdown button, then quant and size, then what it can do: Calls tools, Thinks, Reads images.
   A missing ability reads "Can't read images" with **Show ones that can**. A file that declares nothing says so.
   The bear on the right follows the state (choosing, loading, running).
3. **Context window**: 16K, 32K, 64K and 128K tiles with the memory each needs and Fits, Tight, "Spills N GB" or "Ran here before".
4. **Graphics memory**, directly under the context window: other apps, the model, its context, then any other loaded
   model. One plain sentence below says what is used and what is free. When another model is running it adds
   "Both together: N GB, which fits." or "which spills."
5. **Run on** (Graphics card, Split, Processor only) and **Context memory** (Full quality, Smaller, Smallest), always in view.
   Changing either updates the tiles and the bar at once.
6. "Mason remembers these for NAME." and the buttons:

| State | Buttons |
| --- | --- |
| Nothing loaded | **Load at 64K** |
| This model in use | Test speed, Unload |
| In use, settings changed | **Reload at 32K**, Test speed, Unload |
| Another model in use | Load alongside, **Switch to this model** |
| Loaded, not in use | Unload, **Use this model** |

Below the card, two links: **Files and folders** and **Engine**. Each opens its own page with "Models / NAME" at the top.

The dropdown lists every model on the computer with the context that fits and its size. Its box filters that list and
searches Hugging Face. Results appear under "On Hugging Face" with **Get · N GB**, or **Downloading**. Picking a model
here only selects it. Nothing loads until you press the button.

## Files and folders

Folders on the left: All models, Mason's folder, then each folder you added, with counts and sizes. Below them, where new
downloads go, the switch for the usual places and **Check again**. **Add folder** is at the top right. A chosen folder
offers **Show in File Explorer** (or the platform's file manager) and, for folders you added, **Stop looking here**.

On the right, downloads in progress with Pause and Cancel, then every file: Model, Reads images (Yes, No or Doesn't say),
Context that fits, Coding test and Size. The row menu holds Run coding test, Details, Show in folder and Delete. Files
Mason can't run stay in the list and say why. Vision files that load with a model are counted in one line
under the table.

## Thinking

Thinking belongs to the conversation, not to loading. The message box in chat and code has one **Thinking** button, shown
only when the model in use declares that it thinks:

| Choice | Chat | Code |
| --- | --- | --- |
| Auto (default) | Lets the model decide | Thinks to plan, skips it on small steps |
| Off | Answers straight away | Answers straight away |
| Low, Medium, High | More thinking, slower | More thinking on every step, slower |

The choice is kept with the session. It never reloads the model. Servers always start with thinking available. Sessions
saved with "default" open as Auto. Planning as a way of working is the **Plan** choice in the access button beside it.

## When the model can't read images

If code needs to look at a page or window and the model in use can't read images, the thread shows one card:
"NAME can't read images", a model on this computer that can and the context it fits, then **Keep going without** and
**Switch model**. Switching loads that model as the one in use, and the same request carries on. Without a suitable
model the card offers **Open Models**. It is asked once per session.

## Terminal

| Command | Result |
| --- | --- |
| `/models` | The model in use, other loaded models and the files on this computer |
| `/models start NUMBER` | Load a model and stop the one in use |
| `/models start NUMBER --alongside` | Load a model and keep the others |
| `/model NUMBER` or `NAME` | Use a loaded or connected model |
| `/models stop [NAME]` | Unload the model in use, or the named one |
| `/models library [--images] [--page N]` | Six files at a time, or only those that read images |
| `/models folders` | List folders and whether the usual places are scanned |
| `/models folders add PATH` or `remove PATH` | Start or stop looking in a folder |
| `/models folders common on` or `off` | Look in the usual places or not |
| `/models folders downloads PATH` | Where new downloads go |
| `/models picks [smallest] [--page N]` | Five suggested downloads at a time |
| `/models tests [--page N]` | Coding test results |
| `/models test [NUMBER or NAME]` | Run the [coding test](../../shared/model-test/README.md) |
| `/models search TEXT` | Find other builds |
| `/models connections` | Show local servers |
| `/thinking auto\|off\|low\|medium\|high` | How much the model thinks in this session. `/reasoning` does the same. |

Use the number printed in the most recent listing. Page numbers start at one.

## Setup and fit

```text
/models setup 2 32k gpu
/models start 2 128k gpu --dry-run
/models start 2 64k gpu --kv q8_0 --dry-run
/models setup 2 32k gpu --kv q4_0 --gpu-layers 12
```

Setup with a model previews the settings and asks before loading in an interactive terminal. In a pipe it only
previews. The dry run prints the plan without loading, downloading or saving anything. Mason remembers the context,
device and cache settings of the last successful load for each file.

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
failure counts only at the size that started.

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
