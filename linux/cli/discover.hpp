// Discover in the terminal (docs/design/discover.md, section 11): /discover prints the day's lists, a search or one
// model, and `mason discover` opens them full screen (browse). Both read the same list, search and rules as the
// app. Downloads go through the same list of unfinished ones, so /models pause and the app see them.
#pragma once
#include <condition_variable>
#include <chrono>
#include <ctime>
#include <deque>

#include "discover_reader.hpp"
#include "downloads.hpp"
#include "terminal.hpp"

class DiscoverTerminal {
public:
    /// What it needs of the rest of mason.
    struct Host {
        std::function<std::vector<mason::LocalModel>(bool again)> files;
        /// Where memory stands with the models that are loaded, now or at the reading that is given.
        std::function<mason::model_card::Room(const std::optional<mason::MemoryReading>& reading)> room;
        /// A file on this computer as the card judges it in a room: what it needs, the memory there is for it and what Mason
        /// has seen of it. Nothing when the file doesn't say.
        struct Judged {
            mason::MemoryProfile profile;
            mason::MemoryReading memory;
            std::optional<mason::ModelRecord> record;
        };
        std::function<std::optional<Judged>(const mason::LocalModel& file, const mason::model_card::Room& room)> judged;
        /// The context a loaded model runs at (nothing when it isn't loaded), and the file in use.
        std::function<std::optional<int>(const std::string& path)> loaded;
        std::function<std::string()> in_use;
        /// Runs work behind a status line, which `say` changes; Esc cancels it.
        using Say = std::function<void(const std::string& text)>;
        std::function<void(const std::string& label, const std::function<void(const mason::CancelToken&, const Say& say)>&)> busy;
        /// Downloads here and now, with the bar. True when it is all here.
        std::function<bool(const mason::UnfinishedDownload&)> download;
        /// The terminal closed, or mason was asked to stop.
        std::function<bool()> ending;
        std::function<void(const std::string& uri)> open;
        mason::fs::path home;
    };
    explicit DiscoverTerminal(Host host) : host_(std::move(host)), reader_(host_.home) {}
    ~DiscoverTerminal() { stop(); }
    /// Stops what runs in the background and keeps the partial files.
    void stop() {
        {
            std::lock_guard<std::mutex> guard(lock_);
            stopping_ = true;
        }
        more_.notify_all();
        work_.stop();
    }

    /// /discover, /discover TEXT, /discover N [builds] and get N [BUILD]. `prints` is `mason discover` for a pipe
    /// or a small window: its hints name shell commands, and a download is waited for. False when it came to nothing.
    bool command(const std::string& text, bool prints = false);
    /// The full-screen browser.
    void browse();
    /// Says once, at the prompt, that a download is ready or needs attention.
    void announce();
    /// /models builds [NUMBER]: the builds of the model in use, or of a file, with what fits. `connected` names the server that
    /// is used instead of a model here.
    void builds_of(const std::string& which, const std::string& connected);

private:
    using Model = mason::discover::Model;
    using Hit = mason::discover::Hit;
    using Fit = mason::discover::Fit;
    using Tone = mason::Tone;
    enum class Sight { Home, Search, Model };
    struct Job {
        mason::UnfinishedDownload what;
        std::string name, state = "waiting", problem = "";
        /// Why nothing arrives right now: "Connection lost. Trying again in 8 seconds."
        std::string note = "";
        int64_t done = 0, total = 0;
        double speed = 0;
        bool said = false;
    };
    struct Got {
        std::string text;
        bool good = false;
        std::string job = "";
        std::optional<mason::UnfinishedDownload> download = std::nullopt;
    };
    class Browser;

