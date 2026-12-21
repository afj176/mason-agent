# What fits, and where it runs

How Mason decides which graphics chip a model runs on, how much memory it may use, and how much it needs. The words
and layout are in [models-page.md](models-page.md) and the boards in [mockups-shared-memory](mockups-shared-memory).
The rules are the same on Windows, macOS and Linux. Each platform has one function for each.

Nothing here is a list of chips, brands or models. Mason asks the engine, the system and the file.

## 1. Which devices there are

The engine answers: `llama-server -lv 5 --list-devices` (15 seconds at most). Only stdout and stderr together are read:

```text
ggml_vulkan: 0 = AMD Radeon 8065S (RADV STRIX_HALO) (radv) | uma: 1 | fp16: dot2 | bf16: 1 | ...
Available devices:
  Vulkan0: AMD Radeon 8065S (RADV STRIX_HALO) (163840 MiB, 158200 MiB free)
  CUDA0: NVIDIA GeForce RTX 5090 Laptop GPU (24435 MiB, 23151 MiB free)
```

- A device line is `ID: NAME (TOTAL MiB, FREE MiB free)`. The name may itself hold brackets, so the numbers are matched
  from the end of the line. `(none)` and no lines at all mean the engine can use no graphics chip. RPC, BLAS and other
  entries that report 0 MiB are passed over.
- A failed or timed-out probe is not "no graphics chip". Mason keeps the system reading it had before (section 2).
- The probe is kept per engine file (path, size, time) for the device names. Free memory is read again when a reading is
  due: `nvidia-smi` for an NVIDIA device where it answers, else the probe again, at most every 15 seconds.
- **Shared memory** is true when the engine says `uma: 1` for that device; or the system says so (on Linux the probe's
  total is more than 1 GiB above `mem_info_vram_total` of the AMD card; an NVIDIA device whose own tool reports no
  memory total); or on Apple silicon, always.
- For a shared device, free is the least of what the device reports and the system memory that is available, and total
  the least of the device total and physical memory. The two are the same memory and are never added together.
- **Memory set aside in the BIOS** is the exception. It belongs to the graphics chip and is not in the system's own total
  (a 128 GB computer with 96 GB set aside reports 32 GB). So both limits above, and "the whole model must fit in system
  memory" in section 4, are system memory plus what is set aside: `mem_info_vram_total` less used on Linux, the adapter's
  dedicated memory on Windows. It is 0 on a Mac.

**Names.** `NVIDIA `, `GeForce `, `Quadro `, `AMD `, `Intel `, `(R)`, `(TM)`, `(tm)`, a trailing bracket such as
`(RADV STRIX_HALO)`, and a trailing ` GPU` go. `AMD Radeon(TM) 8065S Graphics` is `Radeon 8065S`: a trailing ` Graphics`
goes only when a model number is left before it, so `AMD Radeon Graphics` is `Radeon Graphics`.

**Which one.** Cards with their own memory come before a shared chip. Among them, the one with the most free memory. When
a model fits wholly on none of them at a size enough for coding and there are two or more such cards from the same
engine backend, they are used together: free and total are the sums, less 1 GiB of free for each card after the first,
and the name is `2 graphics cards`. Mason always tells the engine which: `--device ID` or `--device ID,ID`. With
`--split-mode none` for one device, and the engine's default split for several. On the processor it is `--device none`.

## 2. When the engine can't be asked

No engine yet, or the probe failed: the system's own reading. NVIDIA through `nvidia-smi`; on Linux AMD's
`mem_info_vram_*` plus `mem_info_gtt_*`, counted as shared when the vram total is under 2 GiB or under a tenth of physical memory; on a
Mac the Metal device. The card then says "Checked when it loads" instead of claiming a chip the engine may not be able to use.

A graphics chip the system lists but the engine can't use is **an engine problem, and Mason says so** (board 3):

| What is wrong | Heading | Text | Button |
| --- | --- | --- | --- |
| The engine build has no backend for it | Your engine can't use your NAME | The Vulkan engine can. Models would run much faster. | Get the Vulkan engine (CUDA for NVIDIA on Windows) |
| The build has a backend but lists no device | Your engine can't see your NAME | Update its graphics driver, then check again. | Check again |
| Linux without `libvulkan.so.1` | Your engine can't use your NAME | Install your system's Vulkan driver, then get the Vulkan engine. | none |

If the model would sit wholly on the chip, the text ends "and this model would run at full speed." It is not said on an
Intel Mac, where the engine has no graphics support.

Windows picks the engine to install from the graphics chips Windows lists, not from `nvidia-smi` alone: CUDA for NVIDIA,
Vulkan for any other chip, CPU when there is none.

## 3. What a model needs

`llama-fit-params`, beside `llama-server` in the engine's folder, works out the exact memory in under a second and loads
no weights. It gets the same arguments the start would use:

```text
llama-fit-params -m FILE -c 32768 -ngl 999 -b 2048 -ub 1024 --parallel 1 --device Vulkan0 --fit-print on
Vulkan0 16332 835 1575
Host 469 0 126
```

