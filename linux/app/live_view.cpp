#include "live_view.hpp"

#include "window.hpp"

namespace mason::app {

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
        else if (starts_with(trimmed, "- ") || starts_with(trimmed, "* ") || starts_with(trimmed, "+ ")) shown = "• " + inline_markup(trimmed.substr(2));
        else shown = inline_markup(block.kind == "list" ? trimmed : line);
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

}  // namespace

Gtk::Widget* block_widget(const live::Block& block, const TableRenderer& table) {
    if (block.kind == "code") {
        Gtk::Widget* root = nullptr;
        code_label(root, fence_body(block.text));
        return root;
    }
    if (block.kind == "table") {
        if (table && block.closed) {
            if (Gtk::Widget* drawn = table(block.text)) return drawn;
        }
        auto* label = text_label(trim(block.text));
        label->add_css_class("monospace");
        return label;
    }
    auto* label = text_label("");
    label->set_markup(block_markup(block));
    return label;
}

Gtk::Widget* answer_view(const std::string& text, const TableRenderer& table) {
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
    for (const live::Block& block : live::blocks(text, true)) box->append(*block_widget(block, table));
    return box;
}

Gtk::Widget* answer_view(const std::string& text) { return answer_view(text, nullptr); }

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
        const std::string kind = block.kind == "code" ? "code" : block.kind == "table" ? "table" : "prose";
        if (tail_ && kind == tail_kind_ && !(kind == "table" && table_)) {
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
            Gtk::Widget* made = block_widget(block, table_);
            if (tail_) {
                box_->insert_child_after(*made, *tail_);
                box_->reorder_child_after(*tail_, *made);
            } else {
                box_->append(*made);
            }
        }
        frozen_count_++;
        advanced = block.end;
    }
    frozen_ += advanced;
    set_tail(open);
}

void StreamingText::set_tail(const live::Block* block) {
    const std::string kind = block ? (block->kind == "code" ? "code" : block->kind == "table" ? "table" : "prose") : "";
    if (kind != tail_kind_ && tail_) {
        box_->remove(*tail_);
        tail_ = nullptr;
        tail_label_ = nullptr;
        tail_text_.clear();
    }
    tail_kind_ = kind;
    if (!block) return;
    if (block->text == tail_text_ && tail_) return;
    tail_text_ = block->text;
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
    line_phrase_->set_ellipsize(Pango::EllipsizeMode::END);
    line_phrase_->add_css_class("dim-label");
    line_time_ = Gtk::make_managed<Gtk::Label>("0s");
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
        row.root = row.expander;
    } else {
        row.root = header;
    }
    if (item.kind == live::ItemKind::Thinking) row.root->add_css_class("thinking-row");
    return row;
}

void LiveView::times(Row& row, const live::Item& item) {
    if (!row.time) return;
    const int seconds = item.seconds();
    std::string shown;
    if (item.kind == live::ItemKind::Thinking) {
        row.label->set_text(item.running() ? "Thinking · " + live::elapsed(seconds) : "Thought for " + live::elapsed(std::max(1, seconds)));
    } else if (item.running() || seconds > 0) {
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
        row.mark->set_visible(!running && item.kind != live::ItemKind::Thinking);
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
            const std::string shown = running && utf8_length(item.text) > 3000 ? "…" + utf8_suffix(item.text, 3000) : item.text;
            if (row.expander->get_expanded() || !running) row.body->set_text(trim(shown));
            break;
        }
        case live::ItemKind::Tool: {
            const std::string subject = item.activity ? item.activity->subject : item.subject;
            row.label->set_markup("<b>" + escape(live::tool_label(item.tool, subject, item.activity ? 0 : item.lines, running)) + "</b>" +
                                  (item.state == "denied" ? "  <span alpha=\"60%\">· declined</span>" : item.state == "skipped" ? "  <span alpha=\"60%\">· skipped, repeated</span>" : ""));
            if (item.activity && !running) row.body->set_text(item.activity->result.empty() ? "No output." : utf8_prefix(item.activity->result, 6000));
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
    if (line_) {
        line_phrase_->set_text(turn.phrase());
        line_time_->set_text(live::elapsed(static_cast<int>(std::chrono::duration_cast<std::chrono::seconds>(live::Clock::now() - turn.started).count())));
    }
    return added;
}

void LiveView::tick(live::Turn& turn) {
    for (const live::Item& item : turn.items) {
        auto found = rows_.find(item.id);
        if (found != rows_.end() && item.running()) times(found->second, item);
        // Thinking that was opened while running shows its words from then on.
        if (found != rows_.end() && found->second.expander && item.kind == live::ItemKind::Thinking && found->second.expander->get_expanded()) found->second.body->set_text(trim(item.text));
    }
    if (line_) {
        line_phrase_->set_text(turn.phrase());
        line_time_->set_text(live::elapsed(static_cast<int>(std::chrono::duration_cast<std::chrono::seconds>(live::Clock::now() - turn.started).count())));
    }
}

}  // namespace mason::app
