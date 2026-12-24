# Updates, llama.cpp and models that are ready for real

Approved 2026-12-06 (board 5 of https://claude.ai/artifact/3argEqcpbKcoWPu4ytKCHS, "build as drawn"). Windows, macOS,
Linux and every `mason` CLI in the same pass. Words below are exact.

## A. A new Mason is out

The daily check (`CodeUpdates` / `UpdateCheck.swift` / `linux/core/updates`) now also reads the release's `assets[]`
(name, size, `browser_download_url`, `digest`). Accept a download only over https from `github.com/afj176/mason-agent/
releases/download/<tag>/` (or its `*.githubusercontent.com` redirect), size-capped, SHA-256 checked against `digest` (and
`SHA256SUMS.txt` when present). Fix: a missing/foreign `html_url` must not leave a "What's new" link that does nothing;
version parsing accepts `x`, `x.y`, `x.y.z` on every platform.

**The card** replaces the InfoBar / banner. It sits at the foot of the sidebar, above `Add project` / `Settings`, 236 px
wide, sidebar-tinted, 1 px hairline, 10 px radius, 10 px padding. States:

| State | Title (13 semibold) | Body (12 muted) | Actions (28 px) |
| --- | --- | --- | --- |
| Available | `Mason <v> is out` | first line of the release notes, else nothing | `Update` (accent) · `What's new` link · `Later` (dismiss this version) |
| Downloading | `Downloading <v>` | 4 px progress bar, `<a> of <b> MB` | `Cancel` link |
| Ready | `Ready to install` | `Verified. Mason restarts and reopens this session.`; after `When I quit`: `Verified. Mason <v> installs when you quit.` | `Restart now` (accent) · `When I quit`, until it is chosen |
| Failed | `Couldn't update` | the reason in plain words | `Try again` · `Download page` |

While a run is working, `Restart now` reads `Restart when this run ends` and waits. On Windows a background run counts too,
because Setup would close it: the card says that it is working, the button reads `Restart when it ends`, and with
`When I quit` the update is left for the next time if one still works then. `/update install` in the terminal says why it
has to wait. Settings › General keeps
`Check for updates` and adds `Install updates automatically` (off by default: when on, download starts on its own and
the card opens on Ready). The settings note must stop saying Mason never downloads anything.

Install per platform:
- **Windows (installed):** download `MasonAgent-<v>-Setup-x64.exe`; on Restart, stop owned models, start a detached
  relauncher that runs setup with `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /LOG=<file>`, waits for
  it, then relaunches through `explorer.exe "<app>\MasonAgent.exe"` (RedirectionGuard; see `MasonAgent.iss`); then exit so
  the AppMutex is free. The script that waits holds no paths: they reach it as values, so a name with `é` or `&` in it
  changes nothing. **A ZIP copy** (one without Setup's uninstaller beside it): no installer. The card says `This copy came as
  a ZIP. Get the new ZIP from the release page and copy its files over this one.`, and `Update` opens that page.
- **macOS:** download `MasonAgent-<v>-macos.zip` with URLSession; if the running `.app`'s parent folder is writable,
  replace the bundle in place and relaunch with `open -n`; otherwise open the `.pkg` with Installer.app and quit.
- **Linux:** tarball install (binary under `~/.local`): download `mason-agent-<v>-linux-amd64.tar.gz`, extract to a temp
  folder, run its `install.sh`, re-exec. `.deb` install (`/usr/bin/mason-agent`): download the `.deb`, then
  `pkexec apt-get install -y <file>`; if pkexec is missing, open the file with `xdg-open`.
- **CLI:** `/update` shows the state; `/update install` downloads, verifies and installs the same way (Windows CLI: the
  installer, then tells the user to start `mason` again); `/update on|off` as today; startup line unchanged.

## B. A newer llama.cpp is out

Only for the llama.cpp Mason manages (path under the managed runtimes folder). Checked at start and once a day, cached in
`runtime-check.json` beside `update-check.json`.

- Sidebar `Models` row shows a 6 px accent dot while an update is available.
- Models page, top: a card `llama.cpp b<new> is out` / `You have b<old> · <backend>` with `Release notes` link and
  `Update llama.cpp` (accent). Installing keeps the old build until the new one has served a reply. Then the builds it
  replaces are removed, but not one that is running or that you picked in settings. A running model asks
  `Reload <model> on b<new>?` (`Reload` / `Later`).
- CLI: startup line `llama.cpp b<new> is out (you have b<old>) · /models runtime` and `/models runtime` installs it.

Bug fixes that come with it:
- Windows: preselect the backend the current build uses (or `QuickSetup.Backend(gpu)`), never blindly CUDA 13.
- All platforms use the latest stable llama.cpp release. When it publishes `nightly-tag.txt`, verify the file's
  size and SHA-256 and allow only the numbered build it names, even if GitHub marks that build as a prerelease.
  Require official GitHub download URLs and SHA-256 digests for the platform's archives, including matching CUDA
  runtime libraries on Windows.
- A stable release can be older than a model. When the managed build turned out too old for a model here (`lacks` in
  `runtime-check.json`, kept until that build is replaced) and the stable release is no newer, take the newest numbered
  build with verified files for this computer. Everyone else stays on stable. When there is nothing newer, say
  `You have b<n>, the newest llama.cpp there is. Mason looks for a newer one every day.`
- An unknown current build number never counts as outdated.
- Install into a fresh folder name when the target is in use (no delete of a loaded build).
- macOS/Linux: sort managed builds by build number, not as strings; a user's own build chosen in settings is not
  shadowed by a managed one.

## C. A model needs a newer llama.cpp

Read `general.architecture` from the GGUF before loading on **every** platform (Windows has `GgufHeader`; add the
equivalent on macOS and Linux) and check it against the build (Windows' library scan; macOS/Linux: the same byte scan of
the `libllama` next to `llama-server`). When the build can't load it:

- In the model picker the row is not selectable: name muted, second line `Needs a newer llama.cpp · you have b<old>`,
  and a 28 px `Update and load` button (managed runtime) that installs the latest build and then loads the model.
  With the user's own llama-server: `Needs a newer llama.cpp than the one at <folder>` and a `Release page` link.
- Every load path checks it first: picker, Models page, role auto-start, quick setup, CLI `/models start`.
- If a load still fails with llama.cpp's `unknown model architecture`, the error says
  `This llama.cpp can't run <arch> models yet. Update llama.cpp and try again.` with the same button.

### The image reader is too new, or doesn't load

The model runs without the reader (`mmproj`) beside it; only images are off.

- `unknown projector type` in the log: stop at once (a model running inside Mason ends by itself), remember it in
  `lacks`, and start again without the reader. Later starts on that build leave it out from the beginning.
- `failed to load multimodal model` for another reason, but not for memory: start again without it, remember nothing.
- The card says `Images are off: this llama.cpp can't read them for this model yet.` (or `… the image reader beside this
  model didn't load.`; `Sound is off: …` for a reader of sound only), then `llama.cpp b<new> is out.` with `Update
  llama.cpp`, or `Release page` for the user's own build. The CLI prints the same after a start.
- Until then the model isn't said to read images anywhere. Its failed try is not a failed start, and memory measured
  without the reader is not kept as what the model takes.

## D. Loaded means ready

A model counts as loaded only after a real reply:

1. Start the server, wait until `/v1/models` lists the alias.
2. Poll `GET /health` until 200 (503 = still loading; 404 = old build, go on).
3. Warm-up: one chat completion (`Reply with OK.`, `max_tokens` 8); retry on 503 or timeout until the overall deadline.
4. Only then is the model added to the running list, used, and given the green dot.

If any step fails, stop the server it started and report the reason in plain words (`Not enough GPU memory: needs 21 GB,
16 GB free`, `llama.cpp stopped while loading: <last line>`). Cancelling during load stops at once.

**Title-bar model chip** states (26 px, 12 px text, 6 px dot):

| State | Dot | Text |
| --- | --- | --- |
| Loading | accent ring | `Loading <model> · <n>%` (percent from the server log when available, else no percent) |
| Warming up | amber | `Warming up <model>` |
| Ready | green | `<model> · local` (or the connection name) |
| Failed | red, chip tinted | `Couldn't load <model>` + `Why?` opens the reason |

While loading, the composer reads `Your message will send when the model is ready.` with `Cancel`, and a message sent
meanwhile is held and sent, in its own session or chat, when the model is ready; what is on screen stays. When loading fails or
is cancelled it goes back to that session's box ([review-fixes.md](review-fixes.md), section 18). Chat and agent clients also retry a 503 `Loading model` answer for
up to 2 minutes instead of failing. Auto-adopting a running server at start-up does steps 2–3 before calling it ready.
CLI: the start stages print ✓ only for stages that really passed; `Ready` only after the warm-up reply.

## Shared contracts (so the shell and the model work can land separately)

The window redesign (thread-first.md) and this work meet in three places. Names are fixed:

- **Update card:** Windows `FrameworkElement UpdateCard()` in `MainWindow.Updates.cs`; macOS `struct UpdateCard: View`
  in `macos/Sources/MasonApp/UpdateCard.swift`; Linux `Gtk::Widget& MainWindow::update_card()` in
  `linux/app/update_card.cpp`. The shell places it at the sidebar foot; the card hides itself when there's nothing to say.
- **llama.cpp dot:** Windows `bool RuntimeUpdateAvailable` + `event Action? RuntimeNoticeChanged` on MainWindow;
  macOS `AppModel.runtimeUpdate: LlamaRuntime.Release?`; Linux `Controller::runtime_update` (optional) + the existing
  `post` refresh. The shell draws the dot on its `Models` row.
- **Model chip:** Windows `UpdateTitleModel()` keeps filling `titleModel` (the shell only positions it); macOS
  `AppModel.modelChip: ModelChipState`; Linux `Controller::model_chip()` returning `{state, text, reason}`. The picker
  list behind the chip calls Windows `ModelPickState(model)` / macOS `AppModel.pickState(_:)` / Linux
  `Controller::pick_state(path)` for `selectable | needsRuntime(text) | ownRuntimeTooOld(text)` and
  `UpdateRuntimeAndLoad(model)` / `updateRuntimeAndLoad(_:)` / `update_runtime_and_load(path)`.
