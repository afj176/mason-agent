// Models (docs/design/models-page.md): one card for one model with the Files and Engine panels under it
// (models_panels.cpp), and the tabs beside it: Discover, Files (models_files.cpp) and Engine (models_engine.cpp). The
// rules are in core/model_card and core/model_panels; this draws them.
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
    const std::vector<Part>& parts() const { return parts_; }
    /// What it shows, in words, to tell whether it changed.
    std::string print() const;

private:
    std::vector<Part> parts_;
    int height_, gap_;
    double radius_;
};

/// "3.2 of 16.4 GB · 38 MB/s · 6 min left"; the panel leaves the speed out.
std::string progress_text(const DownloadState& state, bool speed = true);
/// The file a download brings, by its key: its name and quantisation are read as those of a model here.
inline LocalModel coming_model(const std::string& key) { return {fs::path(key).stem().string(), key, 0, ""}; }
/// "3.2 of 16.4 GB".
std::string bytes_of(int64_t done, int64_t total);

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
    /// The tabs of the card, Files and Engine; Discover has its own.
    std::map<std::string, ModelsTabs*> tabs_;
    DiscoverPage* discover_ = nullptr;
    /// The page is this wide now: the tabs' tools and the two panels find their place.
    int width_ = 1116;
    void measured(int width);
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

    // ---- the builds of the model on the card (docs/design/model-pages.md §1) ----
    /// "Build  Q4_K_M  17.2 GB" and how many of its builds are here; what a Transformers model is has `kind_`.
    Gtk::Box build_row_{Gtk::Orientation::HORIZONTAL, 14};
    /// A newer version of the model on the card (newer_version.hpp).
    Gtk::Box newer_{Gtk::Orientation::HORIZONTAL, 0};
    std::string newer_shown_;
    void refresh_newer(const LocalModel* model);
    Gtk::MenuButton build_button_;
    Gtk::Label build_name_, build_size_, builds_here_;
    Gtk::Popover builds_;
    Gtk::Box builds_body_{Gtk::Orientation::VERTICAL, 10}, builds_list_{Gtk::Orientation::VERTICAL, 8};
    Gtk::ScrolledWindow builds_scroll_;
    Gtk::Label builds_note_;
    Gtk::Button builds_see_;
    /// The model a file belongs to with its repository's builds, once they were read. Every page has the same one.
    const discover::Model* family_of(const LocalModel& model) const;
    bool same_model(const LocalModel& one, const LocalModel& other, const discover::Model* family) const;
    /// The builds to choose from: its repository's and what is here, or (`whole` is false then) only what is here.
    discover::Model builds_of(const LocalModel& model, bool& whole) const;
    std::string build_of(const LocalModel& model) const;
    /// The build in use when it is another one of the model on the card, else empty.
    std::string sibling_in_use(const LocalModel& model) const;
    void build_builds(Gtk::Box& about);
    void refresh_builds(const LocalModel& model);
    void fill_builds();
    /// Puts a build on the card: its file, or what Hugging Face has of it. Nothing that runs is stopped.
    void pick_build(const std::string& file);
    void see_in_discover();
    Gtk::Box can_{Gtk::Orientation::HORIZONTAL, 16};
    PoseView bear_;
    /// "Your engine can't use your Radeon 8065S", with the button that puts it right.
    Gtk::Box notice_{Gtk::Orientation::HORIZONTAL, 12};
    std::string notice_shown_;
    /// The notice on the card now: the Engine page says the same.
    std::optional<model_card::Notice> notice_now_;
    std::optional<model_card::Notice> graphics_notice() const;
    /// Fills a box with the notice. What the engine is doing about it takes the place of its line.
    void fill_notice(Gtk::Box& box, const model_card::Notice& notice);
    void update_notice(Gtk::Box& box, const model_card::Notice& notice);
    std::string can_shown_, buttons_shown_, lines_shown_, chips_shown_, sizes_shown_, question_shown_, bear_shown_;
    /// The size in view (label, headline and three lines) with the buttons beside it.
    Gtk::Box size_block_{Gtk::Orientation::VERTICAL, 12}, lines_{Gtk::Orientation::VERTICAL, 6};
    Gtk::Label size_label_, headline_;
    Gtk::Box buttons_{Gtk::Orientation::VERTICAL, 8};
    /// One slim bar, and a sentence under it only when there is something to say.
    SegmentBar memory_bar_{10};
    /// What would fit with nothing else open, when that is another answer (§5).
    Gtk::Box open_part_{Gtk::Orientation::VERTICAL, 0};
    std::string open_shown_;
    Gtk::Label sentence_, problem_, remembers_;
    /// The context sizes: the chips, then "All N context sizes" and "Custom size".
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
    /// Another size, placed by Mason; `answer` when "How should it fit?" was answered.
    /// A size placed by Mason in this room, with the answer given to "How should it fit?".
    model_card::Settings place(const LocalModel& model, const model_card::Room& room, int tokens);
    sizes::Answer draft_answer_ = sizes::Answer::SystemMemory;
    void choose_size(int tokens, std::optional<sizes::Answer> answer = std::nullopt);
    void use_custom_size();
    void build_card(Gtk::Box& body);
    void refresh_card();
    void act(model_card::Action action);

    // ---- the panels under the card (models_panels.cpp) ----
    Gtk::Box panels_{Gtk::Orientation::HORIZONTAL, 14}, files_part_{Gtk::Orientation::VERTICAL, 14}, engine_part_{Gtk::Orientation::VERTICAL, 14}, engine_beside_;
    Gtk::Label files_line_, disk_line_, checked_line_;
    std::string files_part_shown_, engine_part_shown_, engine_beside_shown_;
    /// What a moving download changes: these words and bars, and nothing else.
    SegmentBar *panel_bar_ = nullptr, *engine_bar_ = nullptr;
    Gtk::Label *panel_line_ = nullptr, *panel_note_ = nullptr, *disk_title_ = nullptr, *disk_text_ = nullptr, *engine_work_ = nullptr;
    Gtk::Box* engine_notice_ = nullptr;
    void build_panels(Gtk::Box& body);
    void refresh_panels();
    void refresh_files_panel();
    void refresh_engine_panel();
    /// The engine being downloaded: what it is doing and its bar.
    Gtk::Box* engine_progress(Gtk::Label*& words, SegmentBar*& bar);
    void update_engine_progress(Gtk::Label* words, SegmentBar* bar);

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

    // ---- Files ----
    Gtk::SearchEntry filter_;
    Gtk::Box files_tools_{Gtk::Orientation::HORIZONTAL, 10};
    Gtk::Box folders_{Gtk::Orientation::VERTICAL, 4}, files_{Gtk::Orientation::VERTICAL, 0}, downloads_{Gtk::Orientation::VERTICAL, 0};
    /// The folder on show, or empty for All models.
    std::string folder_;
    std::string folders_shown_, files_shown_, downloads_shown_;
    /// Under the folders: where downloads go, the usual places and Check again. Built once; only their words change.
    Gtk::Box folder_list_{Gtk::Orientation::VERTICAL, 4};
    Gtk::Label destination_, places_, places_note_, looked_;
    Gtk::Switch usual_;
    Gtk::Button* again_ = nullptr;
    SegmentBar* download_bar_ = nullptr;
    Gtk::Label *download_line_ = nullptr, *download_note_ = nullptr;
    void build_files(Gtk::Box& body);
    void refresh_files();
    void build_folders();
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
    SegmentBar* engine_page_bar_ = nullptr;
    Gtk::Label* engine_page_work_ = nullptr;
    Gtk::Box* engine_page_notice_ = nullptr;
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
