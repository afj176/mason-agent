// Reads Discover from Hugging Face (docs/design/discover.md, section 12): the day's list, a search, one model, what was
// made from it and the makers' pictures. One reader for the whole app; the rules it follows are in discover. Everything
// here waits for the network, so never on the app's main loop. It is safe to call from several threads.
#pragma once
#include <atomic>
#include <condition_variable>
#include <mutex>

#include "discover.hpp"
#include "downloads.hpp"
#include "hub_header.hpp"
#include "model_needs.hpp"

namespace mason::discover {

constexpr const char* kCacheFile = "discover-cache.json";
constexpr const char* kSearchFile = "discover-searches.json";
constexpr const char* kShapesFile = "discover-shapes.json";
constexpr const char* kPictureFolder = "discover-makers";
constexpr size_t kDayModels = 24;
constexpr int kDayRequests = 240;
/// A search is answered from this computer for this long.
constexpr std::time_t kSearchFresh = 3600;
constexpr size_t kSearchesKept = 12;

/// An answer to one GET. Redirects are not followed; `location` says where one leads.
struct WebReply {
    long status = 0;
    std::string body, type = "", location = "";
};
/// One GET over HTTPS, of at most `most` bytes. It throws Error when nothing answers. Tests stand in for it.
using WebGet = std::function<WebReply(const std::string& url, double seconds, size_t most, const CancelToken& cancel)>;

/// The engine Discover asks what models need (docs/design/model-pages.md §4): where its server is, the device models go on,
/// and whether they run on the processor.
struct FitEngine {
    std::string server, devices;
    bool cpu = false;
    /// From the reading the pages use; nothing without an engine, or while nothing says yet where models run.
    static std::optional<FitEngine> of(const std::string& server, const MemoryReading& reading);
};

class Reader {
public:
    explicit Reader(fs::path home, WebGet get = nullptr, RangeRequest header = nullptr);
    /// How long Mason waits before it asks once more for something that got no answer.
    std::chrono::milliseconds again{1000};

    /// The list as it was last read, whatever its age. Never asks Hugging Face.
    std::optional<Day> saved();
    /// The models read so far, most trending first, and how many there will be.
    using Arrived = std::function<void(const std::vector<Model>& models, size_t total)>;
    /// Reads the day's list and keeps it. Throws HubBusy when Hugging Face says to slow down, and Error when it doesn't
    /// answer at all. `arrived` is called as models come in, on the thread that read one.
    Day day(const CancelToken& cancel, const Arrived& arrived = nullptr);
    /// Asks again for the models something of was missing, and only for those. The same list when none of them answered.
    Day mend(const Day& day, const CancelToken& cancel);
    /// The list with models that were read again. What is worse than what it had is left out.
    Day with(Day day, const std::vector<Model>& newer);
    /// The models to judge for an ask. A search from the last hour is answered from this computer, and an older one when
    /// Hugging Face doesn't answer. Throws when nothing answers: an empty list means that there is none.
    std::vector<Model> search(const Ask& ask, const Day* day, const CancelToken& cancel);
    /// One model by its repository. A build's name gives the model it was made from, with the builds of that repository.
    /// Nothing when Hugging Face doesn't have it; throws when it doesn't answer. When only that repository's files got no
    /// answer the model is unread and has no build: another repository's are never shown for those that were asked for.
    std::optional<Model> model(const std::string& id, const CancelToken& cancel);
    /// The files of one repository of builds. Throws when they can't be read.
    HubRepository build(const std::string& id, const CancelToken& cancel);
    struct Made {
        std::string id;
        int64_t downloads = 0;
        bool gguf = false;
    };
    /// What was made from a model: "quantized", "finetune", "adapter" or "drafter", most downloaded first. Throws when
    /// Hugging Face doesn't answer.
    std::vector<Made> made_from(const std::string& id, const std::string& kind, const CancelToken& cancel);

    /// The engine that is asked what a model needs. Set by whoever reads the memory; without one the estimate from the
    /// header stays.
    void use(std::optional<FitEngine> engine);
    /// What a build needs, when a header of its shape was read; nothing leaves the estimate from its size. With `exact` the
    /// engine itself worked it out.
    std::optional<MemoryProfile> known(const Model& model, const HubBuild& build);
    /// What fits is still being worked out for this model, so nothing is said about it yet.
    bool checking(const Model& model);
    /// Works out what models need: one header for each shape that isn't known (at most `most`, in the order given), which the
    /// engine is asked about too, three at a time; then the lists of tensors of the builds that `builds` names. `changed` is
    /// called whenever more is known, and `builds` too on the thread that read it. After `longest` no further header is
    /// begun: on a slow line the rest waits for the next time.
    void learn(const std::vector<Model>& wanted, size_t most, const std::function<void()>& changed, const CancelToken& cancel, const std::function<std::vector<HubBuild>(const Model&)>& builds = nullptr,
               std::optional<std::chrono::milliseconds> longest = std::nullopt);

