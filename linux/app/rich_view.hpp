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
};
RichHost& rich_host();

/// The 34 px header of a block card: `label` at the left (monospace for a file), then word buttons.
Gtk::Box* block_header(const std::string& label, bool mono = false);
/// A quiet word button for a block header.
Gtk::Button* header_word(const std::string& text, const std::string& tip);
/// A table: `Table · N rows` · Copy · Chart it · Open, then the grid (numbers right-aligned), at most 200 rows here.
Gtk::Widget* table_block(const TableData& table);
/// A ```chart block drawn inline (~170 px): title · Copy image · Save · Open. A bad block shows as code with the reason.
Gtk::Widget* chart_block(const std::string& source);
/// A ```mermaid block drawn inline: Diagram · Show source · Copy image · Open. Other kinds show as code with a note.
Gtk::Widget* diagram_block(const std::string& source);
/// A fenced code block: the file and lines (or the language) · Copy · Open file, coloured by language.
Gtk::Widget* code_block(const std::string& block, const std::string& line_before);
/// A Markdown picture: shown at most 480 px wide, with Open for full size.
Gtk::Widget* picture_block(const visuals::Picture& picture);
/// A file the reply made or names: badge, name, "new file · N lines", Open.
Gtk::Widget* file_row(const std::string& path, const std::string& detail);

/// A drawing in a widget: scaled down to fit its width, never up. `layout` lays a chart out again at the width it gets.
Gtk::Widget* drawing_view(const visuals::Drawing& drawing, std::function<visuals::Drawing(double width, double height)> layout = nullptr, int height = 0);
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
