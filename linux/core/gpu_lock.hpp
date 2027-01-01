// One GPU, many runs: the foreground request, background runs in their own processes, and helpers all send requests
// to a model server that runs one at a time. A profile-wide OS file lock, `<data home>/inference/gpu0.lock`, is held
// around each model request (never longer), so they take turns instead of overloading the server. A foreground
// request gets priority: while one is waiting, a background run does not take the lock, and says "Waiting for the GPU".
#pragma once
#include "model.hpp"

namespace mason::gpu_lock {

/// What a background run shows while it waits for its turn.
inline constexpr const char* kWaiting = "Waiting for the GPU";

/// The lock file for a data home.
fs::path file(const fs::path& home);

/// Turns the lock on for this process: every OpenAIClient request takes a turn first. The app and the command line
/// are foreground; a background worker is not. Off until called, so tests and scripts never touch a real profile.
void configure(const fs::path& home, bool background);
bool configured();
/// Told true when this process starts waiting for its turn, and false when it has it.
void set_waiting(std::function<void(bool)> on_wait);

/// Whether a foreground request in any process is waiting for the lock now.
bool foreground_waiting(const fs::path& home);

/// Holds the lock for its lifetime. Waits for it first, stopping when `cancel` is set. A turn taken on a thread that
/// already holds one does nothing, so a model wrapped twice never waits on itself.
class Turn {
public:
    /// Uses this process's configuration; does nothing when the lock is not configured.
    explicit Turn(const CancelToken& cancel = nullptr);
    Turn(const fs::path& home, bool background, const CancelToken& cancel, const std::function<void(bool)>& on_wait = nullptr);
    ~Turn();
    Turn(const Turn&) = delete;
    Turn& operator=(const Turn&) = delete;
    bool waited() const { return waited_; }

private:
    void take(const fs::path& home, bool background, const CancelToken& cancel, const std::function<void(bool)>& on_wait);
    int fd_ = -1;
    bool waited_ = false;
    bool counted_ = false;
};

/// A model whose every request takes a turn on the lock of `home`. Background runs and tests wrap their model in one.
class TakingTurns : public ChatModel {
public:
    TakingTurns(ChatModel& inner, fs::path home, bool background, std::function<void(bool)> on_wait = nullptr)
        : inner_(inner), home_(std::move(home)), background_(background), on_wait_(std::move(on_wait)) {}
    std::string name() const override { return inner_.name(); }
    int context_window() override { return inner_.context_window(); }
    bool keeps_thinking() override { return inner_.keeps_thinking(); }
    ModelReply complete(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>& tools, const std::function<void(const std::string&)>& on_text, const CancelToken& cancel) override {
        const Turn turn(home_, background_, cancel, on_wait_);
        return inner_.complete(messages, tools, on_text, cancel);
    }
    ModelReply stream(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>& tools, const StreamSink& sink, const CancelToken& cancel) override {
        const Turn turn(home_, background_, cancel, on_wait_);
        return inner_.stream(messages, tools, sink, cancel);
    }
    ChatModel& inner() { return inner_; }

private:
    ChatModel& inner_;
    fs::path home_;
    bool background_;
    std::function<void(bool)> on_wait_;
};

}  // namespace mason::gpu_lock
