// Discover on the Models page (docs/design/discover.md): the page of the day and the search (discover_page.cpp), and one
// model, what was made from it and models side by side (discover_model.cpp). What it shows is in DiscoverState.
#pragma once
#include <gtkmm.h>

#include "controller.hpp"
#include "discover_state.hpp"

namespace mason::app {

/// Puts its children in rows, as many side by side as there is room for.
class WrapRow : public Gtk::Widget {
public:
    explicit WrapRow(int spacing = 8, int line_spacing = 8);
    ~WrapRow() override;
    void append(Gtk::Widget& child);

protected:
    Gtk::SizeRequestMode get_request_mode_vfunc() const override { return Gtk::SizeRequestMode::HEIGHT_FOR_WIDTH; }
    void measure_vfunc(Gtk::Orientation orientation, int for_size, int& minimum, int& natural, int& minimum_baseline, int& natural_baseline) const override;
    void size_allocate_vfunc(int width, int height, int baseline) override;

private:
    void let_go();
    /// Goes through the rows for a width; `place` gets each child with its place. Returns the height.
    int lay_out(int width, const std::function<void(Gtk::Widget&, int x, int y, int width, int height)>& place) const;
    const int spacing_, line_spacing_;
};

/// A maker's picture, or the first letter of its name until there is one.
Gtk::Widget* maker_logo(DiscoverState& state, const std::string& maker, int size);
/// "Models", the four tabs with their news, and at the right the computer's graphics or a page's own tools. The same on
/// every page, so the tabs stay where they are; news only changes its words.
class ModelsTabs : public Gtk::Box {
public:
    /// `page` is the one on show ("card", "discover", "files" or "engine") and `open` goes to another. `tools` stand at
    /// the right in place of the graphics, and under the tabs when there is no room.
    ModelsTabs(Controller& controller, const std::string& page, std::function<void(const std::string&)> open, Gtk::Widget* tools = nullptr);
    void refresh();
    /// How wide the page is now.
    void set_room(int width);

private:
    struct Tab {
        std::string page, name;
        Gtk::Button* button;
        Gtk::Label* news;
        Gtk::Box* dot;
    };
    Controller& controller_;
    const std::string page_;
    std::vector<Tab> tabs_;
    Gtk::Box line_{Gtk::Orientation::HORIZONTAL, 20}, title_, row_{Gtk::Orientation::HORIZONTAL, 2}, graphics_{Gtk::Orientation::HORIZONTAL, 8};
    Gtk::Label name_;
    Gtk::Widget* tools_;
    int room_ = 1116;
    void lay_out();
};

class DiscoverPage : public Gtk::Box {
public:
    struct Links {
        /// Goes to another of the Models pages.
        std::function<void(const std::string& page)> show;
        /// Opens a model on this computer on the card.
        std::function<void(const std::string& path)> card;
        std::function<void(const std::string& heading, const std::string& body)> tell;
    };
    DiscoverPage(Controller& controller, Links links);
    ~DiscoverPage() override;
    /// Draws the page when what it shows has changed. It holds still while one of its menus is open.
    void refresh();
    /// The page came on screen: the day's list is read when it is a day old.
    void opened();
    void focus_search();
    /// Opens a search with these words.
    void search(const std::string& text);

private:
    using Hit = discover::Hit;
    using Name = std::function<std::string(const Hit&)>;
    Controller& controller_;
    DiscoverState& state_;
    const Links links_;
    const std::shared_ptr<bool> alive_ = std::make_shared<bool>(true);
    Gtk::ScrolledWindow scroll_;
    /// The tabs and the search box, kept through every redraw; the way back stands in for them on the other pages.
    Gtk::Box top_{Gtk::Orientation::VERTICAL, 18}, slot_{Gtk::Orientation::VERTICAL, 0};
    ModelsTabs tabs_;
    Gtk::Entry box_;
    Gtk::Label hint_{"Ctrl F"};
    std::unique_ptr<Gtk::Box> body_;
    std::string shown_, before_;
    int turn_ = 0, open_menus_ = 0, room_ = 2, width_ = 1116;
    bool typing_ = true, queued_ = false, following_ = false;
    size_t spotlight_ = 0;
    sigc::connection wait_;

