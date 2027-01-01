# Model pages: builds, slow lines, exact fits and other apps

What changed on **In use** and **Discover** in the round approved on 31 December 2026, and why. The boards are the
spec for layout, order and words; this page has the rules behind them. [discover.md](discover.md),
[models-page.md](models-page.md) and [model-fit.md](model-fit.md) still hold for everything not said here. The rules are the
same on Windows, macOS and Linux and in the terminal, and share the examples in `shared/discover/rules.json`.

What was wrong:

- After a build was picked it was hard to see that another could be. On **In use** there was no way at all, and "Other
  sizes" meant the context.
- A list of files that couldn't be read was kept for a day as "No build to run yet". At 5% failed requests, 3 of 24 models lost their
  builds that way. Linux also didn't follow a repository that was renamed, and offered importance files as builds.
- A search said that nothing matches while it was still being asked, or when Hugging Face hadn't answered.
- The fit of a model that isn't here was an estimate: over 120 readings it was above the engine's figure by 1.9 GB (middle value),
  and by 5.2 GB at most.
- Nothing said how much of a "doesn't fit" was other programs.

## 1. Choose a build

**Everywhere a build is chosen it is the same list**: on a model's page, in the search's preview and on the card. One row for
each build, smallest first: a round mark, the build's name, a tag, its size and what fits. The chosen row is tinted with an accent border.

- **The rows** are the ladder: Smallest, Smaller, Best fit, Sharper, Sharpest (discover.md, section 3). A build that was picked, or is on this
  computer, stands among them in its place without a tag. **Show all 16 builds** opens the rest in place, and **Show
  fewer** closes it. With nothing that fits, "Best fit" reads "Closest fit".
- **Picking never moves a row.** The ladder goes round the best fit, not round what was picked.
- A build that is here but isn't in the repository (any more) is in the list too, once. When the repository has a newer file of the same
  name, the one that is here stands in its place. What is here is judged with the card's own
  figures, so both pages say the same.
- **The size** of a build that is here is what it takes on this computer's disk: its file, and the image reader when that is here too. In use, Discover,
  Files and the terminal all show this one number. A build that isn't here shows its whole download. In the totals of Files an image reader
  that two builds share counts once.
- Until a build is picked, the one that is here is chosen: the one that is running, or of several here the best fit among them.
- A repository of builds that was asked for by its name or link shows its own builds, not those most people get.
- **What fits** is "256K context", or in amber "Slower", or in red "Too big". A build that is here says so at the end of its row
  in green: "In use" or "On this computer".
- Beside the heading: "Bigger files give sharper answers".
- Under the rows, who made them and how Mason knows:

| Words | When |
| --- | --- |
| From Unsloth. Worked out by your engine, nothing downloaded. | The engine gave the figures (section 4) |
| From Unsloth. Worked out from the file on Hugging Face. | Only the file's header was read |
| From Unsloth. Reading the file on Hugging Face… | It is being read |
| From Unsloth. Estimated from the file's size. | It couldn't be read |

### On a model's page

The builds are on the left, the result on the right, side by side in a wide window and in that order in a narrow one. The
result has the label ("Best fit for this computer", or "Your choice" when another build is picked), the headline, the three lines, the
bar, and one wide button that names what it gets: **Get NVFP4, 18.5 GB**. **Back to the best fit** is under it while another build
is picked. There is no **Get** at the top of the page. A build that is here has **Use this model** or **Open it**. While it downloads,
the button's place has the bar, the words of the queue and **Pause** (or **Resume**, **Retry**) and **Cancel**.

Below: "From the maker" on the left; "How it scores", "Made from it" and "If you like this" on the right.

### In the search's preview

The same rows, lower, with **All 26 builds** beside the heading, which opens the model's page with every build in view. Under them **Get
Q4_K_M, 15.8 GB** and **See details**. The fit is a headline and one line. "Why it's first" is gone: with two groups
there is no one first.

### On the card (In use)

- Under the model's name a second button: "Build  **Q4_K_M**  17.2 GB ⌄", and beside it "2 of 10 builds are on this computer".
  Until the list was read it is "2 builds are on this computer", and nothing for one. It takes the place of the line with the quant and the size.
- It opens the same list with every build, and at the foot "Picking one doesn't stop the model that is running." (with none running
  "Picking one doesn't load it yet.") and **See it in Discover**.
- Mason asks Hugging Face for this list when the button is pressed. What it asks once a day is in section 7. The repository is the one the file came
  from; a file without one is looked for in the day's list, the search and the opened models by its name. Without a
  repository the list has the builds that are here, and the link is **Find it in Discover**.
- **Picking a build that is here** puts it on the card. When another build of the same model is in use:
  the state line is "Q4_K_M is in use", the label "Your choice", the buttons **Switch to IQ3_XXS** and **Keep Q4_K_M**, and the
  sentence under the bar "Q4_K_M keeps running until you switch. Mason unloads it first, then loads IQ3_XXS."
