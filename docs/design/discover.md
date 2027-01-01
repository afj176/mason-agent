# Discover

Finding a great model should not need a name to type. Discover shows what is new and good, says what will run well on
this computer, and searches in plain words. It is part of Models in all three apps, and `mason discover` in the terminal.

Everything on it is read live from Hugging Face or worked out on this computer. There is no list of models, makers or
scores in Mason. [models-page.md](models-page.md) still describes the model in use, [model-fit.md](model-fit.md)
what fits, and [model-pages.md](model-pages.md) how a build is chosen, slow lines, the search as it is typed, and what fits with nothing else open. The rules below have shared examples in `shared/discover/rules.json`. Each platform's tests run them.

## 1. Where it is

- The Models page has tabs beside its title: **In use** (the one-model card), **Discover**, **Files** and **Engine**. The
  computer's graphics are named on the right. Ctrl F (Cmd F on a Mac) goes to the search box.
- The title bar's model list ends with **Discover models** on the left and **Open Models** on the right.
- With no models on the computer, **Find a model** opens Discover.
- The dropdown on the card still filters and searches. **See all in Discover** opens the same words there.
- Mason asks Hugging Face when Discover or a search is opened, and once a day on the Models page for newer versions of the models that
  are here ([model-pages.md](model-pages.md), section 7), never at start. The title bar only shows what was
  read before.

## 2. One card per model

Hugging Face lists every copy. Mason groups them.

- **The model** of a repository is found by following its `baseModels` upwards while there is exactly one. It stops at a
  repository with none or several, and at a fine-tune of a model by the same owner (Qwen3.5-9B is its own model, not a
  copy of Qwen3.5-9B-Base), unless its name only adds a precision (`qat-q4_0-unquantized`). At most six steps; a loop ends it.
- A search for a name stops earlier: at the first repository whose name has every word that was typed. A fine-tune
  someone asks for by name is its own card. When the words name the owner (`swarm` finds `smoll-swarm/…`), it stops at that
  owner's repository unless it is a plain copy of the model above.
- Chat models only: the task is text, image, audio or any-to-any to text, or isn't given.
- Speed helpers (draft models) only make another model faster. They are never a model here.
- **Trending** is the sum of the trending scores of everything grouped under the model.
- **A file under 0.7 bits for each parameter** isn't the model but a helper lying beside it, so it is no build.
- **Downloads** are those of the last month, the model's own and its 20 most downloaded builds' together: most people get a
  build, not the original.
- **The name** is the repository's name with `-` and `_` as spaces, without `GGUF`, `it`, `Instruct`, `hf` and the
  active-experts part (`A3B`) and the precision it was saved in (`BF16`): "Qwen4 35B". The size is left out beside a name
  that has it. Two different models in one list that would read the same keep their full names.
- **The maker** is the owner's display name and picture from Hugging Face. Without a picture, its first letter.
- **What it says about itself** is taken from the maker's own page, in whole sentences: the first that starts
  with the model's name and says what it is, else the first real paragraph.
  Mason writes no praise of its own.
- **Can do** (calls tools, thinks, reads images, hears audio) is what the files and the page declare.

## 3. Which build

- Builds are the GGUF repositories made from the model. Mason takes the most downloaded one that is a plain copy: its name
  is the model's name plus only words about size and format. With none, the most downloaded one made straight from it.
  A repository that needs access is taken only when there is no other.
- **The build shown first** sits wholly on the graphics. Four bits or more beat fewer as long as they leave enough
  context for coding; then room to spare beats just fitting; then the most context counts, up to a long session (eight times the coding floor); then the
  sharpest. Full precision is only taken when there is nothing else, and nothing below the picks' quality floor. With
  none that fits, the smallest above that floor. A size in the search ("under 20 GB") picks among the builds under it.
- **Choose a build** shows up to five, smallest to sharpest: Smallest, Smaller, Best fit, Sharper, Sharpest. Smaller and Sharper are
  the neighbours of the best fit, Sharpest is the largest that isn't full precision. Duplicates drop out. A build that was
  picked, or is on this computer, stands among them in its place. **Show all N builds** opens the rest (model-pages.md, section 1). When nothing fits, "Best fit" reads "Closest fit".

## 4. What fits

| Words | When |
| --- | --- |
| "128K context" (green) | The best size sits wholly on the graphics |
| "Slower: part in system memory" (amber) | It only fits with system memory |
| "Too big, needs 217 GB" (red) | It fits in neither |
| "In use", "On this computer" (green) | A file of this model is here |
| "Needs access" | The maker asks people to accept terms first |
| "Needs a newer llama.cpp" | The engine doesn't know its architecture |
| "No build to run yet" | There is no GGUF of it |
| "Checking the fit…", "Couldn't read its builds" (grey) | It is being worked out, or Hugging Face didn't answer (model-pages.md, section 2) |

