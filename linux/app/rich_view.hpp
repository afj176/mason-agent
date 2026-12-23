// Rich replies in the thread (docs/design/rich-replies.md): every table, chart, diagram, code block and picture in a
// reply sits in a card with a 34 px header (a plain label at the left, quiet word buttons at the right), and every
// Open shows the item in the side panel's Preview. Charts and diagrams are drawn with Cairo from visuals::Drawing.
#pragma once
#include <gtkmm.h>

#include <functional>
#include <string>

#include "chat.hpp"
#include "visuals.hpp"

namespace mason::app {

/// Something shown in Preview: a chart, table, diagram or picture from a reply, or a page (`source` is its path).
struct PreviewItem {
    std::string kind, title, source;
    bool operator==(const PreviewItem&) const = default;
    bool empty() const { return kind.empty(); }
};

/// What a reply's buttons talk to. The window fills it in; with nothing set, Open and Open file do nothing.
struct RichHost {
    std::function<void(const PreviewItem&)> open;
    std::function<void(const std::string& path, int line)> open_file;
    /// The project folder, to tell project files from others and to find pictures.
    std::function<std::string()> workspace;
    /// The item Preview shows now, so its block in the thread says "Showing in Preview".
    std::function<PreviewItem()> showing;
    /// Open in Design on a reply's ```html block: saves it as a new frame and focuses it (design-tools.md §4.1).
    std::function<void(const std::string& html)> open_in_design;
};
RichHost& rich_host();

/// The 34 px header of a block card: `label` at the left (monospace for a file), then word buttons.
Gtk::Box* block_header(const std::string& label, bool mono = false);
/// A quiet word button for a block header.
Gtk::Button* header_word(const std::string& text, const std::string& tip);
/// A table: `Table · N rows` · Copy · Chart it · Open, then the grid (numbers right-aligned), at most 200 rows here.
Gtk::Widget* table_block(const TableData& table);
/// A ```chart block drawn inline (~170 px): title · Copy image · Save · Open. One that can't be drawn is its source.
Gtk::Widget* chart_block(const std::string& source);
/// A ```mermaid block drawn inline: Diagram · Show source · Copy image · Open. One that can't be drawn is its source.
Gtk::Widget* diagram_block(const std::string& source);
/// A block that can't be read or drawn: its source in a code box, and a muted line under it that says so
/// (docs/design/review-fixes.md §10).
Gtk::Widget* undrawn_block(const std::string& label, const std::string& source, const std::string& language);
/// A fenced code block: the file and lines (or the language) · Copy · Open file, coloured by language.
Gtk::Widget* code_block(const std::string& block, const std::string& line_before);
/// True for a ```svg block, or an ```xml block that is an SVG picture.
bool svg_fence(const std::string& block);
/// A reply's SVG drawn inline on a white sheet, fitted inside 560×420 and never larger than its own size; scripts,
/// foreignObject, handlers and javascript: links are taken out, and a part-written one is closed (design::safe_svg).
Gtk::Widget* svg_block(const std::string& source);
/// The white sheet alone, for a picture that is still arriving.
Gtk::Widget* svg_sheet();
/// Paints `source` on a sheet (again, as it streams). False when it is no picture that can be drawn.
bool paint_svg(Gtk::Widget& sheet, const std::string& source);
/// A ```html block: the code card with Open in Design under it.
Gtk::Widget* html_block(const std::string& block, const std::string& line_before);
/// A Markdown picture: shown at most 480 px wide, with Open for full size.
Gtk::Widget* picture_block(const visuals::Picture& picture);
/// A file the reply made or names: badge, name, "new file · N lines", Open.
Gtk::Widget* file_row(const std::string& path, const std::string& detail);

/// A drawing in a widget: scaled down to fit its width, never up. `layout` lays a chart out again at the width it gets.
/// `failed` runs when it can't be painted: it puts the source in its place.
Gtk::Widget* drawing_view(const visuals::Drawing& drawing, std::function<void()> failed, std::function<visuals::Drawing(double width, double height)> layout = nullptr, int height = 0);
/// Paints a drawing with the theme's colours.
void paint(const Cairo::RefPtr<Cairo::Context>& cr, const visuals::Drawing& drawing);
/// The theme's colours for a drawing written as SVG.
visuals::Palette palette();
/// Puts a picture of the drawing on the clipboard.
void copy_image(Gtk::Widget& from, const visuals::Drawing& drawing);
/// Asks where to save the drawing, as PNG or SVG.
void save_drawing(Gtk::Widget& from, const visuals::Drawing& drawing, const std::string& title);
/// Text on the clipboard.
void copy_text(Gtk::Widget& from, const std::string& text);

/// Preview's view of a chart, table, diagram or picture (VisualsOpen board): its own toolbar under the picker, then
/// the item large. Used in the side panel and, from Chat, in a window of its own.
Gtk::Widget* preview_viewer(const PreviewItem& item, const std::string& workspace);

}  // namespace mason::app
