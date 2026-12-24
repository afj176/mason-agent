# Computer use

Status: draft spec (2026-12-10); the four defaults in §10 accepted. Mockup boards A–D for approval:
[Mason computer use](https://claude.ai/artifact/Lh6YDQuavvScNxDncF9jxa). Fixes the 15 gaps C1–C15 found in the audit
(`svg-design-computer-use.md` §5). The screens in §7 are to be mocked up and approved before they are built. Ships on
Windows, macOS, Linux and each platform's `mason` in the same change.

Claude (desktop app and Claude Code) and Codex both let the model use any app the user grants for the session, see
the screen, and type, press keys, scroll and click like a person. Mason today lets it act in one attached window, by
pressing accessibility controls or making one click or drag that a separate vision model proposes, with an ask before
every action. This spec brings Mason to what Claude and Codex do. It keeps the checks Mason has that they lack: the
screen must still look the same under the point before a click, and points outside the picture are refused.

## 1. Tools the model gets

Group **Computer use** in the tools popover (it replaces "Desktop windows"; detail `See and use apps you allow`).
Four tools, the same names and fields on every platform. Names and action words follow Claude's computer tool, which
current models were trained on; several actions in one call follow OpenAI's `actions[]`.

### `computer`

```
computer { actions: [ { action, ...fields } ] }      1–16 actions, run in order
```

| action | fields | does |
| --- | --- | --- |
| `screenshot` | — | Picture of the current display (§3). |
| `zoom` | `region [x0,y0,x1,y1]` | A closer picture of part of the screen. Coordinates stay in the screenshot's frame. |
| `left_click` `right_click` `middle_click` `double_click` `triple_click` | `coordinate [x,y]`, `modifiers` ("ctrl", "shift+alt"…) | Click at a point. |
| `left_click_drag` | `start_coordinate`, `coordinate` | Press, move, release. |
| `mouse_move` | `coordinate` | Move the pointer (hover). |
| `left_mouse_down` `left_mouse_up` | `coordinate`? | For drags that need pauses. |
| `scroll` | `coordinate`, `scroll_direction` up/down/left/right, `scroll_amount` 1–20 | Wheel notches at a point. |
| `type` | `text` (≤ 4,000 chars) | Types text into whatever has focus. |
| `key` | `text` ("ctrl+s", "Return"), `repeat` 1–100 | Presses a key or chord. |
| `hold_key` | `text`, `duration` ≤ 10 s | Holds a key. |
| `wait` | `duration` ≤ 10 s | Waits, then takes a screenshot. |
| `cursor_position` | — | Where the pointer is, in screenshot pixels. |
| `switch_display` | `display` (number) | Later screenshots and points use that display. |
| `read_clipboard` `write_clipboard` | `text` for write | Clipboard text (§4.6). |

- Actions run in order and **stop at the first failure**. The result lists each action as done, failed (with why) or
  not run, and ends with a screenshot unless the last action was `screenshot`, `zoom` or `cursor_position`.
- Coordinates are pixels of the latest screenshot, origin top left (Claude's rule). Mason scales them to the screen.
- Key names are the same on every platform (`ctrl`, `alt`, `shift`, `super`/`cmd`, `Return`, `Tab`, `Escape`, `F1`…).
  On macOS `cmd` is Command and `super` means it too; on Windows and Linux `cmd` means Ctrl, so a model's "cmd+s"
  saves everywhere.

### `app_find`

```
app_find { app, query? }
```

Reads the app's accessibility tree (UI Automation, AX, AT-SPI) and returns matching controls: id, role, name, value
(never for password fields), what it accepts (press, set), and its **centre in screenshot pixels**. With no query it
lists the window's controls (up to 200). A small model can find "Save" by name and click its centre instead of
reading pixels. This is today's `desktop_observe`, widened to any granted app.

### `app_act`

```
app_act { id, operation: press | set, value? }
```

Presses or sets a control from the latest `app_find`. Today's `desktop_act`. Ids are valid until the next `app_find`.

### `request_app_access`

```
request_app_access { app, reason }
```

Asks the user to let Mason use one app (§4.1). Returns allowed (for the session or always) with its level, or
refused. An app already allowed or always allowed answers at once without asking.

### Who looks at the screenshot (C13)

- **A coding model that reads images** (declared, `docs/design/models-page.md`) gets each screenshot and zoom as an
  image in the tool result, as `read_file` already returns pictures.
- **A coding model that does not** gets text instead: the controls `app_find` would list for the app under focus. Only
  `app_find` / `app_act` and keys work, and the tool says so. In code, Mason offers once to switch to a model that reads
  images (`docs/design/models-page.md`). There is no second model for looking.

Plan level offers only `screenshot`, `zoom`, `cursor_position` and `app_find`.

## 2. Where the tools work

- `computer`: Windows, macOS, Linux on X11 and on Wayland (§5).
- The browser tools (`check_page`, `browse_page`) stay the way to work in web pages of the project (§6). Browsers are
  View only for `computer` (§4.2), as in Claude.
- The system prompt tells the model the order Claude uses: its own tools and connectors first, then commands, then
  the browser tools, then computer use for apps nothing else can reach.

## 3. Screenshots (C5)

One rule on every platform:

- The whole display the session is on (or the one picked with `switch_display`), captured at **physical pixels**:
  Windows per-monitor DPI aware, macOS at the display's backing scale (Retina detail kept), Linux at the output's scale.
- Scaled down to fit **1280 × 800** keeping its shape (never up), sent as PNG. Claude recommends 1280×800 for this
  kind of work and accepts it on every current model; small local vision models read it well.
- Mason keeps the scale and maps every coordinate back to the screen, including on Retina and mixed-DPI setups.
- **Only allowed apps show** (Claude's rule). While Mason works, other apps' windows are hidden (minimised on Windows
  and Linux, hidden on macOS) and shown again when the turn ends, unless Settings says to leave them hidden. Mason's
  own windows are left out of screenshots (macOS: ScreenCaptureKit's content filter; Windows: excluded from capture;
  Linux: covered). A window that appears mid-turn from an app not allowed is covered in the screenshot.
- `zoom` crops the physical-pixel capture and fits it to 1280 × 800, so small text can be read.

## 4. Access (C1, C3, C10, C14, C15)

### 4.1 Turning it on, and allowing apps

As in Claude (Settings › Capabilities › Enable computer use) and Codex (Settings › Computer use):

- **Settings › Computer use** has one switch, **Let Mason use apps on this computer**, off by default. While it is
  off the model does not get the tools; it is told computer use is off and where to turn it on. On macOS the page
  shows the Accessibility and Screen Recording permissions with **Open System Settings**; on Wayland the desktop's
  own screen-share and remote-control prompt appears the first time (its answer is kept, as the portal allows);
  Windows needs nothing more. `mason`: `/computer on|off`.
- **One app at a time, the first time it is needed.** The model calls `request_app_access`; a card appears in the
  thread (board A): **Let Mason use Paint?**, the model's reason, the app's limit when it has one (§4.2), any warning,
  and **Allow for this session** · **Always allow** · **Deny**. CLI: `1. Allow for this session  2. Always allow
  3. Deny`.
- **Allow for this session** lives in memory only; closing the app or the CLI clears it. **Always allow** (Codex) adds
  the app to Settings' **Always-allowed apps**. **Deny** answers this ask only; an app the user never wants asked
  about goes in **Denied apps** (Claude), refused without asking. Both lists show in Settings with **Remove**, and in
  `/computer` (`/computer forget NAME`).
- Forked sessions and background runs do not inherit session allowances.
- Once an app is allowed, actions in it **do not ask again**, at every level that changes anything (Ask before
  changes, Edit files, Auto, Full access), as in Claude and Codex. At Plan the model can look but not act.
- Full access does not skip the first ask for an app: it covers this project, while computer use reaches the user's
  other apps. Always-allowed apps don't ask at any level.
- `/window` and the attach-a-window control in session settings are removed.

Warnings, in Claude's words: terminals and code editors "Can run commands on your computer."; file managers (found by
their OS registration as the folder handler) "Can open, change, or delete any file, and run apps and scripts.";
the system settings app "Can change system settings."

### 4.2 Levels by kind of app (Claude's rule)

| Level | What the model may do in it | Which apps |
| --- | --- | --- |
| **View only** | Screenshots and zoom | Web browsers |
| **Click only** | Click and scroll; no typing, keys, right-click, drag or menus | Terminals and code editors |
| **Full** | Everything | Every other app |

Kind comes from what the operating system records about the app, never a list of app names:

- **macOS:** apps registered to open `http`/`https` (LaunchServices) are browsers. `LSApplicationCategoryType`
  `public.app-category.developer-tools` is click only.
- **Linux:** the app's `.desktop` file: `Categories` with `WebBrowser` is a browser; `TerminalEmulator`,
  `Development` or `IDE` is click only.
- **Windows:** apps registered under `StartMenuInternet` or as an `http` URL handler are browsers. Windows that host a
  console (the window class the console host and the registered default terminal use) are click only. Windows has no
  category for code editors: they get Full there. Levels are fixed by kind, as in Claude; there is no per-app
  override.

The level is checked against the app **under the point** (for clicks, scrolls, drags) and the app **with focus** (for
`type` and `key`) before each action. An action that would land in an app not allowed, or above its level, is not
run, and the result says which app is there. Right before every press, click, drag and piece of text Mason looks once more:
the same app is still in front, nobody pressed Stop, and the computer is still this session's. If not, it stops there and
says how much was typed (`review-fixes.md`, section 23).

### 4.3 Never

These are refused for every app, at every access level (C14):

- Mason's own windows.
- Typing into a **password field**: UIA `IsPassword`, AX `AXSecureTextField`, AT-SPI `ROLE_PASSWORD_TEXT`. Keys
  other than Enter, Tab and Esc are refused there too. The result asks the model to have the user type it.
- Windows running with **higher privileges** than Mason (an elevated app, the Windows consent prompt, the macOS
  authorisation dialog, a polkit agent). Windows blocks this input anyway; Mason says why instead of failing quietly.

### 4.4 The screen must still be there (Mason's own check, kept)

Today a click needs the whole window to look the same as the picture the model saw. With whole screens (clocks,
cursors, animations) that would almost always fail. The check becomes local: before a click, drag start or scroll,
Mason compares a 64 × 64 patch around the point in the model's latest screenshot with the screen now. If it changed,
the action is not run: "The screen changed under (x, y). Take a new screenshot." Points outside the screenshot are
refused, not clamped (kept).

### 4.5 Stopping, and one at a time (C10)

- While computer use runs, a strip shows at the top of the active display: **Mason is using Paint · Esc to stop**
  (§7 board C). Esc anywhere stops the run (Windows `RegisterHotKey`, macOS an event tap, X11 `XGrabKey`,
  Wayland the GlobalShortcuts portal). The CLI shows the same words in its status line.
- Only one session uses the computer at a time. A second asks: "Another session is using the computer." with
  **Stop it and continue** / **Wait**; Esc and closing the question mean Wait. The lock lives in the settings folder
  with the owner's process id, so a crash frees it.
- Moving the mouse or typing while Mason acts does not stop it, as in Claude; Esc does.

### 4.6 Clipboard and displays (C15)

- `write_clipboard` needs at least one app allowed at Full. The first `read_clipboard` in a session asks ("Let Mason
  read the clipboard?"), as Claude lists the clipboard as an extra permission in its ask.
- `switch_display` picks among the computer's displays (numbered as the OS numbers them).

## 5. Input per platform (C2, C4, C6, C7)

| | Pictures | Pointer and keys | Accessibility |
| --- | --- | --- | --- |
| **Windows** | Windows.Graphics.Capture of the monitor | **`SendInput`** after bringing the app forward (today's posted `WM_LBUTTON*` messages are ignored by WinUI, Chromium and many apps) | UI Automation, now with values and bounding rectangles |
| **macOS** | ScreenCaptureKit, display capture with an include-only filter | `CGEvent` (as today) plus keyboard events | AX, with frames |
| **Linux X11** | `XGetImage` of the root window | **XTest** (replaces `atspi_generate_mouse_event`, which cannot type keys) | AT-SPI, with extents |
| **Linux Wayland** | **ScreenCast portal** (PipeWire) | **RemoteDesktop portal** (`NotifyPointerMotionAbsolute`, `NotifyPointerButton`, `NotifyKeyboardKeysym`) | AT-SPI |

- Wayland: the portal shows its own dialog the first time in a session; Mason keeps the portal's restore token in the
  settings folder so later sessions ask less, as the portal allows.
- Every model answer for computer use is a schema-checked tool call (C7). The visual role's answers on macOS and
  Linux use JSON-schema decoding (`response_format`), as Windows does, instead of reading JSON out of free text.
- Windows keeps the helper process (`Mason.WindowHost`), renamed for the job, so a hang in another app's UI
  Automation cannot freeze Mason.

## 6. Browser (C11, C12)

- `check_page` gains steps `screenshot` (the page as an image to a model that reads images), `scroll`, `press`
  (a key), `hover`, and its result now includes the page's console messages (it already records errors).
- Windows' browser tool `computer_use {path, task}` is renamed **`browse_page`** (its name now belongs to the desktop
  tool above) and is offered as a model tool on macOS and Linux too, where it exists today only as a CLI script
  operation. Same fields, same 16-step limit, same final picture to the visual judge.

## 7. Screens (boards A–D, redrawn 2026-12-10 to follow Claude and Codex)

Board: [Mason computer use](https://claude.ai/artifact/Lh6YDQuavvScNxDncF9jxa).

- **A — Let Mason use an app?** One app per card in the thread; limit and warning lines when they apply; Allow for
  this session · Always allow · Deny. Beside it: the three levels and the warnings.
- **B — Settings › Computer use.** The switch, Always-allowed apps, Denied apps, "Show hidden apps again when Mason
  finishes" (on); macOS permission rows, the Wayland and Windows notes.
- **C — Using your computer.** Other apps hidden; a strip "Mason is using Paint · Esc to stop"; steps as one line each
  ("Clicked Rectangle", "Pressed Ctrl+S"), the screenshot on click; refusals in plain words; one session at a time.
- **D — CLI.** The same ask as numbered choices, `/computer`, the steps, and the status line.

## 8. Records

The Computer use job in model records (`ModelRecords.cs`, macOS `ModelJobs`, Linux) counts actions run, actions that
failed, and runs that reached the goal, per model, for the model page and `/models`.

## 9. Checks before calling it done

- Each platform: a fixture app (a small native window with a button, a text box, a password box and a canvas):
  click by coordinate, click by `app_find`, type, key chord, scroll, drag on the canvas, refusal on the password
  box, refusal in a View-only browser, refusal in a non-allowed app, "screen changed" refusal, Esc stop.
- Coordinates on a 150% Windows display, a Retina Mac, and a scaled Wayland output.
- Wayland run on GNOME and KDE in the Linux Docker setup where portals are available; X11 under Xvfb.
- The CLI path for each of the above.

## 10. Decisions (accepted 2026-12-10)

1. Full access still asks before each new app (§4.1).
2. Code editors on Windows default to Full, since Windows records no category for them; the user can lower them (§4.2).
3. Screenshots are fixed at 1280 × 800 (§3).
4. `/window` is retired; `/computer` replaces it.

## 11. Build contract (same on all three platforms and every `mason`)

Builders copy these exactly; anything not here follows the sections above and the boards.

### 11.1 Stored settings

`computer-use.json` in the settings folder (beside `full-access-confirmed`):

```json
{ "enabled": false,
  "alwaysAllowed": [ { "id": "<app id>", "name": "Paint" } ],
  "denied":        [ { "id": "<app id>", "name": "Outlook" } ],
  "showHiddenAppsAfter": true }
```

App id: Windows the executable's full path, lower case; macOS the bundle identifier; Linux the `.desktop` file id
(e.g. `org.gnome.TextEditor.desktop`), else the executable path. Names are what the OS shows. A missing file means
all defaults. Session allowances live only in memory on the session object.

### 11.2 Tool schemas (JSON Schema given to the model)

- `computer`: `{actions: array(1..16) of {action: enum[screenshot, zoom, left_click, right_click, middle_click,
  double_click, triple_click, left_click_drag, mouse_move, left_mouse_down, left_mouse_up, scroll, type, key,
  hold_key, wait, cursor_position, switch_display, read_clipboard, write_clipboard], coordinate?: [int,int],
  start_coordinate?: [int,int], region?: [int,int,int,int], modifiers?: string, scroll_direction?: enum[up,down,
  left,right], scroll_amount?: int 1..20, text?: string, repeat?: int 1..100, duration?: number 0..10,
  display?: int, target?: string}}`. `target` (a description such as "the Save button") is accepted in place of a
  coordinate only when the coding model does not read images (§1).
- `app_find`: `{app: string, query?: string}`. `app_act`: `{id: string, operation: enum[press, set], value?: string}`.
- `request_app_access`: `{app: string, reason: string}`.
- Offered only when computer use is on. At Plan: `computer` with only screenshot, zoom, cursor_position,
  switch_display, plus `app_find`, `request_app_access`.
- Tool descriptions (one line each): computer — "See the screen and use apps the user allowed: click, type, press
  keys, scroll. Coordinates are pixels of the latest screenshot."; app_find — "List or find controls of an allowed
  app, with their centre in screenshot pixels."; app_act — "Press or set a control from the latest app_find.";
  request_app_access — "Ask the user to let you use one app. Call it before the first action in an app."

### 11.3 Results the model reads

One line per action, then the screenshot (image when the model reads images; otherwise the text description):

```
1. left_click (412, 300) in Paint: done
2. type in Paint: failed — Paint is not allowed this session. Call request_app_access first.
3. key ctrl+s: not run (an earlier action failed)
Screen 1280×800 (display 1 of 2). Front app: Paint.
```

Refusal texts (also the thread's words, §11.4):

| Case | Text |
| --- | --- |
| Computer use off | Computer use is off. The user can turn it on in Settings › Computer use (or /computer on). |
| App not allowed | {App} is not allowed this session. Call request_app_access first. |
| Denied app | {App} is in the user's Denied apps. Don't use it. |
| View only | {App} is view only: Mason can look but not click or type there. |
| Click only | {App} is click only: Mason can click and scroll there, not type. |
| Password field | Didn't type into a password box. Ask the user to type it, then continue. |
| Elevated / Mason itself | {App} can't be used: it runs with administrator rights. / Mason can't use its own window. |
| Screen changed | The screen changed under ({x}, {y}). Take a new screenshot. |
| Another app in front | {Other app} is in front now, not {App}. Take a new screenshot. |
| Outside | ({x}, {y}) is outside the screenshot. |
| Stopped | Stopped: the user pressed Esc. |
| Busy | Another session is using the computer. |

### 11.4 Words on screen (boards A–D)

- Ask card: title `Let Mason use {App}?`, the model's reason under it, then when they apply `View only: Mason can see
  {App} but not click or type.` / `Click only: Mason can click and scroll here, not type.` and the warning in amber.
  Buttons `Allow for this session` (accent), `Always allow`, `Deny`. CLI: `1. Allow for this session`,
  `2. Always allow`, `3. Deny`.
- Warnings: `Can run commands on your computer.` · `Can open, change, or delete any file, and run apps and scripts.` ·
  `Can change system settings.`
- Settings › Computer use: switch `Let Mason use apps on this computer`, detail `Mason sees the screen and clicks and
  types in apps you allow. It asks before using each app.`; `Always-allowed apps` and `Denied apps` (each row with
  `Remove`; Denied has `Mason never asks for these.`); switch `Show hidden apps again when Mason finishes`, detail
  `Other apps are hidden while Mason works, so it only sees the ones you allowed.`; macOS rows `Accessibility`,
  `Screen Recording` with `Granted` / `Not granted` + `Open System Settings`.
- Strip: `Mason is using {App}` + `Esc to stop`. CLI status line: `● Mason is using {App} · Esc to stop`.
- Step lines: `Took a screenshot`, `Zoomed in`, `Clicked {control name or "at (x, y)"}`, `Right-clicked …`,
  `Double-clicked …`, `Dragged on {App}`, `Scrolled {direction}`, `Typed {text, cut at 40 chars}`, `Pressed {Ctrl+S}`,
  `Waited {n} s`, grouped under `Used {App} · {n} steps`. Refusals use §11.3 texts with ✕.
- CLI: `/computer` prints `Computer use: on|off`, `Always allowed: …`, `Denied: …`; `/computer on|off`,
  `/computer forget NAME`, `/computer deny NAME`. `/window` is removed (prints `Use /computer.`).
- Screenshots in the CLI are saved to `.mason/out/shot-NNNN.png` and the path printed on the step line.

### 11.5 Engine rules

- Screenshot: physical pixels of the chosen display, fitted inside 1280×800, PNG; keep the scale for mapping back.
- Before click/drag start/scroll: compare a 64×64 patch around the point in the last screenshot (scaled frame) with a
  fresh capture; mean absolute difference over 12/255 → "Screen changed".
- Checks run per action: computer use on → app under point / focused app allowed → level allows the action →
  not password / elevated / Mason → patch check → same app in front → act, looked at again before every piece of text
  and press.
- From a session's first use of the computer until its request ends: lock file `computer-use.lock` (settings folder, JSON
  {pid, session}). While a `computer` call runs: Esc hotkey; strip shown; other apps hidden at the first action of the turn
  and restored at its end when `showHiddenAppsAfter`.
- Old tools `desktop_observe`, `desktop_visual`, `desktop_act` and session `desktop`/attached window are removed;
  stored sessions that carry an attached window load without it.
- Records: the existing Computer use job counts each action (worked / failed).