- **Picking one that isn't here** shows it the same way before it is downloaded, with **Get IQ3_XXS, 12.3 GB** and
  **Keep Q4_K_M**.
- **"Other sizes" is now "Context size"**, with **All 7 context sizes** and **Custom size**.
- A Transformers folder has no builds and keeps the line it had.

## 2. Reading on a slow line

**"Couldn't read" is never "there is none".** A model whose list of copies or files didn't arrive is *unread*. Only an
answer from Hugging Face can say that there is no build.

- A request that gets no answer is tried once more after a second, when it failed within 20 seconds. "Not there" and "not open to you" are answers. Asking to wait
  stops the reading, as before.
- **An unread model is kept as unread** in the day's list (`Unread`), and so is one of which something else is missing (`Missed`: its words,
  its maker's page). Only those are read again the next time Discover or the model is opened, and one that answers worse than before
  doesn't take its place. A search with something missing is not kept.
- A list where it couldn't be read which repositories belong together (`Loose`) is read again after an hour instead of a day. One kept by an earlier
  Mason is read again at once.
- A repository Hugging Face no longer has says "OWNER/NAME isn't on Hugging Face any more."
- **Renamed repositories** are followed (307 and 308 too), on every platform. Files that aren't a model (image readers, `mtp-`, importance
  files, speed helpers) are never offered as builds.

**The page keeps its shape.** Everything already known is shown: the name, the maker, the words, the scores.

| Where | While it is read | When it failed |
| --- | --- | --- |
| Builds | Five quiet rows, a spinner, "Reading the builds on Hugging Face." After ten seconds: "This is slower than usual, Mason keeps going." | "Mason couldn't read the builds" / "Hugging Face didn't answer. There are probably builds, Mason just hasn't seen them yet." **Try again**. Under it: "Mason also tries again by itself the next time you open this page." |
| The result | "Working out the fit", quiet lines, a **Get** that can't be pressed | "Fit for this computer" / "Not known yet" / "Mason works this out as soon as it has read the builds." |
| A card or a row | "Checking the fit…" in grey | "Couldn't read its builds" in grey |

**The first list of the day** shows models as they arrive: "Reading today's list, 9 of 24 models" with a thin bar, cards where models
are and quiet ones where they aren't yet. The order may still change until all are there, so the spotlight stays on its model. An earlier
list stays on screen until the new one is whole. A part that comes later ("If you like this") holds its place while the builds are read.

**Nothing blinks.** The pages change in place: only words and parts that differ are swapped. A reading of the memory that moved by less
than a quarter of a gigabyte (half for system memory) is the same reading.

## 3. Search

There is no search button. Typing searches.

1. **At the first letter** the matches on today's list are there, under **On today's list** with their number.
2. **More on Hugging Face** follows under them with a spinner, "Searching…" and three quiet rows, and there is a spinner in the box. Mason asks after
   a pause of 0.7 seconds, or at once with Enter. One letter is only asked for when nothing on today's list has it.
3. **The answer** takes the place of the quiet rows. Nothing above it moves. Models that are on today's list aren't repeated.

- An OWNER/NAME that is pasted opens that model. Typed by hand it is searched for: that very repository, or when there is none the models
  Hugging Face finds by the same words.
- New words end the search before them at once. An answer to other words is never shown.
- **Close to what you asked** comes last, once Hugging Face answered or failed.
- **No answer**: "Hugging Face didn't answer" / "There may be more models with this name. The ones above are from today's list."
  (with none above: "Mason couldn't look any further than today's list.") **Try again**. An answer from earlier is shown instead when there is one.
- **Nothing found** is said only after an answer: "No model is called “quasar 900b”" / "Mason searched today's list and all of Hugging Face.
  Check the spelling, or search with fewer words." With filters only: "No model has all of that" / "Mason looked at today's list and
  what is trending on Hugging Face." Buttons: **Clear the search** and, with one filter, **Search without “Fits this
  computer”**, with more, **Search without the filters**. Then four cards of **Trending this week**, "While you're here".
- The box has a × while there is something in it. Esc clears it too.

## 4. Exact fits before a download

`llama-fit-params` needs a file's header and its length, not its weights. So Mason asks the engine about a model that
isn't here:

1. **The header** of the smallest build is read, as before (about 11 MB, once for each shape of model). What arrives is written to a stand-in file in `fit-check` in the
   data folder, which is then set to the length of the real file without taking that room on the disk (a sparse file). A split build has one for each part.
2. **The engine** works out what it needs, with the very arguments of model-fit.md, section 3: at the smallest size, at 128K and at the most the
   model holds. The sizes between lie on a straight line. The stand-in is deleted at once.
