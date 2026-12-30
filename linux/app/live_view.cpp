#include "live_view.hpp"

#include "design.hpp"
#include "rich_view.hpp"
#include "window.hpp"
#include "step_out.hpp"

#include <cctype>

namespace mason::app {

namespace {
/// What a thinking row shows: while it runs, the last 3000 characters; once done, all of it.
std::string thinking_shown(const std::string& text, bool running) {
    if (!running || text.size() <= 3000) return text;  // 3000 bytes or fewer is at most 3000 characters
    return utf8_length(text) > 3000 ? "…" + utf8_suffix(text, 3000) : text;
}
}  // namespace


namespace {

/// Prose, a heading or a list as Pango markup.
std::string block_markup(const live::Block& block) {
    std::string markup;
    for (const std::string& line : split(replace_all(block.text, "\r\n", "\n"), '\n')) {
        const std::string trimmed = trim(line);
        if (trimmed.empty()) continue;
        std::string shown;
        // A heading still being written may be only its hashes so far.
        if (starts_with(trimmed, "#")) shown = "<b>" + escape(trim(trimmed.substr(std::min(trimmed.size(), trimmed.find_first_not_of('#'))))) + "</b>";
        else shown = inline_markup(line);
        markup += (markup.empty() ? "" : "\n") + shown;
    }
    return markup;
}

/// The code inside a fence, without the fence lines.
std::string fence_body(const std::string& text) {
    std::vector<std::string> lines = split(replace_all(text, "\r\n", "\n"), '\n');
    if (!lines.empty() && starts_with(trim(lines.front()), "```")) lines.erase(lines.begin());
    while (!lines.empty() && trim(lines.back()).empty()) lines.pop_back();
    if (!lines.empty() && starts_with(trim(lines.back()), "```")) lines.pop_back();
    return join(lines, "\n");
}

Gtk::Label* code_label(Gtk::Widget*& root, const std::string& code) {
    auto* label = text_label(code);
    label->set_wrap(false);
    label->add_css_class("monospace");
    auto* scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
    scroll->set_policy(Gtk::PolicyType::AUTOMATIC, Gtk::PolicyType::NEVER);
    scroll->set_child(*label);
    scroll->add_css_class("code-block");
    root = scroll;
    return label;
}

/// One list line: how deep it is indented, its marker (empty for a continuation line) and its text.
struct ListLine {
    size_t indent = 0;
    std::string marker, text;
};
ListLine list_line(const std::string& line) {
    ListLine found;
    size_t at = 0;
    while (at < line.size() && (line[at] == ' ' || line[at] == '\t')) found.indent += line[at++] == '\t' ? 4 : 1;
    const std::string rest = line.substr(at);
    if (starts_with(rest, "- ") || starts_with(rest, "* ") || starts_with(rest, "+ ")) {
        found.marker = "-";
        found.text = trim(rest.substr(2));
        return found;
    }
    size_t digits = 0;
    while (digits < rest.size() && std::isdigit(static_cast<unsigned char>(rest[digits]))) digits++;
    if (digits > 0 && digits + 1 < rest.size() && (rest[digits] == '.' || rest[digits] == ')') && rest[digits + 1] == ' ') {
        found.marker = rest.substr(0, digits) + ".";
        found.text = trim(rest.substr(digits + 2));
        return found;
    }
    found.text = trim(rest);
    return found;
}

}  // namespace

Gtk::Widget* table_grid(const std::string& text) {
    if (const std::optional<TableData> table = visuals::readable_table(text)) return table_block(*table);
    return visuals::meant_as_table(text) ? undrawn_block("Table", trim(text), "markdown") : nullptr;
}

Gtk::Widget* list_widget(const std::string& text) {
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 4);
    box->add_css_class("md-list");
    std::vector<size_t> indents;
    Gtk::Label* last = nullptr;
    std::string last_text;
    for (const std::string& line : split(replace_all(text, "\r\n", "\n"), '\n')) {
        if (trim(line).empty()) continue;
        const ListLine item = list_line(line);
        if (item.marker.empty() && last) {
            // A line that carries on the item above joins its text.
            last_text += " " + item.text;
            last->set_markup(inline_markup(last_text));
            continue;
        }
        // How deep it is: each deeper indent than the one before opens a level, a shallower one closes levels.
        while (!indents.empty() && indents.back() > item.indent) indents.pop_back();
        if (indents.empty() || indents.back() < item.indent) indents.push_back(item.indent);
        const size_t level = indents.size() - 1;
        auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
        row->set_margin_start(static_cast<int>(std::min<size_t>(level, 6) * 20));
        static const char* const bullets[] = {"\u2022", "\u25e6", "\u25aa"};
        auto* marker = Gtk::make_managed<Gtk::Label>(item.marker == "-" ? bullets[level % 3] : item.marker.empty() ? "\u2022" : item.marker);
        marker->set_valign(Gtk::Align::START);
        marker->set_xalign(1);
        marker->set_width_chars(item.marker.size() > 1 ? static_cast<int>(item.marker.size()) : 2);
        marker->add_css_class(item.marker.size() > 1 ? "tabular" : "list-marker");
        auto* words = text_label("");
        words->set_hexpand(true);
        words->set_markup(inline_markup(item.text));
        row->append(*marker);
        row->append(*words);
        box->append(*row);
        last = words;
        last_text = item.text;
    }
    return box;
}

