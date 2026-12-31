// Discover on the Models page (docs/design/discover.md): the page of the day and the search (discover_page.cpp), and one
// model, what was made from it and models side by side (discover_model.cpp). What it shows is in DiscoverState.
#pragma once
#include <gtkmm.h>

#include "controller.hpp"
#include "discover_state.hpp"

namespace mason::app {

/// Puts its children in rows, as many side by side as there is room for. A child that expands takes what is left of its row.
class WrapRow : public Gtk::Widget {
public:
    explicit WrapRow(int spacing = 8, int line_spacing = 8);
    ~WrapRow() override;
    void append(Gtk::Widget& child);
    void remove(Gtk::Widget& child) { child.unparent(); }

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
/// The builds of a model (docs/design/model-pages.md §1), the same list on its page, beside the search and on the Models
/// card. Each line is a button, `height` pixels high; the low ones are beside the search, where two columns have room for
/// "256K" only. `only_now`: the card is about loading now, so what fits with nothing else open has no column there.
/// Where a list of builds stands. Page: with a second column for nothing else open where it says something different. Narrow,
/// beside the search or on a narrow page: there is no room for two, so one, for what Discover shows. Card: that is about right now.
enum class BuildsIn { Page, Narrow, Card };
Gtk::Box* build_list(DiscoverState& state, const discover::Model& model, const std::string& chosen, bool all, int height, const std::function<void(const HubBuild&)>& pick, BuildsIn place);
/// Quiet lines in the place of the builds while they are read, and what is said when they couldn't be.
Gtk::Box* builds_reading(DiscoverState& state, const std::string& id, int height);
Gtk::Box* builds_unread(DiscoverState& state, const std::string& id, bool page = true);
/// "Other apps are using 8.2 GB of graphics memory." and "With nothing else open: 256K context".
Gtk::Box* open_lines(const std::string& apps, const std::string& answer);

/// Puts the lines of `next` in the place of those of `now`. What stands for the same thing stays, so nothing blinks and the
/// keyboard keeps its place.
void settle_lines(Gtk::Box& now, Gtk::Box& next);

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
    /// The card's answer would be another one with nothing else open: how much is free now stands in place of the size.
    void set_free(const std::string& line);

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
    /// On Discover: what fits, right now and with nothing else open.
    Gtk::MenuButton what_fits_;
    Gtk::Label what_line_;
    Gtk::Box what_mark_{Gtk::Orientation::HORIZONTAL, 0};
    std::string free_, what_shown_;
    bool built_ = false, what_open_ = false;
    int room_ = 1116;
    void lay_out();
    /// "RTX 4090, 24 GB graphics memory".
    std::string whole_line() const;
    void fill_what_fits();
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
    /// At the end of the search box: that Hugging Face is being asked, and a way to clear it.
    Gtk::Spinner asking_;
    Gtk::Button clear_;
    std::unique_ptr<Gtk::Box> body_;
    std::string shown_, before_;
    int turn_ = 0, open_menus_ = 0, room_ = 2, width_ = 1116;
    /// The list of builds on a model's page has no room for two columns.
    bool narrow_ = false;
    bool typing_ = true, queued_ = false, following_ = false, in_box_ = false;
    /// The typing has stopped for a moment: Hugging Face is asked when it stays so.
    bool waiting_ = false;
    /// The model in the spotlight, which stays there while others arrive around it.
    std::string spotlight_, previewed_;
    sigc::connection wait_;

    /// Draws soon, once for several changes in a row.
    void soon_refresh();
    void measure_room();
    void set_text(const std::string& text);
    void typed();
    void show_ends();
    void stop_waiting();
    /// Hugging Face is being asked, or will be as soon as the typing stops.
    bool searching() const { return state_.searching() || waiting_; }

