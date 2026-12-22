// Models (docs/design/models-page.md): one card for one model, and two pages beside it, Files and folders
// (models_files.cpp) and Engine (models_engine.cpp). The rules are in core/model_card; this draws them.
#pragma once
#include <adwaita.h>
#include <gtkmm.h>

#include "controller.hpp"
#include "discover_page.hpp"
#include "model_menu.hpp"
#include "style.hpp"

namespace mason::app {

/// A rounded bar filled in parts from the left.
class SegmentBar : public Gtk::DrawingArea {
public:
    struct Part {
        double fraction = 0;
        std::string color;  ///< a named colour (mason_fit_good, accent_bg_color …), or empty for the text colour
        double alpha = 1;
        std::string text = "";  ///< written inside when there is room
        bool on_accent = false; ///< the text is on the full accent colour
    };
    /// `gap` pixels are left between the parts.
    explicit SegmentBar(int height, int gap = 0, double radius = -1);
    void set_parts(std::vector<Part> parts);
    /// What it shows, in words, to tell whether it changed.
    std::string print() const;

private:
    std::vector<Part> parts_;
    int height_, gap_;
    double radius_;
};

class ModelsPage : public Gtk::Box {
public:
    explicit ModelsPage(Controller& controller);
    ~ModelsPage() override;
    void refresh();
    /// Shows "card", "discover", "files" or "engine".
    void show_page(const std::string& name);
    /// Ctrl F: Discover's search box.
    void find_model();

private:
    Controller& controller_;
    std::shared_ptr<bool> alive_ = std::make_shared<bool>(true);
    Gtk::Stack stack_;
    std::string page_ = "card";
    sigc::connection timer_;
    ModelsTabs* tabs_ = nullptr;
    DiscoverPage* discover_ = nullptr;
    /// "‹ Models / NAME", with room for controls at the right.
    Gtk::Box* breadcrumb(const std::string& name);
    void confirm(const std::string& heading, const std::string& body, const std::string& action, bool destructive, std::function<void()> accepted);
    /// Text to read, with Close.
    void tell(const std::string& heading, const std::string& body);

    // ---- the card ----
    /// The model on the card, the settings on show, and whether the user changed them.
    std::string selected_, in_use_before_;
    model_card::Settings draft_;
    bool draft_set_ = false, draft_changed_ = false;
    const LocalModel* selected() const;
    void select(const std::string& path);
    void change(const model_card::Settings& settings);
    /// The Hugging Face model on the card, or null when a model on this computer is.
    const Controller::HubModelOpen* hub_model() const;
    void open_found(const models_view::Found& found);
    Gtk::Box card_{Gtk::Orientation::VERTICAL, 20}, details_{Gtk::Orientation::VERTICAL, 20};
    Gtk::Label state_, name_label_, kind_;
    Gtk::MenuButton name_button_;
    Gtk::Box can_{Gtk::Orientation::HORIZONTAL, 16};
    PoseView bear_;
    /// "Your engine can't use your Radeon 8065S", with the button that puts it right.
    Gtk::Box notice_{Gtk::Orientation::HORIZONTAL, 12};
    std::string notice_shown_;
    std::string can_shown_, buttons_shown_, lines_shown_, chips_shown_, sizes_shown_, question_shown_, bear_shown_;
    /// The size in view (label, headline and three lines) with the buttons beside it.
    Gtk::Box size_block_{Gtk::Orientation::VERTICAL, 12}, lines_{Gtk::Orientation::VERTICAL, 6};
    Gtk::Label size_label_, headline_;
    Gtk::Box buttons_{Gtk::Orientation::VERTICAL, 8};
    /// One slim bar, and a sentence under it only when there is something to say.
    SegmentBar memory_bar_{10};
    Gtk::Label sentence_, problem_, remembers_;
    /// Other sizes: the chips, then "All N sizes" and "Custom size".
    struct ChipView {
        Gtk::ToggleButton* button;
        Gtk::Label* line;
    };
    std::vector<ChipView> chips_;
    Gtk::Box chip_row_{Gtk::Orientation::HORIZONTAL, 10}, size_links_{Gtk::Orientation::HORIZONTAL, 20}, all_list_{Gtk::Orientation::VERTICAL, 2};
    bool filling_ = false;
    Gtk::Label floor_note_, custom_problem_, all_label_;
    Gtk::MenuButton all_sizes_, custom_size_;
    Gtk::Popover all_popover_, custom_popover_;
    Gtk::Entry custom_entry_;
    /// "How should it fit?", only for a size that is too big for graphics memory.
    Gtk::Box question_{Gtk::Orientation::VERTICAL, 8}, options_{Gtk::Orientation::VERTICAL, 8};
    Gtk::Label question_title_;
    Gtk::Label files_line_, engine_line_;
    /// Another size, placed by Mason; `answer` when "How should it fit?" was answered.
    /// A size placed by Mason in this room, with the answer given to "How should it fit?".
    model_card::Settings place(const LocalModel& model, const model_card::Room& room, int tokens);
    sizes::Answer draft_answer_ = sizes::Answer::SystemMemory;
    void choose_size(int tokens, std::optional<sizes::Answer> answer = std::nullopt);
    void use_custom_size();
    void build_card(Gtk::Box& body);
    void refresh_card();
    void act(model_card::Action action);

    // ---- the list under the model's name ----
    Gtk::Popover picker_;
    Gtk::SearchEntry find_;
    Gtk::Box images_row_{Gtk::Orientation::HORIZONTAL, 10}, found_{Gtk::Orientation::VERTICAL, 2};
    Gtk::ScrolledWindow found_scroll_;
    Gtk::Label picker_note_;
    bool images_only_ = false;
    std::string found_shown_;
    /// The Get buttons in the list: how a download stands changes in them while the list stays as it is.
    std::vector<std::pair<models_view::Found, Gtk::Button*>> hub_buttons_;
    sigc::connection search_wait_;
    void build_picker();
    void refresh_picker();
    void open_picker(bool images_only);

    // ---- Files and folders ----
    Gtk::SearchEntry filter_;
    Gtk::Box folders_{Gtk::Orientation::VERTICAL, 4}, files_{Gtk::Orientation::VERTICAL, 0}, downloads_{Gtk::Orientation::VERTICAL, 0};
    /// The folder on show, or empty for All models.
    std::string folder_;
    std::string files_shown_, downloads_shown_;
    SegmentBar* download_bar_ = nullptr;
    Gtk::Label* download_line_ = nullptr;
    void build_files(Gtk::Box& body);
    void refresh_files();
    void fill_folders(const std::vector<ModelFolder>& folders);
    void fill_files(const std::vector<ModelFolder>& folders);
    void fill_downloads();
    Gtk::Widget* file_row(const LocalModel& model, const model_card::Room& room, const std::map<std::string, ModelRecord>& records);
    void change_folders(const std::string& action, const std::string& value);
    void choose_folder(bool destination);
    void show_in_folder(const std::string& path);
    void show_details(const LocalModel& model);
    void confirm_trash(const LocalModel& model);

    // ---- Engine ----
    Gtk::Box* engine_body_ = nullptr;
    std::string engine_shown_, python_state_;
    bool python_checking_ = false, probing_ = false;
    std::map<std::string, double> answered_;  ///< server address → seconds to answer /v1/models
    void refresh_engine();
    void build_engine(Gtk::Box& body);
    void check_python();
    void probe_servers();
    void fill_add_server(Gtk::MenuButton& menu);
    void open_log();
    void choose_own_runtime();
};

}  // namespace mason::app