namespace {
Gtk::Widget* drawn_block(const live::Block& block, const TableRenderer& table, const std::string& line_before) {
    if (block.kind == "code") {
        if (!block.closed) {
            Gtk::Widget* root = nullptr;
            code_label(root, fence_body(block.text));
            return root;
        }
        // A chart or a diagram is drawn; any other code sits in a card with its file or language, Copy and Open file.
        const std::string language = visuals::fence_language(block.text);
        // A reply's SVG is drawn; its HTML gets Open in Design (design-tools.md §4.1).
        if (svg_fence(block.text)) return svg_block(fence_body(block.text));
        if (language == "html") return html_block(block.text, line_before);
        if (language == "chart") return chart_block(fence_body(block.text));
        if (language == "mermaid") return diagram_block(fence_body(block.text));
        return code_block(block.text, line_before);
    }
    if (block.kind == "table") {
        if (table && block.closed) {
            if (Gtk::Widget* drawn = table(block.text)) return drawn;
        }
        auto* label = text_label(trim(block.text));
        label->add_css_class("monospace");
        return label;
    }
    if (block.kind == "list") return list_widget(block.text);
    // Pictures in a paragraph are shown under its words.
    const std::vector<visuals::Picture> pictures = block.closed ? visuals::pictures(block.text) : std::vector<visuals::Picture>{};
    auto* label = text_label("");
    if (pictures.empty()) {
        label->set_markup(block_markup(block));
        return label;
    }
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
    live::Block words = block;
    words.text = visuals::without_pictures(block.text);
    if (!trim(words.text).empty()) {
        label->set_markup(block_markup(words));
        box->append(*label);
    }
    for (const visuals::Picture& picture : pictures) box->append(*picture_block(picture));
    return box;
}
}  // namespace

Gtk::Widget* block_widget(const live::Block& block, const TableRenderer& table, const std::string& line_before) {
    try {
        return drawn_block(block, table, line_before);
    } catch (const std::exception&) {
        const std::string language = block.kind == "code" ? visuals::fence_language(block.text) : "";
        if (block.kind == "code") return undrawn_block(language.empty() ? "Code" : language, fence_body(block.text), language);
        return undrawn_block(block.kind == "table" ? "Table" : "Text", trim(block.text), "markdown");
    }
}

namespace {
/// The last line of a prose block, which may name the file of the code under it.
std::string last_line(const live::Block& block) {
    if (block.kind == "code" || block.kind == "table") return "";
    const std::vector<std::string> lines = split(trim(replace_all(block.text, "\r\n", "\n")), '\n');
    return lines.empty() ? "" : lines.back();
}
}  // namespace

Gtk::Widget* answer_view(const std::string& text, const TableRenderer& table) {
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
    std::string before;
    for (const live::Block& block : live::blocks(text, true)) {
        box->append(*block_widget(block, table, before));
        before = last_line(block);
    }
    return box;
}

Gtk::Widget* answer_view(const std::string& text) { return answer_view(text, table_grid); }

// ---- StreamingText ----------------------------------------------------------------------------------------------

StreamingText::StreamingText(TableRenderer table) : box_(Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8)), table_(std::move(table)) {}

