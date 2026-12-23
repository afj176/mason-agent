// The live turn on screen (docs/design/live-runs.md): rows added and updated by id, Markdown that grows block by
// block, and one activity line. Also draws a finished turn's items the same way, so nothing jumps when a run ends.
#pragma once
#include <gtkmm.h>

#include <chrono>
#include <functional>
#include <map>
#include <memory>

#include "live.hpp"

namespace mason::app {

/// Draws a closed table block, or returns nullptr when it is text.
using TableRenderer = std::function<Gtk::Widget*(const std::string& table)>;

/// A closed table as a card with Copy, Chart it and Open (docs/design/rich-replies.md §2), the same in a session's
/// thread and in Chat. One whose rows can't be read is its source; nullptr when the text was never a table.
Gtk::Widget* table_grid(const std::string& text);
/// A list block as rows: a marker (•, ◦, ▪ or the item's number) and its wrapped text, nested items indented.
Gtk::Widget* list_widget(const std::string& text);

/// One block of an answer: prose (with its pictures), a heading, a list, a fenced code block (a chart or diagram is
/// drawn) or a table. `line_before` is the last line of prose above it, which may name a code block's file. A block that
/// can't be made is its source, and never stops the rest of its reply (docs/design/review-fixes.md §10).
Gtk::Widget* block_widget(const live::Block& block, const TableRenderer& table = table_grid, const std::string& line_before = "");

/// Markdown that grows: closed blocks are made once and never touched again; only the open tail is updated.
class StreamingText {
public:
    explicit StreamingText(TableRenderer table = table_grid);
    ~StreamingText() { svg_timer_.disconnect(); }
    Gtk::Box& widget() { return *box_; }
    /// Shows `text`. It must start with what was shown before (text only grows). `final` closes the last block.
    void set(const std::string& text, bool final);
    /// How many widgets were made for closed blocks, for the tests.
    size_t frozen_blocks() const { return frozen_count_; }

private:
    void set_tail(const live::Block* block);
    Gtk::Box* box_;
    TableRenderer table_;
    size_t frozen_ = 0, frozen_count_ = 0;
    Gtk::Widget* tail_ = nullptr;
    Gtk::Label* tail_label_ = nullptr;
    std::string tail_kind_, tail_text_;
    std::string line_before_;
    /// A streaming SVG repaints at most every 250 ms.
    std::chrono::steady_clock::time_point svg_painted_{};
    sigc::connection svg_timer_;
};

class LiveView {
public:
    /// `line`: show the activity line under the last item (a running turn). `table` draws closed tables.
    explicit LiveView(bool line, TableRenderer table = table_grid);
    Gtk::Box& widget() { return *box_; }
    /// Adds rows for new items and updates the ones whose version moved. Returns true when a row was added.
    bool update(live::Turn& turn);
    /// Ticks the elapsed times and the activity line; called once a second.
    void tick(live::Turn& turn);
    /// How many rows were made: never more than the items, and never remade.
    size_t rows_made() const { return made_; }
    /// What "Search settings" under a failed web_search does (search-providers.md §4). Set before the first update;
    /// without it the failed search shows its words only in its result.
    void on_search_settings(std::function<void()> open) { search_settings_ = std::move(open); }
    /// A frame being written (docs/design/design-live.md §0): its row becomes `Drawing home.html · 212 lines` with a
    /// live 96×60 thumbnail made by `thumbnail`, and clicking it calls `focus` with the frame's path.
    void on_frame_rows(std::function<Gtk::Widget*(const std::string& path)> thumbnail, std::function<void(const std::string& path)> focus) {
        frame_thumbnail_ = std::move(thumbnail);
        frame_focus_ = std::move(focus);
    }

private:
    struct Row {
        uint64_t version = 0;
        live::ItemKind kind = live::ItemKind::Text;
        Gtk::Widget* root = nullptr;
        Gtk::Spinner* spinner = nullptr;
        Gtk::Image* mark = nullptr;
        Gtk::Label* label = nullptr;
        Gtk::Label* time = nullptr;
        Gtk::Expander* expander = nullptr;
        Gtk::Label* body = nullptr;
        std::shared_ptr<StreamingText> text;
        std::string shown_state;
        /// A web_search row: why it failed and the Search settings link, filled once it fails.
        Gtk::Box* search_note = nullptr;
        /// A write row: the frame card shown in place of the plain row once its path is a frame.
        Gtk::Box* frame_card = nullptr;
        Gtk::Label* frame_label = nullptr;
        Gtk::Label* frame_time = nullptr;
        Gtk::Spinner* frame_spinner = nullptr;
        std::string frame_path;
    };
    Row make(const live::Item& item);
    void refresh(Row& row, const live::Item& item);
    void times(Row& row, const live::Item& item);
    Gtk::Box* box_;
    Gtk::Box* items_;
    Gtk::Box* line_ = nullptr;
    Gtk::Spinner* line_spinner_ = nullptr;
    Gtk::Label* line_phrase_ = nullptr;
    Gtk::Label* line_time_ = nullptr;
    TableRenderer table_;
    std::map<std::string, Row> rows_;
    size_t made_ = 0;
    std::function<void()> search_settings_;
    std::function<Gtk::Widget*(const std::string&)> frame_thumbnail_;
    std::function<void(const std::string&)> frame_focus_;
};

}  // namespace mason::app
