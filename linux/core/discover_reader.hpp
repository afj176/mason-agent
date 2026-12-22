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

namespace mason::discover {

constexpr const char* kCacheFile = "discover-cache.json";
constexpr const char* kSearchFile = "discover-searches.json";
constexpr const char* kShapesFile = "discover-shapes.json";
constexpr const char* kPictureFolder = "discover-makers";
constexpr size_t kDayModels = 24;
constexpr int kDayRequests = 200;
constexpr std::time_t kFresh = 24 * 3600;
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

class Reader {
public:
    explicit Reader(fs::path home, WebGet get = nullptr, RangeRequest header = nullptr);

    /// The list as it was last read, whatever its age. Never asks Hugging Face.
    std::optional<Day> saved();
    /// Reads the day's list and keeps it. Throws HubBusy when Hugging Face says to slow down, and Error when it doesn't
    /// answer at all.
    Day day(const CancelToken& cancel);
    /// The models to judge for an ask. A search from the last hour is answered from this computer, and an older one when
    /// Hugging Face doesn't answer.
    std::vector<Model> search(const Ask& ask, const Day* day, const CancelToken& cancel);
    /// One model by its repository. A build's name gives the model it was made from.
    std::optional<Model> model(const std::string& id, const CancelToken& cancel);
    /// The files of one repository of builds. Throws when they can't be read.
    HubRepository build(const std::string& id, const CancelToken& cancel);
    struct Made {
        std::string id;
        int64_t downloads = 0;
        bool gguf = false;
    };
    /// What was made from a model: "quantized", "finetune", "adapter" or "drafter", most downloaded first.
    std::vector<Made> made_from(const std::string& id, const std::string& kind, const CancelToken& cancel);

    /// What a build needs, when a header of its shape was read; nothing leaves the estimate from its size.
    std::optional<MemoryProfile> known(const Model& model, const HubBuild& build);
    /// Reads the headers of the shapes not known yet, in the order given and at most `most`, three at a time. `changed` is
    /// called after each, on the thread that read it.
    void learn(const std::vector<Model>& wanted, size_t most, const std::function<void()>& changed, const CancelToken& cancel);

    /// A maker's name and picture, when they were read.
    std::optional<Maker> maker_of(const std::string& id);
    std::map<std::string, Maker> makers();
    /// A maker's picture as a file on this computer; empty when there is none or it can't be read.
    std::string picture(const std::string& maker, const CancelToken& cancel);
    /// The same without asking: only a picture that is here already.
    std::string kept_picture(const std::string& maker) const;

private:
    /// Counts the requests of one reading; past its limit, or once Hugging Face says to slow down, nothing more is asked.
    struct Budget {
        explicit Budget(int limit) : most(limit) {}
        const int most;
        std::atomic<int> used{0};
        std::atomic<bool> stopped{false};
        /// Something wasn't answered, so what was read isn't whole.
        std::atomic<bool> missed{false};
        bool whole() const { return !stopped && !missed && used <= most; }
        bool take() { return !stopped && ++used <= most; }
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
    struct Shape {
        double bytes = 0;
        MemoryProfile profile;
    };
    /// One of the six requests that may be under way.
    class Turn;

    static std::optional<Entry> read_entry(const json& item);
    std::optional<json> ask(const std::string& path, Budget& budget, const CancelToken& cancel);
    std::vector<Entry> list(const std::string& query, Budget& budget, const CancelToken& cancel);
    std::shared_ptr<const Entry> one(const std::string& id, Budget& budget, const CancelToken& cancel);
    std::string page(const std::string& id, Budget& budget, const CancelToken& cancel);
    std::vector<std::pair<std::string, double>> group(const std::vector<Entry>& found, const std::vector<std::string>& words, Budget& budget, const CancelToken& cancel);
    std::optional<Model> fill(const std::string& id, double trending, Budget& budget, const CancelToken& cancel);
    std::vector<Model> fill_all(const std::vector<std::pair<std::string, double>>& ids, Budget& budget, const CancelToken& cancel);
    void read_maker(const std::string& id, Budget& budget, const CancelToken& cancel);
    void read_shapes();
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

    const fs::path home_;
    const WebGet get_;
    const RangeRequest header_;
    std::mutex lock_;
    std::condition_variable freed_;
    int asking_ = 0;
    /// Repositories read while Mason is open, and the ones being read now. By id in lower case, as all of these.
    struct Slot {
        bool done = false, cancelled = false;
        std::shared_ptr<const Entry> entry;
    };
    std::map<std::string, std::shared_ptr<Slot>> entries_;
    std::map<std::string, Model> models_;
    std::map<std::string, Maker> makers_;
    /// By architecture, parameter count and declared context, in the order they were read.
    std::vector<std::pair<std::string, Shape>> shapes_;
    bool shapes_read_ = false;
};

}  // namespace mason::discover
