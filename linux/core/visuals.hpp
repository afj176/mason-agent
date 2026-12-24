// Rich replies (docs/design/rich-replies.md): what a reply's tables, ```chart and ```mermaid blocks, code fences and
// pictures say, read once here for the app and the command line. Charts and diagrams are laid out as a list of plain
// shapes (boxes, lines, text) that the app draws with Cairo and the command line writes as SVG, so both look the same.
#pragma once
#include <functional>
#include <optional>
#include <string>
#include <vector>

#include "chat.hpp"
#include "util.hpp"

namespace mason::visuals {

// ---- shapes: what a chart or diagram is drawn from ----

/// What a shape is painted with; the app and the SVG writer pick the colour for each from the theme.
enum class Ink { Text, Muted, Grid, Series, Node, NodeLine, Edge, Card };

struct Shape {
    enum class Type { Rect, Line, Polygon, Text, Arc };
    Type type = Type::Rect;
    Ink ink = Ink::Text;
    int series = 0;  ///< Which series' colour, for Ink::Series.
    double x = 0, y = 0, w = 0, h = 0, radius = 0;
    std::vector<std::pair<double, double>> points;  ///< A Line's or Polygon's corners, in order.
    double width = 1;                               ///< Line width.
    bool dashed = false, arrow = false;             ///< A Line drawn in dashes, or ending in an arrowhead.
    double alpha = 1;
    std::string text;
    double size = 11;
    int anchor = 0;  ///< Text: 0 starts at x, 1 is centred on x, 2 ends at x.
    bool mono = false, bold = false;
    double start = 0, end = 0, inner = 0;  ///< Arc: a donut slice from `start` to `end` radians, with a hole of `inner`.
};

/// A drawing: its size, its shapes in painting order, and one sentence that says what it shows (for screen readers).
struct Drawing {
    double width = 0, height = 0;
    std::vector<Shape> shapes;
    std::string description;
};

/// The width a line of text takes at `size` px: an estimate the layout uses everywhere, so text fits its box.
double text_width(const std::string& text, double size, bool mono);

/// Colours as 0xRRGGBB for an SVG: the theme's text, muted text, grid, card, node fill and line, and series colours.
struct Palette {
    uint32_t text = 0x1F1D1A, muted = 0x8A837A, grid = 0xF0ECE6, card = 0xFFFFFF, node = 0xF6F4F0, node_line = 0xDCD6CD, edge = 0x8A837A;
    std::vector<uint32_t> series = {0xC9683F, 0x2E5E9E, 0x2F7A45, 0x8A4FB0};
};
/// The drawing as a standalone SVG document.
std::string svg(const Drawing& drawing, const Palette& palette = {});

// ---- charts: ```chart blocks ----

struct Series {
    std::string name;
    std::vector<double> values;
};
/// `{"kind":"bar|line|area|donut|number","title","x":[...],"series":[{"name","values":[...]}],"unit"}`
struct Chart {
    std::string kind = "bar";
    std::string title, unit, note;
    std::vector<std::string> x;
    std::vector<Series> series;
};
/// Reads a chart block. Nothing, with `problem` set to a plain reason, when it can't be drawn: a number that isn't finite
/// or is beyond ±1e15 can't.
std::optional<Chart> parse_chart(const std::string& source, std::string& problem);
/// The chart as the block's JSON again.
std::string chart_json(const Chart& chart);
/// A value as an axis or label shows it, with the unit: "$6k", "41%", "1.2M", "3.5 kg".
std::string format_value(double value, const std::string& unit, bool compact = true);
/// Round steps for an axis from `low` to `high`: the tick values, lowest first.
std::vector<double> ticks(double low, double high, int wanted = 4);
/// The chart laid out at `width` × `height`: axes and grid lines, bars, lines, areas, a donut or one big number.
Drawing draw_chart(const Chart& chart, double width, double height);
/// The first column reads as dates or months ("Jan", "2026-03", "Q1", "Week 3").
bool looks_like_dates(const std::vector<std::string>& labels);
/// "Chart it" for a table: bars for its first number column, or a line of its number columns over the dates of the first.
/// Nothing when the table has no column of numbers.
std::optional<Chart> chart_from_table(const TableData& table);

// ---- diagrams: ```mermaid blocks ----

struct Node {
    std::string id, label;
    std::string shape = "box";  ///< box, round, diamond, circle
};
struct Edge {
    std::string from, to, label;
    bool dashed = false, arrow = true, thick = false;
};
struct Message {
    std::string from, to, text;
    bool dashed = false, arrow = true;
};
/// A flowchart (`flowchart`/`graph` LR, RL, TD, TB, BT) or a sequence diagram. Any other kind has `kind` empty and a
/// `problem` that says it isn't drawn yet. A `problem` also names a diagram with nothing in it, or too much.
struct Diagram {
    std::string kind;  ///< "flowchart", "sequence", or empty
    std::string direction = "LR";
    std::vector<Node> nodes;  ///< Flowchart nodes, or sequence participants, in the order they first appear.
    std::vector<Edge> edges;
    std::vector<Message> messages;
    std::string problem;
};
Diagram parse_mermaid(const std::string& source);
/// The diagram laid out: boxes in ranks along the direction with arrows and their labels, or participants with
/// lifelines and messages. Monospace node text.
Drawing draw_diagram(const Diagram& diagram);
/// "This kind of diagram isn't drawn yet".
extern const char* const kNotDrawn;

// ---- whether a block can be drawn (docs/design/review-fixes.md §10) ----

/// Under the source of a block that can't be read or drawn: "This block could not be drawn."
extern const char* const kUndrawn;
/// The drawing has something in it, every place in it is a number, and it isn't larger than a picture can be.
bool paintable(const Drawing& drawing);
/// A chart block's chart, and a mermaid block's drawing. Nothing when the block can't be read or drawn: it shows as its
/// source then. Neither throws, whatever the block says.
std::optional<Chart> drawable_chart(const std::string& source);
std::optional<Drawing> drawable_diagram(const std::string& source);
/// The table a block of a reply is, when every line of it can be read. A row may have fewer cells than the header, not more.
std::optional<TableData> readable_table(const std::string& block);
/// Lines that start with a bar were meant as a table when one of them is the row of dashes. Without it they are text.
bool meant_as_table(const std::string& block);
/// The line under a block that isn't drawn: kUndrawn, or kNotDrawn for a diagram of a kind Mason doesn't draw.
const char* undrawn_note(const std::string& language, const std::string& source);

// ---- long lines ----

/// Whether a text has a stretch of more than a thousand characters with nowhere to break a line: no space, and no
/// character of a script that is written without them. Wrapped at words, each of its lines would be looked for in all
/// that is left of the stretch, for minutes; such a text wraps at any character (docs/design/review-fixes.md §25).
bool unbroken(const std::string& text);

// ---- code ----

/// What a code block's header says: the file and lines it names (` ```js path=src/checkout.js:18-22 `, or a path on the
/// line before the fence), or else its language.
struct CodeInfo {
    std::string language, path;
    int first = 0, last = 0;
    std::string label() const;  ///< "src/checkout.js · lines 18–22", "src/app.py · line 3", "js", "Code"
};
/// `fence` is the opening fence line; `line_before` the last line of prose above it.
CodeInfo code_info(const std::string& fence, const std::string& line_before);
/// The code inside a fenced block, without the fence lines.
std::string fence_body(const std::string& block);
/// The fence line's language word: "chart", "mermaid", "js", or empty.
std::string fence_language(const std::string& block);

enum class Token { Plain, Keyword, String, Number, Comment, Name };
struct Piece {
    Token kind = Token::Plain;
    std::string text;
};
/// The code's lines split into coloured pieces by language: keywords, strings, numbers, comments and called names.
std::vector<std::vector<Piece>> highlight(const std::string& code, const std::string& language);

// ---- pictures and files ----

struct Picture {
    std::string alt, source;
};
/// Markdown images in a piece of prose: `![alt](path)`.
std::vector<Picture> pictures(const std::string& text);
/// The prose without its image references.
std::string without_pictures(const std::string& text);
/// A file a reply made or names that has something to look at: HTML, PDF, a picture, CSV. The badge is its kind.
std::string file_badge(const std::string& path);
/// Project files of those kinds that the reply names (in backticks or as a plain path), in reply order, each once.
std::vector<std::string> named_files(const std::string& text);
/// The result card's file list (docs/design/asks.md §3): the first 3 changed files, then a line for the rest.
constexpr size_t kResultFileRows = 3;
/// Whether Open on a changed file shows it in Preview (an HTML page) rather than in the file viewer.
bool opens_in_preview(const std::string& path);
/// "2 more files" for the files past the card's rows, or nothing when all are listed.
std::string more_in_changes(size_t files);

// ---- inline Markdown ----

/// A run of text inside a line: **bold**, *italic* (or _italic_), `code`, or a [link](address).
struct Span {
    std::string text;
    bool bold = false, italic = false, code = false;
    std::string link;
};
/// A line of inline Markdown as runs of text; markers that open nothing stay as written.
std::vector<Span> inline_spans(const std::string& text);
/// The words without their inline Markdown markers: "**Temporary** `x`" -> "Temporary x".
std::string plain_inline(const std::string& text);

// ---- tables ----

/// The table as Markdown, or as CSV (CSV holds the words without Markdown markers).
std::string table_markdown(const TableData& table);
std::string table_csv(const TableData& table);
/// A column of numbers is right-aligned.
bool numeric_column(const TableData& table, size_t column);
/// The table as aligned columns for a terminal, numbers to the right; box rules only when `rules`. Cells show their
/// words without Markdown markers. With `width`, text columns wrap so each line fits that many characters (numbers
/// never wrap). With `styled`, the header and **bold** words are bold.
std::vector<std::string> table_lines(const TableData& table, bool rules, int width = 0, bool styled = false, const std::string& escape = "\x1b");
/// Rows sorted by one column (numbers by value), for Preview.
TableData sorted(const TableData& table, size_t column, bool descending);
/// The tables a reply holds, with no row limit below ~2000 (Preview shows them all).
std::vector<TableData> tables(const std::string& text);

// ---- what a reply shows, in order (for Preview's picker and the command line) ----

struct Visual {
    std::string kind;   ///< "chart", "table", "diagram", "code", "picture", "page"
    std::string title;  ///< "Revenue by month", "Table · 4 rows", "Diagram", "reports/revenue.html"
    std::string source; ///< The block's text: chart JSON, mermaid source, the table's Markdown, a path
    size_t index = 0;   ///< Which of its kind in the reply, from 0.
};
/// The charts, tables, diagrams, pictures and named pages in a reply, in reply order.
std::vector<Visual> visuals(const std::string& reply);
/// A file name from a title: "Revenue by month" → "revenue-by-month".
std::string slug(const std::string& title);

/// The command line's line for a chart, diagram or picture: `▸ Chart “Revenue by month” saved to .mason/out/revenue-by-month.svg`.
std::string saved_line(const std::string& kind, const std::string& title, const std::string& where);
/// Writes the chart or diagram block as an SVG under `folder` (created when missing) and returns its path relative to
/// `root`, or an empty path with `problem` set when it can't be drawn.
std::string save_svg(const Drawing& drawing, const std::string& title, const fs::path& root, const fs::path& folder, std::string& problem);

/// A short note for the chat and ask system prompts that teaches the model the chart block.
extern const char* const kPromptNote;

}  // namespace mason::visuals
