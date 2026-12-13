// One workspace for the running model and library. Discovery and settings open transient surfaces.
#pragma once
#include <adwaita.h>
#include <gtkmm.h>

#include <map>

#include "controller.hpp"
#include "gpu.hpp"
#include "model_memory.hpp"
#include "models_view.hpp"
#include "style.hpp"

namespace mason::app {

/// A bar drawn in parts: consecutive segments (weights, context, other apps) or layers that each start at the left.
class SegmentBar : public Gtk::DrawingArea {
public:
    struct Part {
        double fraction = 0;
        std::string color;  ///< a named colour (mason_fit_good, accent_bg_color …) or "#rrggbb"
        double alpha = 1;
    };
    SegmentBar(int height, bool layered);
    void set_parts(std::vector<Part> parts);

private:
    std::vector<Part> parts_;
    bool layered_ = false;
    int height_ = 8;
};

class ModelsPage : public Gtk::Box {
public:
    explicit ModelsPage(Controller& controller);
    ~ModelsPage() override;
    void refresh();
    /// Shows a tab: "in-use", "picks", "library", "discover" or "engines".
    void show_tab(const std::string& name);
    /// Emitted when the user asks to talk to the running model in Chat.
    sigc::signal<void()> open_chat;

private:
    Controller& controller_;
    std::shared_ptr<bool> alive_ = std::make_shared<bool>(true);

    // ---- the frame ----
    Gtk::Box header_{Gtk::Orientation::HORIZONTAL, 4};
    Gtk::Overlay workspace_;
    Gtk::Box shade_{Gtk::Orientation::VERTICAL};
    Gtk::Box sheet_{Gtk::Orientation::VERTICAL};
    Gtk::Label sheet_title_;
    Gtk::Stack stack_;
    Gtk::Box* capabilities_ = nullptr;
    std::string tab_ = "in-use", focused_pick_;
    size_t library_page_ = 0, picks_page_ = 0, result_page_ = 0, file_page_ = 0;
    Gtk::Widget* pager(size_t& current, size_t total, size_t size);
    void dismiss();
    std::map<std::string, Gtk::Box*> bodies_;
    std::map<std::string, std::string> shown_;  ///< what each tab shows, so unchanged state doesn't rebuild it
    Gtk::Label library_count_;
    Gtk::Box engines_dot_;
    /// Downloads, at the right of the header on every tab while any download is running, paused, needs attention or
    /// finished in the last minute: the chip while one runs, else a count; it opens the Downloads popover.
    Gtk::MenuButton download_chip_;
    SegmentBar chip_bar_{4, false};
    Gtk::Label chip_label_;
    Gtk::Popover downloads_popover_;
    Gtk::Box downloads_list_{Gtk::Orientation::VERTICAL, 0};
    std::string downloads_shown_;  ///< what the popover's rows are, so progress alone doesn't rebuild them
    SegmentBar* running_bar_ = nullptr;
    Gtk::Label* running_facts_ = nullptr;
    void prepare(const LocalModel& model);
    void take_pick(const models_view::Pick& pick);
    void confirm(const std::string& heading, const char* action, std::function<void()> accepted);
    std::string setup_path_, draft_thinking_;
    bool remember_setup_ = true, advanced_open_ = false;
    CachePlan draft_cache_;
    void refresh_downloads();
    void build_header();
    std::string fingerprint(const std::string& tab) const;
    void build(const std::string& tab);

    // ---- readings of this PC, every two seconds while the page is on screen ----
    models_view::Machine machine_;
    MemoryReading memory_;
    std::string cpu_before_;
    bool reading_ = false;
    sigc::connection timer_;
    void read_machine();
    /// The live parts: brought up to date with each reading without rebuilding the tab.
    struct Live {
        SegmentBar* memory = nullptr;
        Gtk::Label *used = nullptr, *weights = nullptr, *context = nullptr, *other = nullptr, *spare = nullptr;
        SegmentBar *gpu_bar = nullptr, *ram_bar = nullptr, *cpu_bar = nullptr;
        Gtk::Label *gpu_line = nullptr, *ram_line = nullptr, *cpu_line = nullptr;
    } live_;
    void update_live();

    // ---- M1 In use ----
    int use_context_ = 0;
    bool use_cpu_ = false;
    std::string use_for_;  ///< the model the selects were set for
    void build_in_use(Gtk::Box& body);
    Gtk::Widget* loaded_card();
    Gtk::Widget* empty_card();
    Gtk::Widget* jobs_list();
    Gtk::Widget* pc_strip();
    /// A popover of the library models that can take a job: "code", "pages" or "search".
    void job_picker(Gtk::Widget& anchor, const std::string& job);

    // ---- M2 Picks ----
    bool smallest_first_ = false;
    void build_picks(Gtk::Box& body);
    std::vector<models_view::Pick> picks() const;

    // ---- M3 Library ----
    std::string library_job_ = "all";
    /// Too narrow for the whole table beside the detail panel: Job and Your runs step aside (the panel says both).
    bool library_narrow_ = false;
    std::string library_text_;
    std::string selected_path_;
    Gtk::Entry* library_entry_ = nullptr;
    void build_library(Gtk::Box& body);
    Gtk::Widget* detail_panel(const LocalModel& model);
    void choose_folder();
    void confirm_trash(const LocalModel& model);
    void show_in_folder(const std::string& path);

    // ---- M4 Discover ----
    Gtk::Entry search_;
    std::string discover_job_ = "code";
    bool picture_reader_ = true;
    void build_discover(Gtk::Box& body);
    /// The Downloads popover's rows: one per download, with its bar, its bytes or state, and what can be done.
    void fill_downloads();
    /// "Downloading · 42%", "Paused" or "Needs attention" for the file a download (by its key) is fetching.
    std::string queue_state(const std::string& key) const;

    // ---- M5 Engines ----
    std::string python_state_;
    bool python_checking_ = false;
    std::map<std::string, double> answered_;  ///< server address → seconds to answer /v1/models
    bool probing_ = false;
    void build_engines(Gtk::Box& body);
    void check_python();
    void probe_servers();
    void add_server(Gtk::Widget& anchor);
    void open_log();

    /// Picks the user's own llama-server, used instead of the build Mason manages.
    void choose_own_runtime();
    /// After a llama.cpp update: `Reload <model> on b<new>?` with Reload and Later.
    void ask_reload(const std::string& model, const std::string& build);
    /// The measured tok/s of coding tests here, by weight size, for "about <n> tok/s".
    std::vector<std::pair<double, double>> measured_speeds() const;
    const MemoryProfile* profile_of(const std::string& path) const;
    DeclaredAbilities declared_of(const LocalModel& model) const;
    mutable std::map<std::string, DeclaredAbilities> declared_cache_;
    /// When model-declared.json last changed; a newer one empties declared_cache_.
    long long declared_stamp_ = -1;
};

}  // namespace mason::app