    /// A maker's name and picture, when they were read.
    std::optional<Maker> maker_of(const std::string& id);
    std::map<std::string, Maker> makers();
    /// A maker's picture as a file on this computer; empty when there is none or it can't be read.
    std::string picture(const std::string& maker, const CancelToken& cancel);
    /// The same without asking: only a picture that is here already.
    std::string kept_picture(const std::string& maker) const;

private:
    /// Counts the requests of one reading; past its limit, or once Hugging Face says to slow down, nothing more is asked.
    /// `missed`: something got no answer, so what was read is not all there is.
    class Budget {
    public:
        explicit Budget(int most) : most_(most) {}
        /// For one part of a reading: it counts with the others, and knows what it missed itself.
        explicit Budget(Budget& all) : all_(&all), most_(0) {}
        bool stopped() const { return all_ ? all_->stopped() : stopped_.load(); }
        bool missed() const { return missed_; }
        void stop() {
            if (all_) all_->stop();
            stopped_ = missed_ = true;
        }
        void miss() {
            missed_ = true;
            if (all_) all_->miss();
        }
        bool take() {
            if (all_ ? all_->take() : !stopped_ && ++used_ <= most_) return true;
            miss();
            return false;
        }

    private:
        Budget* const all_ = nullptr;
        const int most_;
        std::atomic<int> used_{0};
        std::atomic<bool> stopped_{false}, missed_{false};
    };
    /// An entry of the Hub as Discover needs it.
    struct Entry {
        std::string id, task;
        std::vector<std::string> tags;
        double trending = 0;
        int64_t downloads = 0;
        bool gated = false;
        std::optional<Parent> made;
        json entry;
    };
    /// One header: the size of its build, what that says, where its list of tensors is and what it weighs, and the weights of
    /// the other builds whose own lists were read, by the hash of their first file.
    struct Shape {
        double bytes = 0;
        MemoryProfile profile;
        std::time_t at = 0;
        std::optional<gguf::Place> place;
        std::optional<BuildWeights> own;
        std::map<std::string, BuildWeights> builds;
    };
    /// One of the six requests that may be under way.
    class Turn;

    static std::optional<Entry> read_entry(const json& item);
    /// One address, wherever Hugging Face moved it to on its own hosts.
    WebReply follow(std::string url, double seconds, size_t most, const CancelToken& cancel);
    /// One request, and a second one when the first got no answer. Nothing when there is none: `Budget::missed` tells that
    /// from "Hugging Face doesn't have it".
    std::optional<std::string> attempt(const std::string& url, double seconds, size_t most, Budget& budget, const CancelToken& cancel, const std::function<bool(const std::string&)>& good = nullptr);
    std::optional<json> ask(const std::string& path, Budget& budget, const CancelToken& cancel);
    std::vector<Entry> list(const std::string& query, Budget& budget, const CancelToken& cancel);
    std::shared_ptr<const Entry> one(const std::string& id, Budget& budget, const CancelToken& cancel);
    std::string page(const std::string& id, Budget& budget, const CancelToken& cancel);
    std::vector<std::pair<std::string, double>> group(const std::vector<Entry>& found, const std::vector<std::string>& words, Budget& budget, const CancelToken& cancel);
    std::optional<Model> fill(const std::string& id, double trending, Budget& budget, const CancelToken& cancel);
    std::vector<Model> fill_all(const std::vector<std::pair<std::string, double>>& ids, Budget& budget, const CancelToken& cancel, const std::function<void(const Model&)>& arrived = nullptr);
    void read_maker(const std::string& id, Budget& budget, const CancelToken& cancel);
    void read_makers(const std::vector<Model>& models, bool builds, Budget& budget, const CancelToken& cancel);
    Day kept(Day day);
    void read_shapes();
    void keep_shapes();
    /// The engine can still say more about a shape: it wasn't asked, or long ago.
    bool wanting(const std::string& key);
    /// Reads the header of the smallest build and has the engine work out its sizes from it, with nothing downloaded. Whoever
    /// wants the same one waits for it. True when more is known.
    bool read_header(const Model& model, const CancelToken& cancel);
    bool read_header(const std::string& key, const Model& model, const CancelToken& cancel);
    /// What one search found: the answer without the day's list, which is added when it is shown.
    struct Kept {
        std::string asked;
        Day answer;
    };
    std::vector<Kept> kept_searches() const;
    void keep_search(const std::string& asked, const std::vector<Model>& models);
    /// With a name, what Hugging Face finds; without, the day's list and what is trending of that kind.
    std::vector<Model> ask_hub(const Ask& ask, const Day* day, const std::string& asked, const CancelToken& cancel);
    std::optional<Model> model(const std::string& id, Budget& budget, const CancelToken& cancel);
    /// Nothing when it isn't there or can't be used, which is an answer too, and when there was none: `budget` missed it then.
    std::optional<HubRepository> build(const std::string& id, Budget& budget, const CancelToken& cancel);

    const fs::path home_;
    const WebGet get_;
    const RangeRequest header_;
    std::mutex lock_;
    std::condition_variable freed_;
    int asking_ = 0;
    /// Repositories read while Mason is open, and the ones being read now. By id in lower case, as all of these.
    struct Slot {
        bool done = false, cancelled = false, missed = false, stopped = false;
        std::shared_ptr<const Entry> entry;
    };
    std::map<std::string, std::shared_ptr<Slot>> entries_;
    std::map<std::string, Model> models_;
    std::map<std::string, Maker> makers_;
    /// By architecture, parameter count and declared context.
    std::map<std::string, Shape> shapes_;
    bool shapes_read_ = false;
    std::optional<FitEngine> engine_;
    /// How many want a shape that is being worked out, and the shapes whose header is being read.
    std::map<std::string, int> checking_;
    std::set<std::string> learning_;
    /// Shapes and files that the engine or Hugging Face had no use for since Mason was started.
    std::set<std::string> refused_;
};

}  // namespace mason::discover
