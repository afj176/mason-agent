// What Files and Engine say on the tabs, in the two panels under the card and at the end of `/models`
// (docs/design/models-page.md, Files and Engine up front). The rules only: the app and the command line draw them, and
// shared/models/panels.json holds the examples every platform's tests run.
#pragma once
#include "downloads.hpp"
#include "model_card.hpp"

namespace mason::model_panels {

/// One short word beside a tab's name, or nothing.
struct News {
    std::string text;
    bool warn = false;  ///< amber, else the accent colour
    bool dot = false;   ///< a dot before the word
};

// ---- files ---------------------------------------------------------------------------------------------------------

/// A download that has not finished.
struct Job {
    enum class State { Downloading, Waiting, Paused, Stopped };
    State state = State::Downloading;
    double received = 0, total = 0;
    /// Its bytes are on their way, or will be without anyone asking.
    bool coming() const { return state == State::Downloading || state == State::Waiting; }
};
Job job_of(const UnfinishedDownload& download);
/// "Stopped", "52%", "Paused" or nothing.
News files_news(const std::vector<Job>& jobs);

/// The models in a folder, or all of them when it is empty. A vision file that loads with a model isn't counted.
struct Held {
    size_t models = 0;
    double bytes = 0;
    /// "3 models · 53.8 GB", "1 model · 16.4 GB", or "0 models".
    std::string text() const;
};
Held held(const std::vector<LocalModel>& models, const std::set<std::string>& companions, const fs::path& folder = {});
/// The panel's line: the count, "Looking for models…" during the first look, or "No models yet".
std::string files_line(const Held& all, bool looking);

/// Free bytes where new downloads go, or -1 when that can't be read.
double free_bytes(const fs::path& folder = download_folder());
/// The disk new downloads go to: the panel's last line, and a notice when there is something to say.
struct Disk {
    std::string foot;         ///< "18.7 GB free on this disk", "… when this is done"
    std::string title, text;  ///< "3.1 GB left on this disk", "Most of your models are bigger than that."
};
/// `sizes`: the models here that Mason can run.
Disk disk(double free, const std::vector<Job>& jobs, std::vector<double> sizes);
/// The sizes `disk` compares with.
std::vector<double> runnable_sizes(const std::vector<LocalModel>& models, const std::set<std::string>& companions);

/// A model that runs here, for the panel's rows.
struct Choice {
    std::string path;
    int context = 0;  ///< the most that fits
    double bytes = 0;
};
/// The two to offer beside the one on the card: the most context that fits first, then the larger file.
std::vector<Choice> to_choose(std::vector<Choice> models, const std::string& on_card);

// ---- engine --------------------------------------------------------------------------------------------------------

struct Engine {
    bool installed = false;
    bool problem = false;  ///< it can't use the graphics chip that is there
    bool working = false;  ///< an engine is being installed or set up
    bool update = false;   ///< a newer llama.cpp is out
};
/// "Fix", "Working…", "Set up", "Update" or nothing.
News engine_news(const Engine& engine);
/// The one notice in the panel: the first that is true.
enum class Notice { None, Graphics, Working, SetUp, Update };
Notice engine_notice(const Engine& engine);
/// The graphics problem in the panel's few words: "Not using your RTX 5090 Laptop", "Models run on the processor.",
/// "Fix it". What the button does is the card's (model_card::engine_notice), which says it in full.
std::optional<model_card::Notice> graphics_notice(const MemoryReading& memory);
/// What stands at the right of the panel's name: Working (green), Slow (amber), Cancel, or nothing.
enum class Beside { None, Working, Slow, Cancel };
Beside engine_beside(const Engine& engine);

/// The llama.cpp in use: "b13034 · CUDA", or "CUDA" for one whose build isn't known.
std::string engine_build(const std::string& runtime);
/// The same with how it stands: "b13368 · CUDA · up to date", "b13034 · CUDA · b13368 is out", "CUDA · your own".
std::string engine_facts(const std::string& runtime, const std::optional<llama::Release>& update, std::time_t checked);
/// "Checked today", "Checked yesterday", "Checked 3 days ago"; nothing for an engine the person chose, or before a check.
std::string checked_text(const std::string& runtime, std::time_t checked, std::time_t now = std::time(nullptr));

// ---- the terminal --------------------------------------------------------------------------------------------------

/// One line at the end of `/models`; `end` is its last part, in amber when `warn`.
struct Line {
    std::string start, end;
    bool warn = false;
};
Line files_summary(const Held& all, const Disk& disk);
Line engine_summary(const std::string& runtime, const std::optional<llama::Release>& update, std::time_t checked, const std::optional<model_card::Notice>& problem);

}  // namespace mason::model_panels
