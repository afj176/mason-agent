// Discover without a window or the network (docs/design/discover.md): how models are named, grouped and sized, what
// someone asked for, and the page's sections. The app and the command line call the same functions, and
// shared/discover/rules.json holds the examples every platform's tests run. Reading Hugging Face is in discover_reader.
#pragma once
#include <ctime>
#include <set>

#include "model_card.hpp"
#include "models_view.hpp"

namespace mason::discover {

constexpr double kSmallGb = 10;
constexpr int kLongContext = 262144, kNewDays = 30;

/// One result a model's page on Hugging Face holds for a benchmark.
struct Score {
    std::string dataset, task;
    double value = 0;
    bool verified = false;
    std::string notes = "";
    std::string key() const { return dataset + "|" + task; }
};

/// A model on Discover: everything Hugging Face says about it, with its copies grouped (section 2). How it fits is never
/// kept here: it is worked out each time it is shown.
struct Model {
    std::string id;
    std::optional<std::time_t> created;
    std::string task, license;
    int64_t parameters = 0, downloads = 0;
    double trending = 0;
    int builds = 0, fine_tunes = 0, add_ons = 0, speed_helpers = 0;
    /// The maker's own words, whole sentences from its page.
    std::string words;
    std::vector<Score> scores;
    std::optional<bool> tools, thinks, images, audio;
    int64_t context = 0;  ///< 0 when it isn't declared
    std::string architecture;
    /// The repository its builds come from (section 3); nothing when there is no GGUF of it.
    std::optional<HubRepository> build;
    /// Its builds couldn't be read, which is not the same as having none (docs/design/model-pages.md §2).
    bool unread = false;
    /// Something else of it couldn't be read. It is asked for again the next time.
    bool missed = false;
    std::string maker() const;
    std::string build_maker() const;
};
struct Maker {
    std::string name, picture;
};
/// The day's list as read from Hugging Face. Makers are kept by their id in lower case.
struct Day {
    std::time_t at = 0;
    std::vector<Model> models;
    std::map<std::string, Maker> makers;
    std::string coding_key, coding_name;
    /// What it was read with: one kept by an earlier version is read again, since it took "couldn't read" for "there is none".
    int facts = 0;
    static constexpr int kFacts = 1;
    /// What belongs together couldn't all be read, so the whole list is read again after an hour.
    bool loose = false;
    bool old(std::time_t now) const;
};
/// How long the day's list is good for.
constexpr std::time_t kFresh = 24 * 3600;

/// What someone asked for in the search box, read into filters (section 7).
struct Ask {
    std::string name;
    /// An exact repository from a pasted link or owner/name.
    std::string repository;
    std::string maker, quant;
    std::optional<double> under_gb;
    std::optional<int> context;
    bool fits = false, images = false, audio = false, tools = false, thinks = false, coding = false, fresh = false;
    bool any_need() const { return under_gb || context || fits || images || audio || tools || thinks || coding || fresh; }
    bool empty() const { return !any_need() && name.empty() && repository.empty() && maker.empty() && quant.empty(); }
    bool operator==(const Ask&) const = default;
};
enum class Order { BestMatch, Trending, Newest, MostDownloaded, Smallest };
/// "Best match", "Trending", "Newest", "Most downloaded", "Smallest".
const char* order_name(Order order);
/// `Unchecked`: how much memory there is can't be read. `Unread`: its builds couldn't be.
enum class Place { Graphics, Split, TooBig, NoBuild, NeedsAccess, NeedsEngine, Unchecked, Unread };

/// How a model sits on this computer now. `room` is the context it is shown at.
struct Fit {
    Place place = Place::NoBuild;
    std::optional<HubBuild> build;
    int room = 0;
    double need_gib = 0;
    /// The size shown: all of the download, the build and the file for its images; for a build that is here, what is on the disk.
    double bytes = 0;
    /// "In use" or "On this computer" when a file of the model is here, else empty.
    std::string here;
    /// It fits with no room to spare (the card's "Just fits").
    bool tight = false;
    /// There is no graphics chip to use: it runs on the processor, in system memory.
    bool processor = false;
    /// What it needs is still being worked out, so nothing is said about it yet.
    bool checking = false;
    bool wholly() const { return place == Place::Graphics; }
    bool enough() const { return wholly() && room >= sizes::coding_floor(); }
    models_view::Fact line() const;
    /// In the room of a row: "256K context", "Slower", "Too big". What is here is said beside it.
    models_view::Fact word() const;
    /// Another answer than `other`: another build, another context, or it fits instead of not.
    bool differs(const Fit& other) const;
};
/// One line of the list builds are chosen from (docs/design/model-pages.md §1): the build and its tag, empty for one that is
/// there because it was picked, is here or all are shown.
struct BuildRow {
    HubBuild build;
    std::string tag;
    /// It is the best fit, now or with nothing else open.
    bool best() const { return tag == "Best fit" || tag == "Best fit now" || tag == "Best alone"; }
};
/// This computer as Discover judges models: the memory there will be once the model in use has made room.
struct Pc {
    model_card::Room room;
    /// What the estimate from a file's size may use, and the memory it is taken from.
    double usable = 0;
    MemoryReading free;
};
Pc pc_of(const model_card::Room& room);
struct Hit {
    Model model;
    Fit fit;
    std::string miss = "";
};
/// What a build needs from the header of a file with the same shape, or nothing when none was read.
using Known = std::function<std::optional<MemoryProfile>(const Model&, const HubBuild&)>;
/// Whether the engine knows an architecture; nothing when that can't be told.
using Loads = std::function<std::optional<bool>(const std::string&)>;

// ---- names (section 2) ----------------------------------------------------------------------------------------------

/// "Qwen/Qwen4-35B-A3B" is "Qwen4 35B".
std::string title(const std::string& id);
/// The names of one list, by id: models that would read the same keep their full names.
std::map<std::string, std::string> titles(const std::vector<std::string>& ids);
/// "30B", "1.7B", "350M"; empty when Hugging Face doesn't say.
std::string weight(int64_t parameters);
/// "41.2M", "267K", "812".
std::string count(int64_t n);
/// "1,941": a whole number as it is read.
std::string whole(int64_t n);
/// "this week", "this month", "last month", then "March 2026".
std::string age(const std::optional<std::time_t>& created, std::time_t now);
bool is_new(const Model& model, std::time_t now);
/// "apache-2.0" is "Apache 2.0", "mit" is "MIT".
std::string licence(const std::string& license);
/// "2026-12-03T02:45:46.000Z" as a time; nothing when it isn't one.
std::optional<std::time_t> parse_time(const std::string& iso);

// ---- grouping (section 2) -------------------------------------------------------------------------------------------

/// What a repository was made from, as Hugging Face says.
struct Parent {
    std::string relation;
    std::vector<std::string> models;
};
/// The model a repository belongs to. `parent` reads another repository's parent (nothing when it can't be read).
std::string root(std::string id, std::optional<Parent> made, const std::function<std::optional<Parent>(const std::string&)>& parent, const std::vector<std::string>& words);
bool chats(const std::string& task);
/// A small model that only makes another one faster: a speed helper, never a model of its own.
bool helper(const std::string& id, const std::vector<std::string>& tags);

// ---- builds (section 3) ---------------------------------------------------------------------------------------------

/// The build's name is the model's name plus only words about size and format.
bool plain_copy(const std::string& build, const std::string& model);
/// The repository to take builds from, of those made from the model (id, needs access), most downloaded first; empty when
/// there is none.
std::string build_of(const std::string& model, const std::vector<std::pair<std::string, bool>>& made);
/// "Q4_K_M" from a file's name or a typed word; empty when it has none.
std::string quant(const std::string& name);
/// The builds that run on their own, smallest first.
std::vector<HubBuild> runnable(const std::optional<HubRepository>& repository);
/// Everything a download of this build fetches: the build, and the file for its images.
double bytes_of(const HubRepository& repository, const HubBuild& build);
/// Only files that hold the whole model: less than 0.7 bits for each parameter is a helper or an add-on lying beside it.
std::optional<HubRepository> whole_model(std::optional<HubRepository> repository, int64_t parameters);
/// A build in a few letters: its quant, or the last part of its file's name ("NVFP4").
std::string build_name(const HubBuild& build);
/// What stands over a fit that is only worked out from the size, as the card would say it; empty where nothing can be said yet.
std::string label_of(const Fit& fit, bool own);
/// "30B", unless the model's name already says it.
std::string weight_beside(const Model& model);
/// Up to five builds from smallest to sharpest around the one that is chosen as best. With `alone`, another one that is
/// best with nothing else open, that takes the place of its neighbour.
std::vector<std::pair<std::string, HubBuild>> ladder(std::vector<HubBuild> builds, const HubBuild& best, bool fits, const std::optional<HubBuild>& alone = std::nullopt);
/// The builds to choose from, smallest first: those of the ladder with their tags, and among them the ones `also` names
/// (picked, or on this computer); or all of them. Picking one never moves a row.
std::vector<BuildRow> rows(std::vector<HubBuild> builds, const std::optional<HubBuild>& best, bool fits, const std::optional<HubBuild>& alone, const std::function<bool(const HubBuild&)>& also, bool all);
/// "From Unsloth. Worked out by your engine, nothing downloaded." `reading`: the file's header is being read.
std::string how_known(const std::string& maker, const std::optional<MemoryProfile>& known, bool reading);
/// How many of the models fit.
int fitting(const std::vector<Fit>& all);
/// "9 of today’s 24 models fit right now, 17 with nothing else open."; empty when it is the same number.
std::string fitting_line(const std::vector<Fit>& now, const std::vector<Fit>& open);
/// Who made the repository a build comes from: "unsloth" of "unsloth/Qwen4-GGUF".
std::string owner(const std::string& id);
/// The download as the rest of Mason takes it.
models_view::Found found_of(const Model& model, const HubBuild& build);

// ---- what fits (section 4) ------------------------------------------------------------------------------------------

/// Room for a long coding session: eight times the coding floor. More context than this never costs sharpness.
int long_session();
/// How the model's best build sits on this computer. Without a known shape the estimate from the size is used.
Fit fit(const Model& model, const Pc& pc, const std::string& quant = "", const Loads& loads = nullptr, const std::string& here = "", const Known& known = nullptr, const std::optional<double>& under_gb = std::nullopt);
/// The builds that would be shown first in these rooms (now, and with nothing else open), each one once.
std::vector<HubBuild> best_in(const Model& model, const std::vector<Pc>& rooms, const Known& known);
/// The same from the card's own rules, for a build whose needs are known (`profile`, as it would run in `memory`); for a file
/// on this computer with what Mason has seen of it.
Fit placed(const HubBuild& build, double bytes, const MemoryProfile& profile, const MemoryReading& memory, const ModelRecord* record);
/// A model with every build of it that is on this computer, also those its repository doesn't have (any more).
Model with_files(Model model, const std::vector<const LocalModel*>& files);
/// The same for one build. A file on this computer is judged also while the builds on Hugging Face couldn't be read.
Fit fit_of(const Model& model, const HubBuild& build, const Pc& pc, const Loads& loads = nullptr, const std::string& here = "", const Known& known = nullptr);
/// The model card for a build that isn't here, as it would sit on this computer: the same words, bar and rules. Nothing until
/// the build's needs are `known` and the memory can be read.
std::optional<model_card::Card> card_of(const Model& model, const Fit& fit, const Pc& pc, const std::optional<MemoryProfile>& known, const std::string& runtime);
/// A file on this computer is this model: the same name, or the very file of its build.
bool is_file(const Model& model, const LocalModel& file);
/// The build a file on this computer is, so the size and the fit shown are its own and not those of a build that isn't here.
/// Nothing when it is not what was asked for.
std::optional<HubBuild> mine(const Model& model, const LocalModel& file, const std::string& quant = "", const std::optional<double>& under_gb = std::nullopt);
/// Which of the files here is meant when no build was named: the first when it `runs`, else the best fit among them. Nothing when
/// none is what was asked for.
std::optional<HubBuild> mine(const Model& model, const std::vector<const LocalModel*>& files, bool runs, const Pc& pc, const Known& known = nullptr, const std::string& quant = "", const std::optional<double>& under_gb = std::nullopt);
std::vector<std::string> can_do(const Model& model);
/// "Reads images, thinks and calls tools"; empty when nothing is declared.
std::string sentence(const std::vector<std::string>& parts);

// ---- scores (section 5) ---------------------------------------------------------------------------------------------

/// The result that counts for one benchmark: checked ones first, then those without extra tools, then the lowest.
const Score* score(const Model& model, const std::string& key);
/// The benchmark most of the models report, of those about code (`tags`: a benchmark's own tags).
std::string coding_key(const std::vector<Model>& models, const std::function<std::vector<std::string>(const std::string&)>& tags);
/// The coding score first, then one result for each other benchmark, up to `most`.
std::vector<Score> shown(const Model& model, const std::string& coding, size_t most = 4);
std::string score_name(const Score& score, const Day* day);
std::string score_text(double value);
std::string reported_by(const std::vector<Score>& scores, const std::string& maker);

// ---- the maker's words (section 2) ----------------------------------------------------------------------------------

/// The first real paragraph of a model's page as whole sentences, up to `most` characters.
std::string words(std::string page, const std::string& id, size_t most = 240);

// ---- search (section 7) ---------------------------------------------------------------------------------------------

Ask parse(std::string text);
/// What was typed, with the filters that were pressed or kept beside it.
Ask joined(Ask typed, const Ask& kept);
/// The filters as chips, each with the ask that is left when it is removed.
std::vector<std::pair<std::string, Ask>> chips(const Ask& ask, const std::string& maker_name = "");
/// The quick filters above the page, with the ask each one starts.
std::vector<std::pair<std::string, Ask>> quick();
/// The models of the day's list whose name or maker is what was asked for; the other filters are judged by `find`.
std::vector<Model> on_the_list(const std::vector<Model>& day, const Ask& ask);
/// What the model misses of what was asked, in words.
std::vector<std::string> misses(const Model& model, const Fit& fit, const Ask& ask, const std::string& coding_key, std::time_t now);
struct Results {
    std::vector<Hit> matches, close;
};
/// The matches in order, then the ones that come close.
Results find(const std::vector<Hit>& all, const Ask& ask, Order order, const std::string& coding_key, std::time_t now);
std::vector<Hit> ordered(std::vector<Hit> all, Order order, const std::string& coding_key, const std::vector<std::string>& words);

// ---- the page's sections (section 6) --------------------------------------------------------------------------------

std::vector<Hit> spotlight(const std::vector<Hit>& day);
std::vector<Hit> trending(const std::vector<Hit>& day, size_t most);
std::vector<Hit> best_at_coding(const std::vector<Hit>& day, const std::string& key);
std::vector<Hit> small_ones(const std::vector<Hit>& day);
std::vector<std::string> makers(const Day& day);
std::string maker_name(const Day* day, const std::string& maker);
/// The ticks under the spotlight's fit: its coding score and what it can do.
std::vector<std::string> facts(const Hit& hit, const Day& day, const std::vector<Hit>& all);
/// "Acme · 30B · this week": what stands under a name, without what isn't known.
std::string about(const Model& model, const Day* day, std::time_t now);
/// "41.2M downloads, 1,941 builds".
std::string numbers(const Model& model);

// ---- a model and the title bar (sections 8 and 9) --------------------------------------------------------------------

/// Up to three others that fit and aren't of another class (over four times the size), each with one thing that differs, and never the same thing twice.
std::vector<std::pair<Hit, std::string>> alike(const Hit& one, const std::vector<Hit>& day, const Day& list);
/// The title bar's "New and fits" model: newer, not here, fits wholly at a coding size and scores higher on code than the
/// one in use. Nothing when none does, or when the one in use has no score to compare.
std::optional<Hit> new_and_fits(const std::vector<Hit>& day, const std::string& coding_key, const Model* in_use, const std::set<std::string>& put_away, std::time_t now);

// ---- keeping it -----------------------------------------------------------------------------------------------------

json to_json(const Day& day);
/// Nothing when it isn't a day's list.
std::optional<Day> day_from(const json& saved);

}  // namespace mason::discover
