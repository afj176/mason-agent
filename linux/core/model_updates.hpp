// What Hugging Face has now of the models that are here, one list for the app and every `mason`: `model-updates.json` in
// Mason's data folder (docs/design/model-pages.md §7). A repository is asked for at most once a day, and not at all while
// "Check for updates" is off. The request names only the repository. The list keeps its files with size and hash, and a
// model has a newer version when its build has other files now.
#pragma once
#include "downloads.hpp"

#include <ctime>
#include <mutex>

namespace mason {

/// A newer version of a model that is here.
struct ModelUpdate {
    std::string repository;
    HubBuild build;
    /// The image reader that comes with it.
    std::optional<HubBuild> reader = {};
    /// What has to be downloaded for it.
    int64_t fetch = 0;
    /// The folder of the download it takes the place of. Empty when the file here belongs to another program: then the newer
    /// one is a model of its own.
    fs::path folder = {};
    /// The files that didn't change, by their name in the repository, and the old parts the newer version doesn't have.
    std::set<std::string> kept = {};
    std::vector<std::string> former = {};
    /// The names of new files that aren't the old version's: what has one already is the user's.
    std::vector<std::string> own = {};

    bool replaces() const { return !folder.empty(); }
    static constexpr const char* kTitle = "Newer version available";
    /// Said when the model that was updated is loaded.
    static constexpr const char* kNextTime = "The newer version is used the next time you load this model.";
    /// "Update, 10.4 GB", or "Get it, 21.9 GB" where the old file stays.
    std::string button() const;
    /// What the button does, under it or as its tooltip.
    std::string hint() const;
    /// The download that brings it. `repository` is what was just read, so its files come from the commit they were listed at.
    UnfinishedDownload download(const HubRepository& repository) const;
    /// "Newer version: " and how far it is ("3.1 of 6.8 GB · 2 min left"), or that it stopped.
    static std::string coming_text(const UnfinishedDownload& download, const std::string& progress);
};

class ModelUpdates {
public:
    /// Reads one repository's files. Throws HubMissing when it is gone or closed.
    using Read = std::function<HubRepository(const std::string& id, const CancelToken& cancel)>;
    using Records = std::map<std::string, downloads::Record>;

    explicit ModelUpdates(fs::path home = data_home());
    /// Asks for one repository now, before an update. This and `check` are all that fill the list. What Discover shows never
    /// does, because that may be from earlier. Throws what `read` does.
    HubRepository ask(const std::string& id, const CancelToken& cancel = nullptr, const Read& read = hub_files, std::time_t now = std::time(nullptr));
    /// Asks for the repositories of `models` that weren't asked for today, four at a time. Returns whether any was read. A
    /// failure is silent, and tried again after an hour. A question that was stopped counts as never asked.
    bool check(const std::vector<LocalModel>& models, const CancelToken& cancel = nullptr, const Read& read = hub_files, std::time_t now = std::time(nullptr));
    /// The repository a model came from: what its download says, else what its folder says. Empty when nobody knows.
    std::string repository_of(const LocalModel& model);
    /// The newer version of a model. Only what its own repository has now of the very build it is counts, and only while it
    /// isn't here yet. `models` are all that are here.
    std::optional<ModelUpdate> of(const LocalModel& model, const std::vector<LocalModel>& models);
    /// The same against a repository that was just read.
    std::optional<ModelUpdate> newer(const LocalModel& model, const HubRepository& repository, const std::vector<LocalModel>& models);
    /// What to say when no model has a newer version: that they are up to date only when Hugging Face said so.
    std::string nothing(const std::vector<LocalModel>& models, std::time_t now = std::time(nullptr));
    /// The download that brings the newer version of a model, while it isn't finished.
    std::optional<UnfinishedDownload> coming(const LocalModel& model, const std::vector<UnfinishedDownload>& unfinished);

private:
    struct Known {
        std::time_t checked = 0;
        json files = json::array();  ///< {"Path", "Size", "Hash", "Lfs"}
        std::optional<std::vector<HubBuild>> builds = {};
    };
    std::map<std::string, Known> load() const;
    void refresh();
    void keep(const std::string& repository, json files, std::time_t at);
    bool allowed();
    const Records& records();
    std::string source_of(const LocalModel& model);
    std::vector<std::string> sources(const std::vector<LocalModel>& models);
    std::optional<ModelUpdate> compare(const LocalModel& model, const std::string& repository, const std::vector<HubBuild>& builds, const std::vector<LocalModel>& models);

    const fs::path home_, path_;
    std::recursive_mutex lock_;
    /// By the repository's name in lower case, and how each is written.
    std::map<std::string, Known> read_;
    std::map<std::string, std::string> written_;
    std::map<std::string, std::time_t> tried_;
    std::string seen_, records_seen_;
    Records records_;
    bool on_ = false;
    std::optional<std::chrono::steady_clock::time_point> on_at_;
};

}  // namespace mason