3. **Every other build** of the repository needs the same context and working memory; only its weights differ. They are the sum of
   its own list of tensors, which is the engine's own figure to the megabyte. That list is about 80 KB: Mason asks
   for the part of the file where the first build had it, from 8 KB before to 16 KB after, and looks for the name of the first tensor. The list is whole when its last tensor ends where the file does. When it
   isn't found, or isn't whole, the weights are worked out from the file's size, as before.

Checked on 7 models (whole and split) at 16K, 32K and 128K: the same figures as for the real file, to the megabyte. Between measured sizes the straight line is off
by 0.13 GB at most.

- The day's list asks for each model's header and the list of its best build, after it is on screen, three at a time. After about a
  minute it begins no new one; the rest waits for the next time. What was read is kept also when nobody waits any more. A search for six models at
  most; the preview and the page for every build in view.
- Figures are kept with the shape (`discover-shapes.json`, `model-needs.json`), by backend and batch size, for 30 days. The files are never kept. What a Mason that was stopped left there is
  deleted the next time, when it is older than an hour: another one may be asking. Model folders are never looked for there.
- When the disk can't make a sparse file, no engine is installed or it can't answer, the estimate from the header stays, and the page says "Worked out from the
  file on Hugging Face."
- A model on this computer is still measured from its own file, whether it is on the card or not (model-fit.md, section 3).

## 5. Nothing else open

A model can be too big only because other programs hold memory. Mason tells, and leaves it there: it never says to
close anything. **It is only said when the answer changes**: another build, another context, or fits instead of not.

**What "nothing else open" is**: the least that other programs have held since Mason was installed, for each graphics chip and for system
memory. So the system itself is still counted, and nothing is guessed.

- Mason learns it from every reading of its own, as it was measured. A model it loaded is still in it, which can only make the value larger, never the
  least. A value counts once it was seen twice in a row (the larger of the two), so one odd reading changes nothing.
- It is kept in `least-used.json`, which the app and the terminal share: `{"Devices": {"ID|NAME|TOTAL": MiB}, "System": GiB}`.
- The reading "with nothing else open" is the one there is, with what other programs hold above that least given back.
  Everything else (the models that stay, the reserve, the rules of what fits) is the same, so it is the same function with another reading.
- Under half a gigabyte of graphics memory and two of system memory there is nothing to say.

A hollow ring ○ in the accent colour marks everything that is about "nothing else open".

### On a model's page and in the preview

- The rows have two columns, "Right now" and "○ Nothing else open", when any row in view differs. The tags are "Best fit now" and "Best
  alone" when they are two builds.
- In the preview, and on a model's page that is too narrow for them, there is one column, for what Discover is showing. What is here
  then stands where the tag would.
- The label is "Best fit right now". Under the bar: "Other apps are using 8.2 GB of graphics memory." and "○ With
  nothing else open: **NVFP4, 256K context**" (the build is left out when it is the same). There is one **Get**, for the build that is picked.

### On the card

- The same line under the bar, and the label "Best fit right now". A context size that only fits then says "Fits with nothing
  else open". The card is about loading now, so everything else on it is as it is right now.

### On Discover

- The computer's name on the right reads "RTX 4090, 15.8 of 24 GB free" instead of "24 GB graphics memory" when the answer changes. On
  Discover it is then a button that opens **Show what fits**: "Right now / 15.8 GB graphics memory free / **9 of 24** models
  fit" and "With nothing else open / 23.2 GB graphics memory free / **17 of 24** models fit"; two bars, "Graphics memory: other apps use 8.2 of
  24.0 GB" and "System memory: other apps use 41.6 of 64.0 GB"; and "“Nothing else open” is the least your other apps have used since Mason was
  installed, so Windows itself is still counted." (macOS, Linux.) A chip that shares the computer's memory has one bar.
- **With nothing else open** changes all of Discover: the spotlight, the cards, the search, the filter **Fits this
  computer** and the build that is shown first. The button reads "○ Nothing else open, 23.2 GB free", and a line under the
  filters says "○ **Showing what fits with nothing else open.** Other apps are using 8.2 GB of graphics memory right now."
  with **Show right now**.
- A model that sits the same way right now keeps its green dot. One that doesn't has the ring, and what it is now in grey: "○ 256K context
  64K right now", "Slower right now".
- On a model's page the result is then the one with nothing else open: "Best fit with nothing else open", and under the bar "Right now: IQ2_M, 64K context".
- It lasts until Mason is closed. When there is nothing to give back any more it goes back to right now by itself.

## 6. Terminal

`/discover N` has the builds as a list, the best fit marked. `/discover N builds` and `mason discover OWNER/NAME builds` list every one:

