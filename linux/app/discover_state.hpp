// What Discover knows (docs/design/discover.md): the day's list, the search, the models that were opened and where the
// person is. The page, the title bar's list and the card's dropdown all read this one state. The rules are in
// core/discover and the reading in core/discover_reader. For the main loop only.
#pragma once
#include <sigc++/sigc++.h>

#include <list>

#include "discover_reader.hpp"

namespace mason::app {

class Controller;

class DiscoverState {
public:
    enum class Step { Home, Search, Model, Compare, Made };
    struct Spot {
        Step step = Step::Home;
        std::string id = "", kind = "";
        std::vector<std::string> ids = {};
        bool operator==(const Spot&) const = default;
    };
    using Post = std::function<void(std::function<void()>)>;
    /// `post` runs work on the main loop soon, from any thread.
    DiscoverState(Controller& controller, Post post);
    ~DiscoverState();
    DiscoverState(const DiscoverState&) = delete;
    DiscoverState& operator=(const DiscoverState&) = delete;
    /// Asks everything under way to end. The destructor waits for it.
    void stop();
    /// What the screens show has changed.
    sigc::signal<void()> changed;

    // ---- the day's list ----
    /// The list read before, from this computer only.
    const discover::Day* known_day();
    /// Reads the day's list when it is a day old, then the headers it doesn't know yet.
    void read_day(bool again = false);
    bool reading() const { return reading_; }
    const std::string& problem() const { return problem_; }

    // ---- how models sit here ----
    /// This computer as a newcomer would find it: the model in use has made room, others that are loaded stay.
    const discover::Pc& pc();
    std::vector<const LocalModel*> files_here(const discover::Model& model) const;
    const LocalModel* file_here(const discover::Model& model, const discover::Fit& fit) const;
    discover::Fit fit(const discover::Model& model, const HubBuild* build = nullptr, const discover::Ask* ask = nullptr, bool best = false);
    discover::Fit best_fit(const discover::Model& model) { return fit(model, nullptr, nullptr, true); }
    /// The fit of the build that was picked for a model, or of the one Mason chose.
    discover::Fit picked_fit(const discover::Model& model, const discover::Ask* ask = nullptr);
    void pick(const discover::Model& model, const HubBuild& build);
    std::optional<MemoryProfile> known(const discover::Model& model, const HubBuild& build) { return reader_.known(model, build); }
    std::vector<discover::Hit> day_hits();
    const discover::Model* model_of(const std::string& id) const;
    /// The model in use, when the day's list or the search has it.
    const discover::Model* in_use() const;
    std::string maker_name(const std::string& maker);
    /// A maker's picture on this computer. Empty until it is here, or when there is none; it is fetched behind the page.
    std::string picture(const std::string& maker);

    // ---- moving about ----
    const Spot& at() const { return at_; }
    /// Where the way back leads, or null.
    const Spot* before() const { return back_.empty() ? nullptr : &back_.back().first; }
    void go(const Spot& spot);
    void back();
    void home();
    /// Changes who is compared without adding a step to go back through.
    void compare_these(std::vector<std::string> ids);
    void compare_with(const discover::Model& model);
    /// How far the page is scrolled, kept by the page; `turn` counts the steps taken, so the page knows to follow.
    double scroll = 0;
    int turn = 0;
    void read_model(const std::string& id);
    bool missing(const std::string& id) const { return missing_.count(to_lower(id)) > 0; }

    // ---- what was made from a model ----
    const std::optional<std::vector<discover::Reader::Made>>& made() const { return made_; }
    const std::string& made_problem() const { return made_problem_; }
    void read_made(const Spot& spot);
    /// A build from another maker: the model's page with that repository's files. `failed` says why not.
    void open_build(const std::string& model, const std::string& repository, std::function<void(const std::string&)> failed);

    // ---- search ----
    /// What is in the search box; the page keeps it the same as its box.
    std::string typed;
    const discover::Ask& ask() const { return ask_; }
    discover::Order order = discover::Order::BestMatch;
    std::string chosen;
    const std::string& search_problem() const { return search_problem_; }
    bool searching() const { return search_cancel_ != nullptr; }
    bool answered() const { return found_.has_value(); }
    /// Reads what is in the box and looks for it: in the day's list at once, on Hugging Face when `hub` is set.
    void start_search(bool hub);
    /// A quick filter, a maker or a kept chip, with these words in the box.
    void search_for(const discover::Ask& kept, const std::string& words);
    void ask_hub();
    /// Every model of the day, most trending first, in the search's list.
    void show_all_trending();
    /// The results in order. Until Hugging Face answers they come from the day's list.
    discover::Results results();
    /// Models that can join the comparison.
    std::vector<discover::Hit> known_hits();

    // ---- kept between starts ----
    /// The title bar's "New and fits" model, from the list read before.
    std::optional<discover::Hit> new_and_fits();
    void put_away(const std::string& id);
    bool tests_later(const HubBuild& build);
    void test_later(const HubBuild& build, bool on);
    /// Starts a test that was asked for, once its file is here and nothing is running.
    void run_waiting_test();

private:
    using Work = std::function<std::function<void()>(const CancelToken&)>;
    struct Job {
        std::thread thread;
        std::shared_ptr<std::atomic<bool>> done;
        CancelToken cancel;
    };
    struct Kept {
        std::set<std::string> put_away;
        std::vector<std::string> order, to_test;
    };
    /// Runs `work` on its own thread; what it returns runs on the main loop.
    CancelToken run(Work work, CancelToken cancel = nullptr);
    void learn(std::vector<discover::Model> models, size_t most, const CancelToken& cancel);
    void enter(const Spot& spot, double scroll);
    void open_model(const std::string& id);
    Kept& kept();
    void keep();

    Controller& controller_;
    const Post post_;
    const std::shared_ptr<bool> alive_ = std::make_shared<bool>(true);
    discover::Reader reader_;
    std::list<Job> jobs_;
    bool stopped_ = false;

    std::optional<discover::Day> day_;
    std::string problem_;
    bool reading_ = false, saved_read_ = false;
    discover::Pc pc_;
    std::string pc_for_;
    int shapes_ = 0;
    std::map<std::string, discover::Fit> fits_;
    Spot at_;
    std::vector<std::pair<Spot, double>> back_;
    /// Models that were opened, by the id they were asked for, in lower case.
    std::map<std::string, discover::Model> opened_;
    std::set<std::string> opening_, missing_;
    /// The build picked for a model on its page, by the file's name.
    std::map<std::string, std::string> picked_;
    std::map<std::string, std::string> pictures_;
    std::optional<std::vector<discover::Reader::Made>> made_;
    std::string made_for_, made_problem_;
    discover::Ask ask_, keep_;
    std::optional<std::vector<discover::Model>> found_;
    std::string search_problem_;
    CancelToken search_cancel_;
    std::optional<Kept> kept_;
};

}  // namespace mason::app