    static std::string dim(const std::string& text) { return term::paint(term::dim, text); }
    static std::string bold(const std::string& text) { return term::paint(term::bold, text); }
    static std::string accent(const std::string& text) { return term::paint(term::accent, text); }
    static std::string heading(const std::string& text) { return term::paint(std::string(term::accent) + term::bold, text); }
    static std::string warn(const std::string& text) { return term::paint(term::yellow, text); }
    static const std::string& ink(Tone tone) { return tone == Tone::Good ? term::green : tone == Tone::Tight ? term::yellow : tone == Tone::Over ? term::red : term::dim; }
    static std::string lower_first(std::string text) {
        if (!text.empty() && static_cast<unsigned char>(text[0]) < 128) text[0] = static_cast<char>(std::tolower(static_cast<unsigned char>(text[0])));
        return text;
    }
    static bool number(const std::string& word) { return !word.empty() && word.size() < 6 && word.find_first_not_of("0123456789") == std::string::npos; }
    static std::string trouble(const std::exception& error) { return dynamic_cast<const mason::HubBusy*>(&error) ? error.what() : "Hugging Face didn’t answer."; }
    /// "Reading today’s list, 9 of 24 models"
    static std::string arriving_line(size_t here, size_t total) { return "Reading today’s list, " + std::to_string(here) + " of " + std::to_string(total) + " models"; }
    /// Runs work for at most so long. False when it took longer and was stopped.
    static bool within(std::chrono::seconds most, const mason::CancelToken& cancel, const std::function<void(const mason::CancelToken&)>& work);
    static std::string title(const std::string& id) { return term::plain(mason::discover::title(id)); }

    // ---- what is known ----
    void read_pc();
    /// The room now, or at a reading, and the one with nothing else open.
    void set_rooms(const std::optional<mason::MemoryReading>& reading);
    bool day_is_old() const { return !day_ || day_->old(std::time(nullptr)); }
    /// Something of a model on the day's list couldn't be read.
    bool day_missed() const { return day_ && std::any_of(day_->models.begin(), day_->models.end(), [](const Model& model) { return model.missed; }); }
    void read_day();
    std::vector<Model> by_trend() const;
    const mason::LocalModel* file_of(const mason::HubBuild& build) const;
    std::vector<const mason::LocalModel*> files_here(const Model& model) const;
    /// How a model does here: the build that is named, else the one on this computer, else (or with `best`) the best fit; right
    /// now, or with `alone` with nothing else open.
    Fit fit_here(const Model& model, const mason::HubBuild* build = nullptr, const mason::discover::Ask* ask = nullptr, bool best = false, bool alone = false);
    /// A build's answer with nothing else open, when it is another one than right now.
    std::optional<Fit> open_fit(const Model& model, const mason::HubBuild* build = nullptr, bool best = false);
    std::vector<Hit> day_hits(bool alone = false);
    bool day_differs();
    std::string maker_name(const std::string& maker);
    /// What matches on the day's list; what Hugging Face found besides; and what comes close.
    struct Found {
        std::vector<Hit> today, more, close;
        std::vector<Model> all() const;
    };
    Found search_hits(const mason::discover::Ask& ask, mason::discover::Order order, const std::vector<Model>* found);
    std::optional<Model> listed(const std::string& word);
    /// What was missing of a model is read again; what is known of it stays when that fails.
    Model whole(const Model& model, const std::string& asked);
    /// The model with the files that are here among its builds, also those its repository doesn't have (any more).
    Model with_here(const Model& model) const { return model.unread ? model : mason::discover::with_files(model, files_here(model)); }
    /// The builds whose weights are read: those that would be shown first, or with `every` all of them.
    std::function<std::vector<mason::HubBuild>(const Model&)> builds_to_read(bool every);
    struct FileToMeasure {
        std::string path, server, devices;
        bool cpu = false;
        std::vector<int> sizes;
    };
    std::vector<FileToMeasure> files_to_measure(const std::vector<Model>& models) const;
    void measure(const std::vector<FileToMeasure>& files, const mason::CancelToken& cancel) const;
    /// Works out what models need, for at most a minute: what is known by then is shown, the rest next time.
    void learn(const std::vector<Model>& models, size_t most, bool every = false);

