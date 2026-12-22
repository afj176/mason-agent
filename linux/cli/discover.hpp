// Discover in the terminal (docs/design/discover.md, section 11): /discover prints the day's lists, a search, one model
// or a comparison, and `mason discover` opens them full screen (browse). Both read the same list, search and rules as the
// app. Downloads go through the same list of unfinished ones, so /models pause and the app see them.
#pragma once
#include <condition_variable>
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
        std::function<mason::model_card::Room()> room;
        /// The context a loaded model runs at (nothing when it isn't loaded), and the file in use.
        std::function<std::optional<int>(const std::string& path)> loaded;
        std::function<std::string()> in_use;
        /// Runs work behind a status line; Esc cancels it.
        std::function<void(const std::string& label, const std::function<void(const mason::CancelToken&)>&)> busy;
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

    /// /discover, /discover TEXT, /discover N, get N [BUILD] and compare N N [N]. `prints` is `mason discover` for a pipe
    /// or a small window: its hints name shell commands, and a download is waited for. False when it came to nothing.
    bool command(const std::string& text, bool prints = false);
    /// The full-screen browser.
    void browse();
    /// Says once, at the prompt, that a download is ready or needs attention.
    void announce();

private:
    using Model = mason::discover::Model;
    using Hit = mason::discover::Hit;
    using Fit = mason::discover::Fit;
    using Tone = mason::Tone;
    enum class Sight { Home, Search, Model, Compare };
    struct Job {
        mason::UnfinishedDownload what;
        std::string name, state = "waiting", problem = "";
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
    static const char* ink(Tone tone) { return tone == Tone::Good ? term::green : tone == Tone::Tight ? term::yellow : tone == Tone::Over ? term::red : term::dim; }
    static std::string lower_first(std::string text) {
        if (!text.empty() && static_cast<unsigned char>(text[0]) < 128) text[0] = static_cast<char>(std::tolower(static_cast<unsigned char>(text[0])));
        return text;
    }
    static bool number(const std::string& word) { return !word.empty() && word.size() < 6 && word.find_first_not_of("0123456789") == std::string::npos; }
    static std::string trouble(const std::exception& error) { return dynamic_cast<const mason::HubBusy*>(&error) ? error.what() : "Hugging Face didn’t answer."; }
    static std::string title(const std::string& id) { return term::plain(mason::discover::title(id)); }

    // ---- what is known ----
    void read_pc();
    bool day_is_old() const { return !day_ || std::time(nullptr) - day_->at > mason::discover::kFresh; }
    void read_day();
    std::vector<Model> by_trend() const;
    const mason::LocalModel* file_of(const Model& model, const mason::HubBuild& build) const;
    std::vector<const mason::LocalModel*> files_here(const Model& model) const;
    const mason::LocalModel* file_here(const Model& model, const Fit& fit) const;
    Fit fit_here(const Model& model, const mason::HubBuild* build = nullptr, const mason::discover::Ask* ask = nullptr, bool best = false);
    bool is_best(const Model& model, const Fit& fit);
    std::vector<Hit> day_hits();
    std::string maker_name(const std::string& maker);
    mason::discover::Results hits(const mason::discover::Ask& ask, mason::discover::Order order, const std::vector<Model>* found);
    std::optional<Model> listed(const std::string& word);
    void learn(const std::vector<Model>& models, size_t most);

    // ---- words and lines ----
    static std::string fit_word(const Fit& fit);
    static std::string size_word(const Fit& fit) { return fit.build ? mason::models_view::gb_text(fit.bytes) : ""; }
    std::string about_line(const Model& model, bool licence = false);
    std::string result_line(const Model& model);
    std::string ask_line(const mason::discover::Ask& ask);
    static std::string bar(int width, const std::vector<std::pair<double, const char*>>& parts);
    std::vector<std::string> fit_lines(const Model& model, const Fit& fit, bool own, int width);
    static std::vector<std::string> abilities(const Model& model);
    std::vector<std::pair<std::string, mason::HubBuild>> ladder(const Model& model, const mason::discover::Ask* ask = nullptr);
    std::string build_line(const Model& model, const mason::HubBuild& build, const std::string& label, bool chosen, bool names);
    std::vector<std::string> score_lines(const Model& model);
    static std::string made_line(const Model& model);
    std::string pc_line() const;
    struct Row {
        Hit hit;
        std::string size, word;
    };
    std::vector<std::pair<std::string, std::vector<Row>>> sections(const std::vector<Hit>& all);
    std::vector<std::string> compare_lines(const std::vector<Model>& models, int width);

    // ---- printed ----
    bool print_day();
    bool print_search(const mason::discover::Ask& ask);
    void print_details(const Model& model);
    void print_compare(const std::vector<Model>& models);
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
    mason::discover::Pc pc_;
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
