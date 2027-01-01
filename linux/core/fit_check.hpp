// Stand-ins for the files of a model that isn't here (docs/design/model-pages.md §4): the header Mason read, in a file as
// long as the real one that takes no room on the disk. The engine works out what a model needs from those two alone. They
// are deleted as soon as it has answered.
#pragma once
#include <memory>
#include <mutex>
#include <optional>

#include "model_memory.hpp"
#include "util.hpp"

namespace mason {

class FitCheck {
public:
    static constexpr const char* kFolder = "fit-check";
    /// A new, empty place for one build; null when it can't be made, or when this disk can't leave the rest of a file out.
    /// What a Mason that was stopped left behind goes first.
    static std::unique_ptr<FitCheck> open(const fs::path& home);
    ~FitCheck();
    FitCheck(const FitCheck&) = delete;
    FitCheck& operator=(const FitCheck&) = delete;
    /// The stand-in for one file: its first bytes, and the length of the real one. False when it couldn't be made.
    bool add(const std::string& file, const std::string& first, int64_t length);
    /// The file to ask the engine about: the first part of a split build. Empty until there is one.
    std::string model() const;

private:
    explicit FitCheck(fs::path folder) : folder_(std::move(folder)) {}
    const fs::path folder_;
    mutable std::mutex lock_;
    std::vector<std::string> parts_;
};

/// What one build of a model weighs, from its own list of tensors. The rest of what a model needs is the same in every
/// build.
struct BuildWeights {
    /// On the graphics chip, in system memory beside it, the copy of the word table that a file without an output table has
    /// on the chip, and the layers that guess tokens ahead, which `chip` leaves out.
    double chip = 0, host = 0, tied = 0, ahead = 0;
    double layer_bits = 0;
    /// Nothing when the list can't be told apart the way the model's profile is.
    static std::optional<BuildWeights> of(const std::optional<gguf::Tensors>& tensors, const MemoryProfile& profile);
    /// The profile of a build with its own weights instead of those that follow its size.
    MemoryProfile on(MemoryProfile profile) const;
};

}  // namespace mason