    // ---- pieces ----
    Gtk::Label* text(const std::string& words, std::initializer_list<const char*> classes = {}) const;
    Gtk::Label* prose(const std::string& words, int lines, std::initializer_list<const char*> classes = {}) const;
    Gtk::Label* heading(const std::string& words, const char* size) const;
    /// How a model fits, in a card or a row. While Discover shows nothing else open, one that only fits then has the ring
    /// and what it is right now. `build` names the build.
    Gtk::Widget* fit_line(const Hit& hit, const char* size = "mp-small-text", bool build = false);
    Gtk::Box* panel(int spacing) const;
    // A widget that stays through a redraw keeps its handler too, so everything a click needs is in the widget's name:
    // `about` is what the words don't say.
    /// A surface that is a button.
    Gtk::Button* tile(Gtk::Widget& content, const std::string& name, std::function<void()> click, const char* css, bool chosen = false, const std::string& about = "") const;
    Gtk::Button* act(const std::string& words, std::function<void()> click, bool main = false, const char* icon = "", const std::string& about = "") const;
    Gtk::Button* chip(const std::string& words, const std::string& name, std::function<void()> click, bool on = false, const char* icon = "") const;
    Gtk::Button* strong_link(const std::string& words, std::function<void()> click, const std::string& about = "") const;
    /// A button with a menu of its own; the page holds still while it is open.
    Gtk::MenuButton* menu(Gtk::Widget& face, const std::string& name, Gtk::Widget& content, const char* css);
    /// The one button that gets a model, or opens it when it is here. Null when there is nothing to get. `named`: beside
    /// the builds it says which one it gets.
    Gtk::Button* get_or_use(const discover::Model& model, const discover::Fit& fit, bool main, bool named = false);
    /// The same for the build in view; while it downloads, how far it is and what can be done about it.
    Gtk::Widget* get_part(const discover::Model& model, const discover::Fit& fit, bool wide);
    std::string about(const discover::Model& model, bool licence = false, bool released = false) const;
    void open(const std::string& id) { state_.go({DiscoverState::Step::Model, id}); }

    // ---- the page of the day and the search ----
    void fill_day(Gtk::Box& page);
    /// The first list of the day while it is read: the models that are there, and quiet cards for those that aren't yet.
    void fill_arriving(Gtk::Box& page, const std::vector<discover::Model>& models, size_t total);
    /// "Showing what fits with nothing else open", and the way back. Null while it is about right now.
    Gtk::Widget* alone_line();
    Gtk::Widget* trend_row(const std::string& says, Gtk::Widget* end, const std::vector<Gtk::Widget*>& cards) const;
    Gtk::Widget* quiet_card() const;
    Gtk::Widget* quiet_spotlight() const;
    Gtk::Widget* spotlight(const std::vector<Hit>& shown, const std::vector<Hit>& all, const discover::Day& day, const Name& name);
    Gtk::Widget* trend_card(const Hit& hit, const std::string& name);
    Gtk::Widget* coding_card(const std::vector<Hit>& hits, const discover::Day& day, const Name& name);
    Gtk::Widget* small_card(const std::vector<Hit>& hits, const Name& name);
    void fill_search(Gtk::Box& page);
    /// Searches with what is left when one of the filters is taken away.
    void search_without(const std::string& chip);
    void fill_nothing(Gtk::Box& page);
    Gtk::Widget* result_row(const Hit& hit, const std::string& name, bool chosen, bool preview);
    Gtk::Widget* preview(const Hit& hit, const std::string& name);
    /// The builds of the model beside the list, once it has stood there for a moment: typing goes past many.
    void learn_preview(const std::string& id);

    // ---- one model and what was made from it ----
    void fill_model(Gtk::Box& page, const std::string& id);
    Gtk::Widget* abilities(const discover::Model& model) const;
    Gtk::Widget* no_build() const;
    /// `asked` is what the page was opened by, and what is read again: it may be one repository of the model's builds.
    Gtk::Widget* builds_card(const discover::Model& model, const discover::Fit& fit, const std::string& asked);
    /// How the chosen build does here, and its one wide button.
    Gtk::Widget* fit_card(const discover::Model& model, const discover::Fit& fit, const std::string& asked);
    /// What fits: the card's own words, bar and rules, then what it would be in the other of the two rooms.
    Gtk::Widget* fit_words(const discover::Model& model, const discover::Fit& fit, bool whole);
    Gtk::Widget* fit_reading(bool whole) const;
    std::optional<model_card::Card> card_of(const discover::Model& model, const discover::Fit& fit);
    Gtk::Widget* score_card(const discover::Model& model, const discover::Fit& fit);
    Gtk::Widget* made_card(const discover::Model& model);
    Gtk::Widget* alike_card(const std::vector<std::pair<Hit, std::string>>& alike);
    Gtk::Widget* quiet_alike() const;
    void fill_made(Gtk::Box& page, const DiscoverState::Spot& spot);
    void open_on_hub(const std::string& id);
};

}  // namespace mason::app