    // ---- words and lines ----
    static std::string fit_word(const Fit& fit);
    static std::string short_word(const Fit& fit);
    static std::string size_word(const Fit& fit) { return fit.build ? mason::models_view::gb_text(fit.bytes) : ""; }
    std::string about_line(const Model& model, bool licence = false);
    std::string result_line(const Model& model);
    std::string ask_line(const mason::discover::Ask& ask);
    static std::string bar(int width, const std::vector<std::pair<double, std::string>>& parts);
    /// "best fit", or "best fit now" when it is another one with nothing else open; empty for a build that isn't.
    std::string best_word(const Model& model, const Fit& fit);
    /// "9 of today’s 24 models fit right now, 17 with nothing else open."
    std::string count_line();
    /// What other apps hold, and how many of the day's models fit without them.
    std::vector<std::string> alone_lines();
    /// The same for one build: what would fit, where that is another answer.
    std::vector<std::string> alone_lines(const Model& model, const Fit& fit);
    /// `alone` says what would fit with nothing else open too; not where a column does. `again` is the line that says how to
    /// read again what couldn't be.
    std::vector<std::string> fit_lines(const Model& model, const Fit& fit, int width, bool alone, const std::string& again);
    /// A file of the model is here, but what else there is couldn't be read.
    static std::vector<std::string> others_unread(const Model& model, const Fit& fit, int width, const std::string& again);
    /// The command that tries again, as it is typed here or in a shell.
    std::string again_line(const std::string& what) const { return accent((prints_ ? "mason discover " : "/discover ") + term::plain(what)) + dim(" tries again"); }
    static std::vector<std::string> abilities(const Model& model);
    /// The builds to choose from, smallest first: name, size, what fits and a tag. With `two` there is a column for right now
    /// and one for nothing else open, where some row differs and there is room for both.
    struct Table {
        bool two = false;
        std::string heads;
        std::vector<mason::discover::BuildRow> rows;
        std::vector<std::string> lines;
        std::vector<std::string> print() const;
    };
    /// `marked`: the file of the build that is shown.
    Table build_table(const Model& model, const std::string& marked, bool all, int width, const mason::discover::Ask* ask = nullptr);
    std::vector<std::string> score_lines(const Model& model);
    static std::string made_line(const Model& model);
    std::string pc_line() const;
    struct Row {
        Hit hit;
        std::string size, word;
    };
    std::vector<std::pair<std::string, std::vector<Row>>> sections(const std::vector<Hit>& all);

    // ---- printed ----
    bool print_day();
    bool print_search(const mason::discover::Ask& ask, const std::string& typed);
    void print_details(const Model& model, bool every);
    void hints(const std::string& what, const std::string& example);

    // ---- getting one ----
    Got get_build(const Model& model, const mason::HubBuild* chosen);
    bool get(const std::string& which, const std::string& build);
    /// Puts a download in the queue of this window: one at a time, each keeps its partial file when mason ends.
    void queue(const mason::UnfinishedDownload& download, const std::string& name);
    void run_queue(const mason::CancelToken& stop);
    std::optional<Job> job(const std::string& key);
    static std::string job_bar(const Job& job, int width);

    const Host host_;
    mason::discover::Reader reader_;
    std::optional<mason::discover::Day> day_;
    std::string problem_;
    /// The models of the day's list that are here while it is read for the first time, and how many there will be.
    std::optional<std::pair<std::vector<Model>, size_t>> arriving_;
    /// This computer right now, and with nothing else open when that would give back enough to speak of.
    mason::discover::Pc pc_;
    std::optional<mason::discover::Pc> pc_open_;
    std::vector<mason::LocalModel> files_;
    std::optional<mason::llama::Library> library_;
    std::string runtime_;
    std::map<std::string, Fit> fits_;
    std::map<std::string, Model> opened_;
    /// The models of the last list, for /discover NUMBER.
    std::vector<Model> list_;
    bool prints_ = false;

    std::mutex lock_;
    std::condition_variable more_;
    std::deque<Job> jobs_;
    bool stopping_ = false, working_ = false;
    mason::StoppableThreads work_;
};