void StreamingText::set(const std::string& text, bool final) {
    if (frozen_ > text.size()) return;
    const std::string rest = text.substr(frozen_);
    const std::vector<live::Block> found = live::blocks(rest, final);
    const live::Block* open = nullptr;
    size_t advanced = 0;
    for (const live::Block& block : found) {
        if (!block.closed) {
            open = &block;
            break;
        }
        const std::string kind = block.kind == "code" || block.kind == "table" || block.kind == "list" ? block.kind : "prose";
        if (tail_ && kind == tail_kind_ && kind != "list" && kind != "code" && !(kind == "table" && table_) && visuals::pictures(block.text).empty()) {
            // The tail was this block while it was open: it stays where it is, with its last words, and is kept.
            if (kind == "code") tail_label_->set_text(fence_body(block.text));
            else if (kind == "table") tail_label_->set_text(trim(block.text));
            else tail_label_->set_markup(block_markup(block));
            tail_ = nullptr;
            tail_label_ = nullptr;
            tail_kind_.clear();
            tail_text_.clear();
        } else {
            // A closed block is made once, in front of the tail, and never touched again.
            Gtk::Widget* made = block_widget(block, table_, line_before_);
            if (tail_) {
                box_->insert_child_after(*made, *tail_);
                box_->reorder_child_after(*tail_, *made);
            } else {
                box_->append(*made);
            }
        }
        frozen_count_++;
        advanced = block.end;
        line_before_ = last_line(block);
    }
    frozen_ += advanced;
    set_tail(open);
}

void StreamingText::set_tail(const live::Block* block) {
    std::string kind = !block ? "" : block->kind == "code" || block->kind == "table" || block->kind == "list" ? block->kind : "prose";
    // An SVG still streaming is drawn as it comes, at most every 250 ms.
    if (kind == "code" && svg_fence(block->text)) kind = "svg";
    if (kind != tail_kind_ && tail_) {
        svg_timer_.disconnect();
        box_->remove(*tail_);
        tail_ = nullptr;
        tail_label_ = nullptr;
        tail_text_.clear();
    }
    tail_kind_ = kind;
    if (!block) return;
    if (block->text == tail_text_ && tail_) return;
    tail_text_ = block->text;
    if (kind == "svg") {
        if (!tail_) {
            tail_ = svg_sheet();
            tail_label_ = nullptr;
            box_->append(*tail_);
        }
        const auto now = std::chrono::steady_clock::now();
        const auto since = std::chrono::duration_cast<std::chrono::milliseconds>(now - svg_painted_).count();
        if (since >= 250) {
            svg_painted_ = now;
            paint_svg(*tail_, fence_body(tail_text_));
        } else if (!svg_timer_.connected()) {
            // The latest part is painted when the 250 ms are up; the finished block gets one final paint.
            svg_timer_ = Glib::signal_timeout().connect([this] {
                if (tail_ && tail_kind_ == "svg") {
                    svg_painted_ = std::chrono::steady_clock::now();
                    paint_svg(*tail_, fence_body(tail_text_));
                }
                return false;
            }, static_cast<unsigned>(250 - since));
        }
        return;
    }
    if (kind == "list") {
        // An open list is laid out again as it grows: it is small, and it is the only part read again.
        Gtk::Widget* made = list_widget(block->text);
        if (tail_) {
            box_->insert_child_after(*made, *tail_);
            box_->remove(*tail_);
        } else {
            box_->append(*made);
        }
        tail_ = made;
        tail_label_ = nullptr;
        return;
    }
    if (!tail_) {
        if (kind == "code") {
            tail_label_ = code_label(tail_, "");
        } else {
            tail_label_ = text_label("");
            if (kind == "table") tail_label_->add_css_class("monospace");
            tail_ = tail_label_;
        }
        box_->append(*tail_);
    }
    // Only the open block is read again: its label gets the new words in place.
    if (kind == "code") tail_label_->set_text(fence_body(block->text));
    else if (kind == "table") tail_label_->set_text(trim(block->text));
    else tail_label_->set_markup(block_markup(*block));
}

// ---- LiveView ---------------------------------------------------------------------------------------------------

