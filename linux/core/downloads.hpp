// Model downloads that can pause and resume (docs/design/models-page.md M4, the downloads strip). A download keeps its
// bytes in "<file>.partial" beside the file it becomes, with "<file>.partial.json" saying which published file they
// belong to, in the same shape as on macOS: {"repository", "revision", "file", "bytes", "sha256", "etag", "task",
// "tags", "updated"}. Unfinished downloads are listed in model-downloads.json under
// "unfinished", so a paused one is still there after Mason quits and picks up where it stopped. Cancel deletes the
// partial files. The app and every `mason` share the list: a pause or cancel asked from one reaches the one downloading.
#pragma once
#include "models.hpp"

namespace mason {

/// Thrown when a download stops and keeps its partial files to resume later. The message says why, in plain words.
struct DownloadPaused : Error {
    using Error::Error;
};

/// A model download that has not finished: running, paused, or stopped when Mason quit.
struct UnfinishedDownload {
    /// What a person reads: "Qwen3-8B Q4_K_M".
    std::string name;
    /// The repository at the revision the files are pinned to, with its license, task and tags (no builds or entry).
    HubRepository repository;
    /// The model, then its picture reader when one goes with it.
    std::vector<HubBuild> files;
    /// Start it once it is verified.
    bool use_after = false;
    /// The process downloading it now; 0 while it is paused.
    int pid = 0;
    /// "pause" or "cancel" when another window or `mason` asked the one downloading to stop.
    std::string stop;
    std::string key() const;
    int64_t total() const;
    /// Bytes on disk: finished files and partial ones.
    int64_t done() const;
    /// A live process is downloading it.
    bool running() const;
};

namespace downloads {

/// Where Hugging Face files come from; a test server in the tests.
struct Source {
    std::string base = "https://huggingface.co/";
    std::vector<std::string> hosts = {"huggingface.co", "hf.co"};
};

/// Mason's model folder for this repository's file, and the partial file beside it.
fs::path target_of(const std::string& repository, const HubBuild& build);
fs::path partial_of(const std::string& repository, const HubBuild& build);

/// The name a person reads for a build: the repository's model name and the quantisation ("Qwen3-8B Q4_K_M").
std::string shown_name(const HubRepository& repository, const HubBuild& build);
/// A download for this build (and its picture reader), not yet started.
UnfinishedDownload prepare(const HubRepository& repository, const HubBuild& build, const std::optional<HubBuild>& companion = std::nullopt, bool use_after = false);

/// The unfinished downloads, oldest first.
std::vector<UnfinishedDownload> unfinished(const fs::path& home = data_home());
/// The one whose name, file or key contains `text` (case ignored); the first when `text` is empty.
std::optional<UnfinishedDownload> find(const std::string& text, const fs::path& home = data_home());
void remember(const UnfinishedDownload& download, const fs::path& home = data_home());
void forget(const std::string& key, const fs::path& home = data_home());
/// Asks a download to stop: "pause" keeps its partial files, "cancel" deletes them. A running one stops within a
/// second; one that isn't running is cancelled at once (a pause has nothing to do). Returns false when there is no such download.
bool request_stop(const std::string& key, const std::string& how, const fs::path& home = data_home());
/// Deletes the partial files and forgets the download.
void discard(const UnfinishedDownload& download, const fs::path& home = data_home());

/// One file, resuming its partial when the bytes there belong to the same published file (revision, SHA-256, size);
/// anything else starts again from nothing. Verifies the SHA-256 of the whole file before it takes the file's name.
/// A mismatch deletes the partial; an interruption or Cancelled keeps it. Returns the file.
fs::path fetch_file(const HubRepository& repository, const HubBuild& build, const std::function<void(int64_t done, int64_t total)>& progress,
                    const CancelToken& cancel, const Source& source = Source(), DownloadResult* result = nullptr);

/// Runs (or resumes) a download: every file in turn, each from where it stopped. Stops for `cancel` or for a pause
/// asked through request_stop, keeping the partial files (throws DownloadPaused); a cancel asked through request_stop
/// deletes them (throws Cancelled). Returns the model file.
fs::path run(UnfinishedDownload download, const std::function<void(int64_t done, int64_t total)>& progress, const CancelToken& cancel,
             const fs::path& home = data_home(), const Source& source = Source());

}  // namespace downloads

}  // namespace mason
