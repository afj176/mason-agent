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
  **Discover models** and **Open Models** on the right.
- **New and fits**, above the footer, when [Discover](discover.md) has a newer model that fits and scores higher on code.
- Models served by a connected server (LM Studio, Ollama and others) are in the list too, under **Connected**. Picking
  one uses it and leaves the models Mason loaded alone.

## Models page

Four tabs at the top: **In use**, this page; **Discover**, which finds new ones ([discover.md](discover.md)); **Files**; and
**Engine**. They stay in the same place on all four, and two of them carry news (see [Files and Engine up front](#files-and-engine-up-front)).
The dropdown's **See all in Discover** and **Find a model** open Discover too.

One column, 880 wide, centred. A single card, top to bottom:

1. State line: "Not loaded", "Loading", "Ready", "Not loaded · NAME is running" or "Loaded · NAME is in use".
2. The model name as a dropdown button, then a second one for its build, "Build **Q4_K_M** 17.2 GB", with how many builds are here
   ([model-pages.md](model-pages.md) §1), then what it can do: Calls tools, Thinks, Reads images.
   A missing ability reads "Can't read images" with **Show ones that can**. A file that declares nothing says so.
   The bear on the right follows the state (choosing, loading, running).
3. **The size in view**, on the left, with the buttons on the right. A small label, a large headline and three lines:
   - Label: "Best fit for this computer" while the best fit is chosen, "Your choice" for any other size, "Suggested for
     this computer" when nothing fits wholly on the graphics, or on the processor when a larger size would fit too,
     "Largest that fits in memory" on the processor when none does, and "Too big for this computer" in red.
   - Headline: "64K context".
   - Coding: "Enough for coding sessions", or "Small for coding. Short chats only." A model that was squeezed too far says
     "Squeezed too far to follow instructions. Try a 4-bit size." at every size ([repeating-replies.md](repeating-replies.md) §2).
   - Placement: "All on your RTX 5090 Laptop, full speed", "1.3 GB in system memory, slower replies" or
     "Runs on the processor, slowest".
   - Memory: "23.8 of 23.9 GB graphics memory", "61.9 of 160.0 GB shared memory" when the chip shares the computer's
     memory, or "61.9 of 182.4 GB system memory" on the processor.

   A size too big for the computer shows "Needs 247.1 GB", what is free, and a quiet **Load anyway**. When the engine
   can't use the graphics chip, a notice above the size says so with the button that fixes it. What fits, and how
   Mason knows, is in [model-fit.md](model-fit.md).
4. **The memory bar**, one slim bar: other apps, the model, its context, then any other loaded model. A sentence
   appears under it only when there is something to say: other apps are using graphics memory, another model is
   loaded ("Both together: N GB, which fits." or "which doesn't fit."), or part of this one goes to system memory.
   It never reports zero of anything. When the answer would be another one with nothing else open, one more line says which
   ([model-pages.md](model-pages.md) §5).
5. **Context size**, with "Coding sessions need 64K or more" on the right (the number is the coding floor, below).
   Four chips, each a size and one line: "Best fit", "Ran here before", "Short chats only", "Fits",
   "Just fits" (it fits with little room to spare), "Slower: 1.3 GB too big" ("1.3 GB too big" on a Mac) or, on the last chip, "Most this model holds". When the model has more sizes than the
   chips show, two links sit under them: **All N context sizes**, a list of every size with its memory and the same line, and
   **Custom size**, a box that takes `48k`, `200000` or `1m`.
6. **How should it fit?** Only when the chosen size is too big for graphics memory and there are two answers:
   "128K is 1.3 GB too big for this card. How should it fit?"
   - **Put 1.3 GB in system memory** (the default): "Full accuracy. Replies are slower."
   - **Pack the conversation tighter**: "Stays on the graphics card at full speed. Very long sessions can lose a
     little accuracy." Offered only when packing makes the size fit and the engine supports it.

   When the chip shares the computer's memory the first answer is "Run 1.3 GB on the processor", and the question names
   the chip. On a Mac the second answer is **Load it at full accuracy anyway**.

   The answer updates the headline lines and the bar at once. There are no **Run on** or **Context memory** menus.
7. "Mason places the model for you and remembers your choice for NAME." and the buttons:

| State | Buttons |
| --- | --- |
| Nothing loaded | **Load model** |
| This model in use | Test speed, Unload |
| In use, settings changed | **Reload at 32K**, Test speed, Unload |
| Another model in use | Load alongside, **Switch to this model** |
| Loaded, not in use | Unload, **Use this model** |

**Test speed** asks the model in use for one short reply, the same request on every platform, and keeps the speed its
server reports with the model's record (`model-records.json`, `models[key].speed`: `tokensPerSecond` and `at`). The
last reply of every coding run is kept the same way. Only the server's own timing of the writing counts: a server that
gives none leaves the record as it was, and Test speed then says "It answered, but didn't say how fast."

The card shows the speed beside the state, "Ready · 131 tok/s", and "Ready · testing speed" while the test runs. Files
and the terminal show the same number, and it is still there after a restart. Nothing else on the page changes while
the test runs, and the model in use is never swapped for it.

Below the card, two live panels: **Files** and **Engine**, described next.

The dropdown lists every model on the computer with the context that fits and its size. Its box filters that list and
searches Hugging Face. Results appear under "On Hugging Face" with **Get · N GB**, or **Downloading**. Picking a model
here only selects it. Nothing loads until you press the button. A Hugging Face result opens on the same card before it is
downloaded (model-fit.md, section 9); only **Get** downloads it.

## Files and Engine up front

The boards are in [mockups-files-engine](mockups-files-engine) (in-use, files, engine, states). They are the spec for layout,
order and words. The tabs, the panels, the two pages and the terminal read one shared state, so they never disagree.

**News on the tabs**, one short word beside the name, in the accent colour, or amber where marked:

| Tab | Says | When (first that is true) |
| --- | --- | --- |
| Files | `Stopped` (amber) | A download needs attention |
| Files | `52%` | Something is downloading: received of total over all running and waiting downloads |
| Files | `Paused` | Only paused downloads are left |
| Engine | `Fix` (amber) | The engine can't use the graphics chip that is there |
| Engine | `Working…` | An engine is being installed or set up |
| Engine | `Set up` | llama.cpp isn't installed |
| Engine | a dot and `Update` | A newer llama.cpp is out |

**The Files panel**, top to bottom:

1. Folder icon, **Files**, "3 models · 53.8 GB", and **Add folder** on the right. While the first look runs with nothing found yet
   the line is "Looking for models…"; with none it is "No models yet".
2. The first unfinished download, when there is one: name, "9.6 of 18.4 GB · 3 min left" (no speed) and its bar. One that stopped
   shows its reason in amber with **Retry**, a paused one **Resume**. While Mason waits to try again by itself the line says
   why and how long: "Connection lost. Trying again in 8 seconds.", "Hugging Face asked Mason to wait. Trying again in 5
   minutes." ([review-fixes.md](review-fixes.md), section 21). Others are counted: "and 2 more".
3. A disk notice, only when it is true. *Left* is the free space of the download folder's disk minus the bytes still to come.
   - Left is below zero: "Not enough room on C: for this download" / "It needs 3.2 GB more."
   - Left is less than the middle size of the runnable models here (of an even number, the smaller of the two): "3.1 GB left on C:" /
     "Most of your models are bigger than that."
   The button is **Free up space** and opens the Files tab. On macOS and Linux "on C:" is "on this disk".
4. Up to two models that run here and aren't on the card, the most context that fits first, then the larger file. Name, dot and
   "Up to 128K", size and **Choose**, which puts it on the card. It loads nothing. A disk notice takes the place of these rows.
5. A hairline, then "18.7 GB free on C:" ("… when this is done" while downloading) and the link **All files and folders**.

With no models the panel says "Get one that fits this computer, or add a folder you already have." with **Find a model**.

**The Engine panel**, top to bottom:

1. Chip icon, **Engine**, "What runs your models", and a state on the right: **Working** (green dot) when llama.cpp is installed and
   nothing is wrong, **Slow** (amber dot) with the graphics problem, **Cancel** while something installs, otherwise nothing.
2. At most one notice, the first that is true: the graphics problem, "Not using your RTX 5090 Laptop" / "Models run on
   the processor." with **Fix it**, which does what the card's button does (**Check again** when that is what it says); the install
   in progress, "Downloading llama.cpp b13368", "Your models keep working" and its bar; "llama.cpp isn't set up" / "It runs GGUF files." with **Set up**; "llama.cpp b13368 is out" / "You have
   b13034 · CUDA" with **Release notes** and **Update**.
3. Rows: **llama.cpp**, "b13368 · CUDA · up to date" (left out when a notice already names it), **Graphics**, "RTX 5090 Laptop, in
   use" or "Processor only"; **Transformers**, "Ready" or "Not set up" with **Set up**; **Other servers on this PC** ("on
   this Mac", "on this computer"), their names or "None found" with **Look again**. **Set up** opens the Engine tab. The search for servers
   runs once when the panel is first shown; it only asks this computer.
4. A hairline, then "Checked today" (nothing for an engine the person chose themselves) and the link **Engines, connections and log**.

The two panels are side by side and equally high, and stack when the column is narrower than 700. A moving download changes its
words and bar in place: switches, buttons and rows are never made again for it.

**The Files and Engine tabs** are the pages below with the tabs at the top in place of "‹ Models / NAME". Files has **Filter** and
**Add folder** at the right of the tabs, under them when there is no room. Engine names the graphics there, as In use does, and starts
with the graphics problem, in the card's words, and the update notice when there are any. Connections, one level down, keeps its way back.

**In the terminal** `/models` ends with the same two lines, in the same words:

```text
  Files · 3 models · 53.8 GB · 18.7 GB free on C:             /models library
  Engine · llama.cpp b13034 · CUDA · b13368 is out             /models runtime
```

A disk notice or a graphics problem replaces the end of its line, in amber.

## Sizes, best fit and the coding floor

Nothing here is a fixed list. Each platform has one function for each rule below, and every screen and the terminal
call those functions.

- **Sizes come from the model.** They double from 2K up to the context the model declares, and the declared size is
  always the last one, whatever it is (200K, 1M, 4M). Mason sets no upper limit. A model that declares nothing gets
  sizes up to 32K, and **Custom size** still takes more.
- **Labels.** Below a million: `16K`, `128K`, `200K`. From a million: `1M`, `2M`, `1.5M`. A size in whole decimal
  thousands or millions is shown as one (128,000 is `128K`, 1,000,000 is `1M`); any other size counts in 1,024s
  (131,072 is `128K`, 262,144 is `256K`, 1,048,576 is `1M`), to one decimal from a million.
- **Typed sizes.** `k` is 1,024 and `m` is 1,048,576. A typed size whose label matches the model's declared size
  means the declared size, so `1m` on a model that declares 1,000,000 is 1,000,000.
- **Fit never goes backwards.** When a size is known or estimated to fit, every smaller size fits too. A smaller size
  is never shown as tighter than a larger one.
- **Best fit** is the largest size that is enough for coding and is known or estimated to sit wholly in graphics
  memory. With none, it is the smallest size that is enough for coding, when that just fits: little room to spare is
  better than too little context to work with. With none, it is the largest size that sits wholly in graphics memory.
  With none of those either, it is the coding floor, with the overflow in system memory. It has no ceiling of its own.
  The lists of models say the same: "Just fits at 16K", not "Up to 4K".
- **The coding floor** is measured, not written down: the size of Mason's own instructions and tool descriptions for a
  code session, times four, rounded up to the next size. A size also counts as enough when Mason's record shows
  coding runs finishing there without running out of room, and as too small when they mostly ran out.
- **The four chips** are the best fit, the size below it, the size above it and the most the model holds. Duplicates
  drop out and the nearest remaining sizes fill in. A size chosen from **All context sizes** or **Custom size** takes the place
  of the neighbour nearest to it.
- **Placement is automatic.** A size that fits goes wholly on the graphics card. One that doesn't keeps as many layers
  on the card as fit and puts the rest in system memory, or packs the conversation (`q8_0`, then `q4_0`) when the
  person picks that. On a Mac nothing is split: the question offers packing or loading it as it is, and a size that is
  still too big says "Too big for this Mac".
- **One number.** The question, its first answer, the placement line and the sentence under the bar all give the
  amount that will really go to system memory.
- **System memory is checked too.** When the part that would go to system memory is more than the system memory that
  is free, the first answer is not offered. If packing makes the size fit on the card, Mason packs it, says so on the
  placement line and asks nothing. Otherwise the chip reads "Too big for this computer"
  ("Too big for this Mac") and the card says what the model needs. **Load anyway** stays; Mason says what happened if the
  load fails. Memory the chip shares with the computer is counted once.
- **Just fits.** A size whose lower estimate fits but leaves no reserve reads "Just fits" on every platform. It loads
  wholly on the graphics card with no question. It is the best fit only when no size that is enough for coding fits
  with the reserve. If it fails to start, Mason steps down as it does today and says so, and that size is not picked again.
- **A model Mason can't estimate** from its file is judged by the rough estimate from its size that the downloads
  list already uses, plus the record: sizes that started fit, sizes that failed don't. With no memory reading at all,
  nothing is said to fit and the best fit is the coding floor.
- **A custom size** above what the model declares is refused with "NAME holds up to 1M."

The terminal's `--kv`, `--gpu-layers` and `cpu` choices stay for people who want to place a model by hand. A model
loaded that way shows what was chosen in the placement line.

## Files

Folders on the left: All models, Mason's folder, then each folder you added, with counts and sizes. Below them, where new
downloads go, the switch for the usual places and **Check again**. **Add folder** is at the top right. A chosen folder
offers **Show in File Explorer** (or the platform's file manager) and, for folders you added, **Stop looking here**.

**The list is kept** in `model-list.json`: it is shown at once when Mason starts, while the folders are checked again, and
the check decides what stays. A model whose parts, sizes and times are the same isn't opened again, in the app or the
terminal; an image reader that was added beside it counts as a change. Folders that are no longer chosen are left out.

On the right, downloads in progress with Pause and Cancel, then every file: Model, Reads images (Yes, No or Doesn't say),
Context that fits, Speed and Size. Speed is the one measured here, or "Not measured". The row menu holds Details, Show in
folder and Delete. Files Mason can't run stay in the list and say why. Vision files that load with a model are counted in one line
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
| `/models search TEXT` | Find other builds |
| `/discover [TEXT]` or `mason discover` | [Discover](discover.md): what is new and fits, and search in plain words |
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

A size is any size up to what the model declares: `32k`, `200000`, `1m`. A larger one is refused with
"NAME holds up to 1M." The preview prints the best fit and, for a size that is too big for the graphics card, the
ways to make it fit with the flag for each.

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
are approximate. Once llama.cpp has worked out a size itself, its figures replace this estimate
([model-fit.md](model-fit.md)). On macOS the comparison uses the memory Metal advises, which CPU and GPU share.

For the tested Inkling 2 Mini GGUF, blocks 6 through 17 repeat three times. Eight global layers retain 128K
tokens each. Forty local layers retain 2,048 cells each with a 1,024-token window and 1,024-token microbatch.
With eight KV heads and 128-wide FP16 keys and values this yields 4,096 MiB of global cache and 320 MiB of
window cache. A single-slot llama.cpp b13034 CUDA launch confirmed those allocations. The measured startup
delta of 21.67 GiB includes memory outside the KV cache. Filling the context, concurrent workloads, different
runtimes and other cache formats can change the result.