    /// Draws soon, once for several changes in a row.
    void soon_refresh();
    void measure_room();
    void set_text(const std::string& text);
    void typed();
    Gtk::Box* page();

    // ---- pieces ----
    Gtk::Label* text(const std::string& words, std::initializer_list<const char*> classes = {}) const;
    Gtk::Label* prose(const std::string& words, int lines, std::initializer_list<const char*> classes = {}) const;
    Gtk::Label* heading(const std::string& words, const char* size) const;
    Gtk::Widget* fit_line(const discover::Fit& fit) const;
    Gtk::Box* panel(int spacing) const;
    /// A surface that is a button.
    Gtk::Button* tile(Gtk::Widget& content, const std::string& name, std::function<void()> click, const char* css, bool chosen = false) const;
    Gtk::Button* act(const std::string& words, std::function<void()> click, bool main = false, const char* icon = "") const;
    Gtk::Button* chip(const std::string& words, const std::string& name, std::function<void()> click, bool on = false, const char* icon = "") const;
    /// A button with a menu of its own; the page holds still while it is open.
    Gtk::MenuButton* menu(Gtk::Widget& face, const std::string& name, Gtk::Widget& content, const char* css);
    /// The one button that gets a model, or opens it when it is here. Null when there is nothing to get.
    Gtk::Button* get_or_use(const discover::Model& model, const discover::Fit& fit, bool main);
    std::string about(const discover::Model& model, bool licence = false, bool released = false) const;
    void open(const discover::Model& model) { state_.go({DiscoverState::Step::Model, model.id}); }

    // ---- the page of the day and the search ----
    void fill_day(Gtk::Box& page);
    Gtk::Widget* waiting() const;
    Gtk::Widget* spotlight(const std::vector<Hit>& shown, const std::vector<Hit>& all, const discover::Day& day, const Name& name);
    Gtk::Widget* trend_card(const Hit& hit, const std::string& name);
    Gtk::Widget* coding_card(const std::vector<Hit>& hits, const discover::Day& day, const Name& name);
    Gtk::Widget* small_card(const std::vector<Hit>& hits, const Name& name);
    void fill_search(Gtk::Box& page);
    Gtk::Widget* result_row(const Hit& hit, const std::string& name, bool chosen, bool preview);
    Gtk::Widget* preview(const Hit& hit, const std::string& name, const std::vector<Hit>& matches);

    // ---- one model, what was made from it, and models side by side ----
    void fill_model(Gtk::Box& page, const std::string& id);
    Gtk::Widget* abilities(const discover::Model& model) const;
    /// What fits: the card's own words, bar and rules, then the builds to pick from.
    void fill_fit(Gtk::Box& block, const discover::Model& model, const discover::Fit& fit, bool whole);
    std::optional<model_card::Card> card_of(const discover::Model& model, const discover::Fit& fit);
    Gtk::Widget* build_tile(const discover::Model& model, const std::string& label, const HubBuild& build, bool chosen, bool whole);
    Gtk::Widget* all_builds(const discover::Model& model, const std::vector<HubBuild>& builds, const std::string& chosen);
    Gtk::Widget* score_card(const discover::Model& model, const discover::Fit& fit);
    Gtk::Widget* made_card(const discover::Model& model);
    Gtk::Widget* alike_card(const std::vector<std::pair<Hit, std::string>>& alike);
    void fill_made(Gtk::Box& page, const DiscoverState::Spot& spot);
    void fill_compare(Gtk::Box& page, const std::vector<std::string>& ids);
    void open_on_hub(const std::string& id);
};

}  // namespace mason::app