LiveView::LiveView(bool line, TableRenderer table)
    : box_(Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 10)), items_(Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8)), table_(std::move(table)) {
    box_->add_css_class("live-turn");
    box_->append(*items_);
    if (!line) return;
    // One steady activity line for the whole run: a spinner, a phrase and the elapsed time, always the same height.
    line_ = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    line_->add_css_class("activity-line");
    line_spinner_ = Gtk::make_managed<Gtk::Spinner>();
    line_spinner_->set_size_request(12, 12);
    line_spinner_->start();
    line_phrase_ = Gtk::make_managed<Gtk::Label>("Getting ready");
    line_phrase_->set_xalign(0);
    line_phrase_->add_css_class("dim-label");
    line_time_ = Gtk::make_managed<Gtk::Label>("\u00b7 0s");
    line_time_->add_css_class("dim-label");
    line_time_->add_css_class("tabular");
    line_->append(*line_spinner_);
    line_->append(*line_phrase_);
    line_->append(*line_time_);
    box_->append(*line_);
}

LiveView::Row LiveView::make(const live::Item& item) {
    Row row;
    row.kind = item.kind;
    made_++;
    if (item.kind == live::ItemKind::Text) {
        row.text = std::make_shared<StreamingText>(table_);
        row.text->widget().add_css_class("answer");
        row.root = &row.text->widget();
        return row;
    }
    auto* header = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
    header->add_css_class("live-row");
    row.spinner = Gtk::make_managed<Gtk::Spinner>();
    row.spinner->set_size_request(12, 12);
    row.mark = Gtk::make_managed<Gtk::Image>();
    row.mark->set_pixel_size(14);
    row.label = Gtk::make_managed<Gtk::Label>();
    row.label->set_xalign(0);
    row.label->set_ellipsize(Pango::EllipsizeMode::MIDDLE);
    row.time = Gtk::make_managed<Gtk::Label>();
    row.time->add_css_class("dim-label");
    row.time->add_css_class("tabular");
    header->append(*row.spinner);
    header->append(*row.mark);
    header->append(*row.label);
    header->append(*row.time);
    if (item.kind == live::ItemKind::Thinking || item.kind == live::ItemKind::Tool) {
        // Thinking opens to what the model thought; a finished tool opens to its result.
        row.expander = Gtk::make_managed<Gtk::Expander>();
        row.expander->set_label_widget(*header);
        row.body = text_label("");
        row.body->add_css_class(item.kind == live::ItemKind::Thinking ? "dim-label" : "monospace");
        if (item.kind == live::ItemKind::Tool) {
            row.body->add_css_class("code-block");
            row.body->add_css_class("caption");
        }
        row.expander->set_child(*row.body);
        // Thinking starts folded, live and finished (docs/design/run-fixes.md §1): the header alone, like Codex and
        // Claude. Clicking it opens the thinking; the choice lasts for this row until the thread is drawn again.
        if (item.kind == live::ItemKind::Thinking) row.expander->set_expanded(live::kThinkingStartsOpen);
        row.root = row.expander;
        if (item.kind == live::ItemKind::Tool && item.tool == "web_search" && search_settings_) {
            // Under a search that fails: why, in the provider's words, and the way to change provider (search-providers.md §4).
            auto* column = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 4);
            column->append(*row.expander);
            row.search_note = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
            row.search_note->add_css_class("step-search-failed");
            row.search_note->set_margin_start(20);
            row.search_note->set_visible(false);
            column->append(*row.search_note);
            row.root = column;
        }
        if (item.kind == live::ItemKind::Tool && frame_thumbnail_ && (item.tool == "write_file" || item.tool == "create_file" || item.tool == "replace_file")) {
            // A frame being written (design-live.md §0, board F): a card with its live thumbnail takes the row's place
            // once the path is known to be a frame.
            auto* column = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
            column->append(*row.root);
            row.frame_card = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 12);
            row.frame_card->add_css_class("design-live-row");
            row.frame_card->set_visible(false);
            column->append(*row.frame_card);
            row.root = column;
        }
    } else {
        row.root = header;
    }
    if (item.kind == live::ItemKind::Thinking) row.root->add_css_class("thinking-row");
    return row;
}