The figures are the card's own (model-fit.md): a model never says one thing in a list and another when it is opened. For
that Mason needs the header of its file, about 11 MB. Models with the same architecture, parameter count and
declared context have the same layers, so one header holds for all of them, and it is kept in `discover-shapes.json`. The engine itself works out the
figures from it, with nothing downloaded (model-pages.md, section 4). The
day's list reads the headers it doesn't know yet after it is on screen, a search at most six, three at a time. Until
then a row says "Checking the fit…"; without a header it uses the estimate from the file's size. The memory counted is what will be free once the model in use has
made room. A model that doesn't fit is never hidden.

## 5. Scores

- Scores are the `evalResults` Hugging Face holds for the model. They are shown with who reported them: "Reported by
  Meta for the full-size model", or "Checked by Hugging Face" when marked verified.
- One benchmark can have several results. A verified one comes first, then the one whose notes don't mention extra tools,
  then the lowest. Mason never picks the flattering one.
- **The coding score** of the day is the benchmark that the most models in the day's list report, among benchmarks whose
  own page is tagged as code or software engineering. Ties go to the name first in the alphabet. Its display name comes
  from its page.
- What the model did on this computer is shown apart, under **On your computer** (section 9).

## 6. The page

Top to bottom, in a column up to 1116 wide:

1. **The search box**: "Search, or say what you need: “small, reads images, under 10 GB”".
2. **Quick filters**: Fits this computer, Reads images, 1M context, Under 10 GB, New this month, Coding score.
3. **The spotlight**: up to five models that fit wholly at a size enough for coding, most trending first, one at a time
   with dots. It never moves by itself. "Trending now, and it fits", the name, the maker, the size and age, the maker's
   words, what fits, up to two facts with ticks (its coding score, what it can do), then **Get, 14.6 GB** and
   **See details**. The bear is on the right.
4. **Trending this week**: four cards, and **See all**. Cards show the maker's words, the fit and "41.2M downloads, 1,941 builds".
5. **Best at coding that fits here**: up to five, by the coding score, with bars, and the note about makers' scores.
   Beside it **Small and quick**: up to four trending models whose best build is under 10 GB and fits wholly.
6. **By maker**: the makers of the day's models, most trending first, up to eight.

A section with nothing to show is left out. While it loads, the page keeps its shape with quiet placeholders and models take their place as they arrive. If
Hugging Face doesn't answer, the last list stays with "From 21 Dec. Hugging Face didn't answer." and **Try again**. With
no earlier list the page says so and offers **Try again** and **Files**.

## 7. Search

Words become filters. Each shows as a chip that can be removed: "Mason read that as". What isn't a need is a name.

| Said | Filter |
| --- | --- |
| under, below, less than, up to, at most, max, fits in N GB | Under N GB |
| small, tiny, light, lightweight, little | Under 10 GB, unless a size was given |
| reads images, images, pictures, photos, screenshots, vision | Reads images |
| audio, speech, voice, hears | Hears audio |
| tools, tool calls, calls tools, function calling | Calls tools |
| thinks, thinking, reasoning | Thinks |
| code, coding, programming | Coding score |
| N context (`128k context`, `1m context`), long context | N context or more (long is 256K) |
| new, newest, latest, recent, this month | New this month |
| fits, fits here, fits this computer, runs here | Fits this computer |

- A quick filter or a kept chip stays while more is typed. Removing a chip leaves only the name in the box, and the other
  chips stay.
- Filler words (a, for, with, model, best, good, that, can…) are dropped. A build name such as `q5_k_m` picks that build.
- When there are only needs and no name, **Fits this computer** is added. It can be removed like the rest.
- Without a name Mason looks in the day's list, and asks Hugging Face for trending models of that kind and size. With a
  name it searches Hugging Face for it, by downloads and by what is trending, so a model from this week is found too.
- **Order**, "Best match": fits wholly first, then enough context for coding, then the coding score, then trending. With
  a name, names that match whole come first, a repository of builds that names no original comes after the originals, and a
  model whose own longest context is below the coding floor isn't moved down for it. The other orders are Trending, Newest, Most downloaded and Smallest.
- **Close to what you asked**: a model that misses exactly one filter, with what it misses ("33.8 GB, over your 20 GB",
  "Can't read images"). With a name, every match is listed there whatever it misses.
- Today's matches are there while Hugging Face is still being asked, and the rest follows under them (model-pages.md, section 3).
- The first result is chosen, and its preview is beside the list: what fits, the bar and the builds. In a narrow window the preview is left out and a row opens the model.
- A pasted Hugging Face link or `owner/name` opens that model, whatever filters were kept. Typed by hand it lists the model, and Enter opens it.