Each line is a device, then the model, context and compute MiB. What the graphics chip needs is every line but `Host`,
plus the image reader's file size when one is loaded with it. A chip that shares the computer's memory needs the `Host`
part from the same memory, so it is added there. Some models keep over 10 GB of tables on `Host` by design. On the processor it is the `Host` line, plus the reader.

- It runs in the background for the model on the card, one process at a time, for the sizes on show first and then the
  rest. The card shows the header estimate until a figure arrives. It never delays the page or a start.
- Figures are kept in `model-needs.json` in the data folder, keyed by the file (path, size, time), the engine (path,
  size, time), the device, the cache format, the layers and the size. A failure is remembered for the session only.
- A size between two measured ones is worked out along the straight line between them.
- With a figure, the low and high estimates are both that figure. The reserve does not change. Mason's own measured
  starts still come first.
- Without the tool, or for a model that isn't downloaded, the header estimate stays.

## 4. Where it is placed

| The size | Label | Chip | Placement line |
| --- | --- | --- | --- |
| Best, wholly on the graphics chip | Best fit for this computer | Best fit | All on your NAME, full speed |
| None fits wholly; part can go there | Suggested for this computer | Suggested | N GB in system memory, slower replies (own memory) / N GB runs on the processor, slower replies (shared) |
| Runs on the processor | Largest that fits in memory | Largest that fits | Runs on the processor, slowest (just "Runs on the processor" when there is no graphics chip) |
| Nothing fits | Too big for this computer | Too big for this computer | the headline is "Needs N GB" (board 4) |

- **Best fit** is said only of a size that sits wholly on the graphics chip.
- On the processor the size Mason picks is the largest one enough for coding that fits free system memory with the
  reserve, not the coding floor. When part goes to the chip it stays the coding floor, since a larger one is slower.
- **Too big** compares with system memory once. With a card that has its own memory, the overflow must fit in free
  system memory. With shared memory, the whole model must fit in it.
- **How should it fit?** is asked only when there are two answers or more. With one, the placement line says it. When that
  one answer is packing, the line is "All on your NAME, conversation packed tighter".
- On the processor the bar and the memory line show system memory: "61.9 of 182.4 GB system memory".
- Shared memory reads "61.9 of 160.0 GB shared memory", and the sentence under the bar "Your NAME shares this computer's
  memory. Other apps are using 9.6 GB of it." When the size is too big for the chip: "Your NAME can use up to 160.0 GB of
  this computer's memory."
- "This card" is said only of a card with its own memory. Otherwise it is "your NAME".
- Too big for the computer: two lines, "This computer has N GB free for a model" and "It is likely to fail or stop
  responding if you load it", and the button is **Load anyway**, not the accent one.

A remembered size is placed again each time, so a model once put on the processor by mistake moves to the graphics chip.

## 5. macOS

- What models may use is Metal's `recommendedMaxWorkingSetSize` (it follows `iogpu.wired_limit_mb`), not a share of RAM.
  Without Metal it is 60% of physical memory, as before.
- Free also counts purgeable pages, which macOS hands back on request. (Its free count already includes speculative ones.)
- On an Intel Mac the engine runs on the processor: the memory is system memory, `-ngl 0`, and no line mentions graphics.

## 6. Reading the file

NemoChonk-Nano's header is 19.2 MB: 262,144 tokens and 532,391 merges come before its chat template. The old 16 MiB limit
made the file unreadable, so Mason lost its 1M context, its tool calling and its memory estimate together.

- A header may be up to 256 MiB, and an array up to 16,777,216 entries. Long arrays are skipped through a buffer, never with
  a seek for each entry. A chat template may be up to 1 MiB.
- **What was read is kept.** When something later in the header can't be read, the architecture, context and layers
  already found still count. Only a file whose architecture can't be read is unreadable.
- **All chat templates count**: `tokenizer.chat_template` and the named ones (`tokenizer.chat_template.tool_use`), as
  the engine uses the tool one when there is one. A Transformers folder declares them in `chat_template.jinja`,
  `chat_template.json` or `tokenizer_config.json` (`chat_template`, a text or a list of named ones).
- **Thinking** is declared by `enable_thinking`, `reasoning_effort`, `thinking`, `<think>`, `reasoning_content` or `[THINK]`.
- **An empty list of effort levels is not "doesn't think".** llama.cpp sends `reasoning_effort_levels: []` for a model that
  thinks but has no levels to choose from (Gemma 4 does). Only a level other than `none` says it thinks; an empty list
  leaves what the file declared. An answer saved by an earlier version is read the same way.
- **The companion file says what it reads**: `clip.has_vision_encoder` and `clip.has_audio_encoder` in its header. A file
  that has only an audio encoder reads audio, not images. One that says neither reads images, as before.
- What a file declared is saved between runs. A file that was saved without its template by an earlier version is read again.
- **"Doesn't say" is only for a file that was read and is silent.** A file Mason couldn't read says "Couldn't read what it
  can do", and the running engine's answer (`chat_template_caps`) replaces it after the first load.

## 7. Large contexts

1M is an ordinary size. It is offered whenever the model declares it, is the best fit when it fits, and carries no warning
or question of its own. A load may take five minutes and one more for every 5 GB of the file, so a large model on a slow
disk is not stopped while it is still loading.