void LiveView::times(Row& row, const live::Item& item) {
    if (!row.time) return;
    const int seconds = item.seconds();
    if (row.frame_time && !row.frame_path.empty()) row.frame_time->set_text(item.running() || seconds > 0 ? live::elapsed(seconds) : "");
    std::string shown;
    if (item.kind == live::ItemKind::Thinking) {
        row.label->set_text(live::thinking_header(item));
    } else if (item.state != kNoteState && (item.running() || seconds > 0)) {
        shown = "· " + live::elapsed(seconds);
    }
    row.time->set_text(shown);
    row.time->set_visible(!shown.empty());
}

void LiveView::refresh(Row& row, const live::Item& item) {
    row.version = item.version;
    if (row.text) {
        row.text->set(item.text, item.closed);
        return;
    }
    const bool running = item.running();
    if (row.shown_state != item.state) {
        row.shown_state = item.state;
        row.spinner->set_visible(running);
        if (running) row.spinner->start();
        else row.spinner->stop();
        // A note (a compaction) is one muted line: no mark, no time (small-model-harness.md §6).
        const bool note = item.state == kNoteState;
        row.mark->set_visible(!running && !note && item.kind != live::ItemKind::Thinking);
        if (note) row.label->add_css_class("dim-label");
        else row.label->remove_css_class("dim-label");
        // It is read to its end: a long one wraps.
        row.label->set_ellipsize(note ? Pango::EllipsizeMode::NONE : Pango::EllipsizeMode::MIDDLE);
        row.label->set_wrap(note);
        row.label->set_wrap_mode(Pango::WrapMode::WORD_CHAR);
        row.label->set_hexpand(note);
        for (const char* tone : {"success", "error", "warning"}) row.mark->remove_css_class(tone);
        const bool skipped = item.state == "skipped", denied = item.state == "denied";
        row.mark->set_from_icon_name(item.state == "completed" ? "emblem-ok-symbolic" : denied ? "action-unavailable-symbolic" : skipped ? "view-refresh-symbolic" : "dialog-error-symbolic");
        row.mark->add_css_class(item.state == "completed" ? "success" : denied || skipped ? "warning" : "error");
    }
    switch (item.kind) {
        case live::ItemKind::Preparing: row.label->set_text(running ? item.text : "Ready"); row.label->add_css_class("dim-label"); break;
        case live::ItemKind::Check: row.label->set_text(item.text); break;
        case live::ItemKind::Thinking: {
            // While it runs, the end of what it thought; the whole of it once done.
            if (row.expander->get_expanded() || !running) row.body->set_text(trim(thinking_shown(item.text, running)));
            break;
        }
        case live::ItemKind::Tool: {
            const std::string subject = item.activity ? item.activity->subject : item.subject;
            if (row.frame_card && (design::is_frame_path(trim(subject), "design") || design::is_frame_path(trim(subject), "designs"))) {
                if (row.frame_path.empty()) {
                    // The card: the thumbnail, the label and "Click to focus it in Design", the time at the right.
                    row.frame_path = trim(subject);
                    row.frame_spinner = Gtk::make_managed<Gtk::Spinner>();
                    row.frame_spinner->set_size_request(16, 16);
                    row.frame_spinner->set_valign(Gtk::Align::CENTER);
                    row.frame_card->append(*row.frame_spinner);
                    if (Gtk::Widget* thumbnail = frame_thumbnail_(row.frame_path)) row.frame_card->append(*thumbnail);
                    auto* words = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 2);
                    words->set_valign(Gtk::Align::CENTER);
                    words->set_hexpand(true);
                    row.frame_label = Gtk::make_managed<Gtk::Label>();
                    row.frame_label->set_xalign(0);
                    row.frame_label->add_css_class("design-live-title");
                    row.frame_label->set_ellipsize(Pango::EllipsizeMode::MIDDLE);
                    auto* hint = Gtk::make_managed<Gtk::Label>(design::kFocusInDesign);
                    hint->set_xalign(0);
                    hint->add_css_class("dim-label");
                    hint->add_css_class("caption");
                    words->append(*row.frame_label);
                    words->append(*hint);
                    row.frame_card->append(*words);
                    row.frame_time = Gtk::make_managed<Gtk::Label>();
                    row.frame_time->add_css_class("dim-label");
                    row.frame_time->add_css_class("tabular");
                    row.frame_time->set_valign(Gtk::Align::START);
                    row.frame_card->append(*row.frame_time);
                    auto click = Gtk::GestureClick::create();
                    click->signal_released().connect([focus = frame_focus_, path = row.frame_path](int, double, double) {
                        if (focus) Glib::signal_idle().connect_once([focus, path] { focus(path); });
                    });
                    row.frame_card->add_controller(click);
                    row.frame_card->set_cursor(Gdk::Cursor::create("pointer"));
                    row.frame_card->set_tooltip_text(design::kFocusInDesign);
                    if (row.expander) row.expander->set_visible(false);
                    row.frame_card->set_visible(true);
                }
                row.frame_label->set_text(live::tool_label(item.tool, row.frame_path, item.activity ? 0 : item.lines, running));
                row.frame_spinner->set_visible(running);
                if (running) row.frame_spinner->start();
                else row.frame_spinner->stop();
                const int seconds = item.seconds();
                row.frame_time->set_text(running || seconds > 0 ? live::elapsed(seconds) : "");
            }
            row.label->set_markup(escape(live::tool_label(item.tool, subject, item.activity ? 0 : item.lines, running)) +
                                  (item.state == "denied" ? "  <span alpha=\"60%\">· " + escape(item.activity && !item.activity->rule.empty() ? item.activity->rule : "declined") + "</span>"
                                   : item.state == "skipped" ? "  <span alpha=\"60%\">· skipped, repeated</span>" : ""));
            if (item.activity && !running) row.body->set_text(item.activity->result.empty() ? "No output." : utf8_prefix(item.activity->result, 6000));
            if (row.search_note && item.state == "failed" && !row.search_note->get_visible()) {
                const std::string why = item.activity ? trim(item.activity->result) : "";
                if (!why.empty()) {
                    auto* said = text_label(utf8_prefix(why, 300));
                    said->add_css_class("step-note");
                    said->set_hexpand(true);
                    row.search_note->append(*said);
                }
                auto* link = Gtk::make_managed<Gtk::Button>("Search settings");
                link->add_css_class("flat");
                link->add_css_class("note-text-button");
                link->set_valign(Gtk::Align::START);
                link->signal_clicked().connect([open = search_settings_] { open(); });
                row.search_note->append(*link);
                row.search_note->set_visible(true);
            }
            break;
        }
        case live::ItemKind::Text: break;
    }
    times(row, item);
}

