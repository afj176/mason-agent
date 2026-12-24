# Rich replies: tables, charts, diagrams, code, pictures, previews

Approved 2026-12-07 (boards V1–V3, page "Tables, charts and previews" of
https://claude.ai/artifact/3argEqcpbKcoWPu4ytKCHS). Drawn in the thread like Claude; opened beside it like Codex.
The same on Windows, macOS and Linux, in chat and coding threads; CLIs per §6.

## 1. Every block has one header row

Tables, charts, diagrams, code and pictures in a reply sit in a white card (1 px line, 10 px radius) whose 34 px header
holds a plain label on the left and quiet text buttons on the right. Buttons are words, not icons.

## 2. Tables (V1)

A real table (header row, right-aligned numbers with tabular figures, row lines), no row limit below ~200 (then
"Showing 200 of N · Open"). Header: `Table · N rows` · **Copy** (Markdown; Shift/secondary: CSV) · **Chart it**
(draws a chart card from the table right under it; bars for one number column, line when the first column looks
like dates) · **Open**. No chart is added automatically (remove the per-column bars on macOS and Linux).

## 3. Charts (V1)

A fenced ```` ```chart ```` block (JSON: `{"kind":"bar|line|area|donut|number","title","x":[...],"series":[{"name","values":[...]}],"unit"}`)
is drawn inline, ~170 px tall, with the app's own drawing (Windows `ChartView`/`ChartModel` kinds; Swift Charts;
Cairo). Header: title · **Copy image** · **Save** (PNG/SVG) · **Open**. A block that can't be drawn shows as code with
"This block could not be drawn." (`review-fixes.md`, section 10). Teach the model the block in the chat/ask system prompt (short, one example).

## 4. Diagrams (V1)

```` ```mermaid ```` blocks of kind `flowchart`/`graph` (LR/TD), `sequenceDiagram` are drawn inline with native
drawing (boxes, arrows, labels; monospace node text). Header: `Diagram` · **Show source** (toggles to the code) ·
**Copy image** · **Open**. Unsupported kinds show as code with "Show source" pressed and a note
"This kind of diagram isn't drawn yet". One that is too large to draw shows as code with "This block could not be drawn."

## 5. Code, pictures, files, web pages

- Code: header shows the file and lines when the block names a project file (` ```js path=src/checkout.js:18-22 `
  or a path on the line before), else the language. **Copy** everywhere; **Open file** when it is a project file
  (opens it in the Files panel at that line). Colours by language (keywords, strings, numbers, comments).
- Pictures: Markdown images and image files the run made show inline (max 480 px wide); **Open** for full size. A picture
  on the web shows its address as a link. macOS loads one from a site Mason may read without asking (`review-fixes.md`,
  section 25).
- Files the reply made or names (HTML, PDF, images, CSV): a file row (badge, name, "new file · N lines") with
  **Open**.

## 6. Open always goes to Preview (V2)

Every **Open** shows the item in the side panel's **Preview** tab, the same panel as the project's pages. A picker at
the top lists "From this conversation" (charts, tables, diagrams, pages, in reply order) then "The project"
(its pages). For a chart: Bars · Line · Table switch, Copy image, Save…. For a table: the full table with sort by
column. For HTML: the page runs in the web view, with **Source**. PDFs page by page; pictures fit to the panel.
The block in the thread shows "Showing in Preview" while it is open there.

Remove: the Windows **Reference** pane (its viewers move into Preview); the words "Open table / chart",
"Open in reference", "Open in browser" (all become **Open**); the automatic per-column charts (macOS, Linux).
Rename the macOS/Linux "Reference" option (text added to every message) to **Pinned notes**.

## 7. Result card

Unchanged (checked · for you to try · honest headline). Each changed file listed on it gains **Open** (Preview for
pages, the file otherwise).

## 8. Command line

Tables print as aligned columns (box rules only on a tty), code with colours on a tty. A chart, diagram or picture
prints one line: `▸ Chart “Revenue by month” saved to .mason/out/revenue-by-month.svg` (and the mermaid/chart
source when piped). Like Codex, the terminal does not draw them.

## Proof

Renderer unit tests per platform (table, chart JSON, mermaid flowchart, bad blocks, code header with path).
Screenshots of V1 and V2 against a stub reply, compared with the boards.
