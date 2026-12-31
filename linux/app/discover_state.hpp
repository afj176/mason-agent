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
    enum class Step { Home, Search, Model, Made };
    struct Spot {
        Step step = Step::Home;
        std::string id = "", kind = "";
        bool operator==(const Spot&) const = default;
    };
    /// The first list while it is read: the models that have arrived, and how many there will be.
    struct Arriving {
        std::vector<discover::Model> models;
        size_t total = 0;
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
    /// Reads the day's list when it is a day old, or only what was missing in it, then the headers it doesn't know yet.
    /// An earlier list stays until the new one is whole.
    void read_day(bool again = false);
    bool reading() const { return reading_; }
    /// Set while there was no list before the one that is read.
    const Arriving* arriving() const { return arriving_ ? &*arriving_ : nullptr; }
    const std::string& problem() const { return problem_; }

    // ---- how models sit here ----
    /// This computer as a newcomer would find it: the model in use has made room, others that are loaded stay.
    const discover::Pc& pc();
    /// The same with nothing else open (docs/design/model-pages.md §5). Null when that gives back too little to speak of.
    const discover::Pc* open_pc();
    /// All of Discover shows what fits with nothing else open, until Mason is closed or there is nothing to give back.
    bool alone() { return show_alone_ && open_pc(); }
    void show_alone(bool alone);
    const discover::Pc& shown_pc() { return alone() ? *open_pc() : pc(); }
    std::vector<const LocalModel*> files_here(const discover::Model& model) const;
    /// The model with the files that are here among its builds, also those its repository doesn't have (any more).
    discover::Model with_here(const discover::Model& model) const { return model.unread ? model : discover::with_files(model, files_here(model)); }
    const LocalModel* file_here(const discover::Model& model, const discover::Fit& fit) const;
    /// How a model does here: the build that was named, else the one on this computer, else (or with `best`) the best fit;
    /// right now or with nothing else open, whichever Discover shows unless `alone` says.
    discover::Fit fit(const discover::Model& model, const HubBuild* build = nullptr, const discover::Ask* ask = nullptr, bool best = false, std::optional<bool> alone = std::nullopt);
    discover::Fit best_fit(const discover::Model& model) { return fit(model, nullptr, nullptr, true); }
    /// The answer in the other of the two rooms, when it is another one: right now while Discover shows nothing else open,
    /// and the other way round.
    std::optional<discover::Fit> other_fit(const discover::Model& model, const HubBuild* build = nullptr, bool best = false);
    /// With nothing else open some model of the day's list, or of those the search shows, has another answer.
    bool day_differs();
    bool search_differs();
    /// How many of the day's models fit, right now or with nothing else open, and how many there are.
    std::pair<int, int> day_fits(bool alone);
    /// The fit of the build that was picked for a model, or of the one Mason chose.
    discover::Fit picked_fit(const discover::Model& model, const discover::Ask* ask = nullptr);
    void pick(const discover::Model& model, const HubBuild& build);
    std::optional<MemoryProfile> known(const discover::Model& model, const HubBuild& build) { return reader_.known(model, build); }
    /// Its file's header is being read, so what fits is only estimated.
    bool checking(const discover::Model& model) { return reader_.checking(model); }
    std::vector<discover::Hit> hits_of(const std::vector<discover::Model>& models, std::optional<bool> alone = std::nullopt);
    std::vector<discover::Hit> day_hits(std::optional<bool> alone = std::nullopt);
    /// The model as far as it is known, one that was read whole before one with something missing. Null when it isn't.
    const discover::Model* model_of(const std::string& id) const;
    /// The model a file of this repository, or a file on this computer, is a build of, when its builds are known.
    const discover::Model* family_of(const std::string& repository) const;
    const discover::Model* family_of(const LocalModel& file) const;
    /// The models whose list of builds is open, not only the ladder.
    bool all_builds(const std::string& id) const { return all_builds_.count(to_lower(id)) > 0; }
    void show_all_builds(const std::string& id, bool all);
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
    /// How far the page is scrolled, kept by the page; `turn` counts the steps taken, so the page knows to follow.
    double scroll = 0;
    int turn = 0;
    /// Reads a model that isn't known, or what was missing of one that is. What is known stays in view meanwhile.
    void read_model(const std::string& id);
    /// Works out what every build of a model needs, or for a list the builds that would be shown first.
    void learn_builds(const discover::Model& model) { learn({model}, 1, nullptr, true); }
    bool reading_model(const std::string& id) const { return opening_.count(to_lower(id)) > 0; }
    /// It takes longer than usual.
    bool slowly(const std::string& id) const;
    /// Hugging Face doesn't have it; and it gave no answer about it.
    bool missing(const std::string& id) const { return missing_.count(to_lower(id)) > 0; }
    bool failed(const std::string& id) const { return failed_.count(to_lower(id)) > 0; }
    /// Opens the model a build belongs to on its page, with that build picked.
    void go_to(const discover::Model& model, const HubBuild& build);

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
    /// Hugging Face is being asked.
    bool searching() const { return search_cancel_ != nullptr; }
    bool answered() const { return found_.has_value(); }
    /// Reads what is in the box and looks for it: in the day's list at once, on Hugging Face when `hub` is set.
    void start_search(bool hub);
    /// A quick filter, a maker or a kept chip, with these words in the box.
    void search_for(const discover::Ask& kept, const std::string& words);
    void ask_hub();
    /// Every model of the day, most trending first, in the search's list.
    void show_all_trending();
    /// What matches on the day's list, which is there at the first letter and stays where it is; what Hugging Face found
    /// besides; and what comes close.
    struct Groups {
        std::vector<discover::Hit> today, more, close;
        size_t size() const { return today.size() + more.size() + close.size(); }
        /// All of them, in the order they are shown.
        std::vector<discover::Hit> all() const;
    };
    Groups groups();

    // ---- kept between starts ----
    /// The title bar's "New and fits" model, from the list read before.
    std::optional<discover::Hit> new_and_fits();
    void put_away(const std::string& id);

private:
    using Work = std::function<std::function<void()>(const CancelToken&)>;
    struct Job {
        std::thread thread;
        std::shared_ptr<std::atomic<bool>> done;
        CancelToken cancel;
    };
    struct Kept {
        std::set<std::string> put_away;
        std::vector<std::string> order;
    };
    /// Runs `work` on its own thread; what it returns runs on the main loop.
    CancelToken run(Work work, CancelToken cancel = nullptr);
    /// For a list the builds that would be shown first, for a model that was opened `every` one.
    void learn(std::vector<discover::Model> models, size_t most, const CancelToken& cancel, bool every = false, std::optional<std::chrono::milliseconds> longest = std::nullopt);
    void learn_day();
    void end_search();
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
    bool reading_ = false, saved_read_ = false, show_alone_ = false;
    std::optional<Arriving> arriving_;
    discover::Pc pc_;
    std::optional<discover::Pc> open_;
    std::string pc_for_;
    int shapes_ = 0;
    std::map<std::string, discover::Fit> fits_;
    Spot at_;
    std::vector<std::pair<Spot, double>> back_;
    /// Models that were opened, by the id they were asked for, in lower case.
    std::map<std::string, discover::Model> opened_;
    /// Models that are being read and since when, those Hugging Face doesn't have, and those it gave no answer about.
    std::map<std::string, std::chrono::steady_clock::time_point> opening_;
    std::set<std::string> missing_, failed_, all_builds_;
    /// The build picked for a model on its page, by the file's name.
    std::map<std::string, std::string> picked_;
    std::map<std::string, std::string> pictures_;
    std::optional<std::vector<discover::Reader::Made>> made_;
    std::string made_for_, made_problem_;
    discover::Ask ask_, keep_;
    std::optional<std::vector<discover::Model>> found_;
    std::string search_problem_;
    CancelToken search_cancel_, search_fits_;
    std::optional<Kept> kept_;
};

}  // namespace mason::app