bool LiveView::update(live::Turn& turn) {
    bool added = false;
    for (const live::Item& item : turn.items) {
        auto found = rows_.find(item.id);
        if (found == rows_.end()) {
            Row row = make(item);
            items_->append(*row.root);
            found = rows_.emplace(item.id, std::move(row)).first;
            added = true;
            refresh(found->second, item);
        } else if (found->second.version != item.version) {
            refresh(found->second, item);
        }
    }
    // The rows of a reply that was thrown away go.
    if (rows_.size() > turn.items.size()) {
        std::erase_if(rows_, [&](const auto& row) {
            const bool gone = std::none_of(turn.items.begin(), turn.items.end(), [&](const live::Item& item) { return item.id == row.first; });
            if (gone) items_->remove(*row.second.root);
            return gone;
        });
    }
    if (line_) {
        line_phrase_->set_text(turn.phrase());
        line_time_->set_text("\u00b7 " + live::elapsed(static_cast<int>(std::chrono::duration_cast<std::chrono::seconds>(live::Clock::now() - turn.started).count())));
    }
    return added;
}

void LiveView::tick(live::Turn& turn) {
    for (const live::Item& item : turn.items) {
        auto found = rows_.find(item.id);
        if (found != rows_.end() && item.running()) times(found->second, item);
        // Thinking that was opened while running shows its words from then on.
        // The same 3000-character tail as refresh(), not the whole text on every tick.
        if (found != rows_.end() && found->second.expander && item.kind == live::ItemKind::Thinking && found->second.expander->get_expanded()) {
            found->second.body->set_text(trim(thinking_shown(item.text, item.running())));
        }
    }
    if (line_) {
        line_phrase_->set_text(turn.phrase());
        line_time_->set_text("\u00b7 " + live::elapsed(static_cast<int>(std::chrono::duration_cast<std::chrono::seconds>(live::Clock::now() - turn.started).count())));
    }
}

}  // namespace mason::app