```text
Builds
  IQ2_XXS    12.8 GB   512K context  smallest
  Q4_K_XL    17.8 GB   256K context  smaller
› NVFP4      18.5 GB   256K context  best fit
  Q5_K_M     21.3 GB   64K context   sharper
  Q8_0       31.7 GB   slower        sharpest
  16 in all, from Unsloth. /discover 2 builds lists every one.

/discover get 2 gets the best fit   /discover get 2 q5_k_m gets another
```

- With a different answer for nothing else open there are two columns, "right now" and "nothing else open", the tags "best fit now" and
  "best alone", then "Other apps are using 8.2 GB of graphics memory." Where there is no room for two columns there is one, and
  under the fit "With nothing else open: NVFP4, 256K context".
- The day's list then has "RTX 4090, 15.8 of 24 GB free" at its top, and at its foot "9 of today's 24 models fit right now, 17 with nothing else open."
  when the two numbers differ.
- The terminal waits for the figures: a line says "Reading today's list on Hugging Face" and then "Working out what fits, 9 of 24 models", for a minute at most.
- Unread: "Mason couldn't read the builds. Hugging Face didn't answer." and "/discover 7 tries again".
- A search prints **On today's list** as soon as their fits are known, then **More on Hugging Face** with "Searching…" until the answer. No match: "No model is called “quasar 900b”." / "Mason
  searched today's list and all of Hugging Face." No answer: "Hugging Face didn't answer. There may be more than today's list has." / "/discover qwen3 tries again".
- The full-screen browser has the same groups, rows, columns and words. It reads the memory again every four seconds, and `r` tries again. `/models builds
  [NUMBER]` lists the builds of the model in use, or of that one, and `/models` says "With nothing else open: 256K context" under the memory line when it differs.

## 7. A newer version of a model that is here

Makers replace their files: the same repository, the same file name, other contents. Unsloth's Dynamic 3.5 did that to half of the
builds of a model, and in each of them only one of two parts changed. Mason tells, and gets only what changed.

**Asking**

- Once a day for each repository, while Models is open, four at a time. The request names the repository and nothing else: it goes without
  the user's Hugging Face key. Only an answer that really came from Hugging Face counts, with every file in it: never a list Mason kept, and
  never the builds as Discover shows them, which leave out files too small to be the model.
- Not at all when **Check for updates** is off, and then nothing is shown either.
- No answer is silent, and tried again after an hour. A repository that is gone or closed has no newer version.
- What was read is kept in `model-updates.json` in the data folder, which the app and the terminal share:
  `{"Version": 1, "Repositories": {"owner/name": {"Checked": …, "Files": [{"Path", "Size", "Hash", "Lfs"}]}}}`.

**What counts as newer**

- The very build that is here has a part with another size or hash now, or a file that was downloaded with it has changed. The same build that is split
  another way counts. Another build, or a file that was added beside it, doesn't.
- A file in the Hugging Face cache: its size differs, or the hash its name there stands for.
- A model whose file can't be traced to a repository never has one. Neither has a model whose newer version is here already.

**Words**

| Where | Words |
| --- | --- |
| The card, a model's page, Files (under the name) | **Newer version available**, and **Update, 9.7 GB**: what has to be downloaded |
| The same for a file of another program | **Get it, 20.6 GB**. The file that is here stays, the newer one is a model of its own. |
| What the button does | "Only what changed is downloaded. It takes the place of the one you have." |
| On its way | "Newer version: 3.1 of 9.7 GB · 2 min left" |
| It stopped | "The newer version stopped downloading", with **See why** |
| Windows, while the model is loaded | "Newer version downloaded. Mason puts it in place when you unload the model." |
| macOS and Linux, after updating a model that is loaded | "The newer version is used the next time you load this model." |

**Updating**

1. The repository is read once more, so an answer from this morning can't start the wrong download.
2. Only changed files are fetched, beside the ones that are here. Unchanged ones are checked against their hash; a damaged one is fetched too. The
   progress counts only what is fetched.
3. When everything is there and checked, the new files take the old ones' place together. Until then the model that is here stays whole and can be used.
   When Mason was stopped halfway, macOS and Linux finish the change the next time, and Windows puts the old one back and can take it up again. A model never
   has parts of both.
4. The path stays, so settings, the context size and the connection stay too. Files the user put in the folder stay.

- **Cancel** leaves the model that is here as it was. Deleting the model cancels its update.
- Windows can't replace a file that is open, so the update waits until the model is unloaded. macOS and Linux replace it at once, and
  a model that is loaded keeps running from the old file until it is loaded again.

**Terminal**: `/models` and `/models library` have a line "Newer version available  /models update 3 gets it, 9.7 GB". `/models update
[NUMBER|NAME]` gets it, after asking. Without a name it takes the model in use, or the only one that has a newer version, and lists them when there are several. It says "Your models are up to date."
only when Hugging Face said so within the day, and otherwise why it doesn't know.