## 8. A model

**‹ Discover** goes back to where you were. The name, maker, size, release month and licence, and what it can do. The builds are
beside the result, which has the one **Get** (model-pages.md, section 1). Then:

- **What is here comes first**: when a file of the model is on this computer, its own build is the one shown, with its size and
  fit, in lists and on this page; the best fit keeps its mark in **Choose a build**. Picking a build that isn't here offers
  its download. A search that asks for a size or a precision the file doesn't have shows the build that does.
- **The fit**: the same words, bar and rules as the card in models-page.md, and **Choose a build**. "From Unsloth. Worked
  out by your engine, nothing downloaded."
- **How it scores**: the coding score first, then others, up to four. **On your computer** follows when the model's
  file is here (section 9).
- **Made from it**: builds, fine-tunes, add-ons and speed helpers with Hugging Face's counts. Each opens the list, one row
  per repository, most downloaded first. A build opens the model with that build chosen, a fine-tune its own page, an
  add-on or speed helper its page on Hugging Face.
- **If you like this**: up to three from the day's list that fit and are at most four times the size, each with one
  thing that differs, and never the same thing twice: "Scores higher on DeepSWE", "Longer context", "A fifth of the size".
- **From the maker**: their words and **Read the full card on Hugging Face**.

**Get** is the download that exists today, with the same queue and words. A model already here has **Use this model**,
which opens it on the card.

## 9. On your computer

Mason says how good a model is here the way other local apps do, with nothing to run first:

- **Will it fit**: worked out before the download, from the file on Hugging Face (section 4).
- **What it can do**: what the model and its server declare.
- **How fast it is**: the speed its server reported for the last reply of a coding run, or for **Test speed** on the
  card. It is kept with the model's record and reads "131 tok/s" on the card, in Files and in `/models library`, or
  "Not measured".
- **How it did**: Mason's record of your own runs.

On a model's page, under **How it scores**, one line says it for a model whose file is here: "11 of 14 runs finished,
131 tok/s." or "Not used yet." A model that isn't here has no such line.

Mason has no coding test of its own and no side-by-side page. Both were removed in December 2026: no other local
harness has either, and the test took over the model in use for up to 20 minutes.

## 10. The title bar's row

"New and fits: Muse Glimmer 1.5 / Scores higher on code than the one in use." It shows when the day's list holds a model
that came out in the last 30 days, isn't here, fits wholly at a size enough for coding and has a higher coding score than the
model in use has on the same benchmark. Opening it, or closing it with its ×, puts that model's row away for good.

## 11. Terminal

| Command | Result |
| --- | --- |
| `mason discover` | Full-screen browser: ↑↓ move, enter details, g get, / search, esc back |
| `mason discover TEXT` | Prints results, for pipes too |
| `/discover` | The day's lists, numbered |
| `/discover TEXT` | Search in plain words |
| `/discover N` | Details of a result. `/discover N builds` lists every build |
| `/discover get N` | Download its best build. `/discover get N q5_k_m` picks a build |
| `mason discover OWNER/NAME` | Details of one model, with `builds` every build of it. A Hugging Face link works too |
| `mason discover get OWNER/NAME [BUILD]` | Downloads it and waits until it is here |

In the browser, `s` changes the order of a search, `o` opens the model's page on Hugging Face, page down reads on, and
a number opens one of "If you like this". `r` tries again what couldn't be read. Its words, columns and groups are in model-pages.md, section 6.
A model's page there lists all its builds, and `g` gets the one under the cursor. The last line follows the download.
Text from Hugging Face is shown without control characters.

Numbers are from the last list. `mason discover` prints the lists instead when it isn't in a terminal or the
window is smaller than 80 by 20. `/models search` and `/models picks` stay as they are.

## 12. Reading Hugging Face kindly

- One reading of the day's list takes at most 240 requests, six at a time, for the 24 most trending models. The limit
  without an account is 500 in five minutes. When Hugging Face says to slow down, Mason stops and shows what it has.
- The day's list is kept in `discover-cache.json` in Mason's data folder and read again after 24 hours; what got no answer is
  asked for again sooner (model-pages.md, section 2). **Fit is worked out each time it is shown**, so it follows the memory that is free.
- **Searches are kept for an hour**, the last 12, in `discover-searches.json`: the same search again is answered from this
  computer, also after Mason was closed. When Hugging Face doesn't answer, an older one is shown. Searches that differ
  only in filters Mason judges itself share one answer. An answer with something missing is never kept.
- Pictures of makers are kept in `discover-makers`, at most 1 MB each. They come only from Hugging Face's own hosts.
- Requests carry only what was typed or the model's name. The client name stays generic.
- One state per app: the page, the search, the title bar and the terminal's session read the same list and the same
  downloads.
