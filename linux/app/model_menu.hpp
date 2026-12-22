// The model in use as every screen shows it: the title bar's list, the rows it shares with the Models page, the
// Thinking button of both message boxes, and the card for a model that can't read images.
#pragma once
#include <gtkmm.h>

#include "controller.hpp"
#include "model_card.hpp"

namespace mason::app {

/// One row of a list of models: the name and its quantisation, "In use" or "Loaded", and the context that fits.
struct ModelRow {
    std::string name, quant, status, fit;
    Tone tone = Tone::Muted;
    std::string size = "";  ///< left out in the title bar
    bool chosen = false;
    int context = 0;  ///< the most that fits, or 0
};
Gtk::Button* model_row(const ModelRow& row, int height, int fit_width, std::function<void()> picked);
/// The row for a model on this computer. A model this llama.cpp can't run says so in place of its fit.
ModelRow row_for(const Controller& controller, const LocalModel& model, const model_card::Room& room);

/// A menu button that shows one choice; each entry has its name and what it does.
class ChoiceButton : public Gtk::MenuButton {
public:
    struct Entry {
        std::string key, label, hint;
    };
    ChoiceButton();
    /// `lead` is written before the choice on the button ("Thinking: ").
    void fill(const std::vector<Entry>& entries, const std::string& chosen, const std::string& name, const std::string& lead = "");
    void set_menu_width(int width) { list_.set_size_request(width, -1); }
    sigc::signal<void(const std::string&)> picked;

private:
    Gtk::Label text_;
    Gtk::Popover menu_;
    Gtk::Box list_{Gtk::Orientation::VERTICAL, 2};
    std::string shown_;
};

/// The message box's Thinking button. It shows only while the model in use declares that it thinks.
class ThinkingButton : public ChoiceButton {
public:
    ThinkingButton(Controller& controller, bool in_chat);
    void refresh();
    /// Left out while the message box is one line.
    void set_folded(bool folded);

private:
    Controller& controller_;
    bool in_chat_, folded_ = false;
};

/// The title bar's list: the models on this computer, then the ones connected servers have.
class ModelMenu : public Gtk::Popover {
public:
    explicit ModelMenu(Controller& controller);
    void refresh();

private:
    Controller& controller_;
    Gtk::Box rows_{Gtk::Orientation::VERTICAL, 2};
    /// "New and fits", when Discover has a model that earned it.
    Gtk::Box news_{Gtk::Orientation::HORIZONTAL, 0};
    Gtk::Label note_;
    std::string shown_, news_shown_;
    void refresh_news();
};

/// "NAME can't read images", with what can be done; the same card while the other model loads.
Gtk::Widget* image_card(Controller& controller, const ApprovalRequest& request);
/// What the card shows now, so it is drawn again only when that changes.
std::string image_card_print(const Controller& controller);

}  // namespace mason::app
