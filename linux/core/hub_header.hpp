// A model on Hugging Face before it is downloaded (docs/design/model-fit.md, section 9): only the header of its file is
// read, by the same reader and into the same estimate as a file on this computer.
#pragma once
#include "abilities.hpp"
#include "downloads.hpp"
#include "model_card.hpp"
#include "model_memory.hpp"

namespace mason::hub {

/// The most Mason reads of each part of a file that isn't downloaded.
constexpr int64_t kPartLimit = 64LL * 1024 * 1024;
/// The longest it takes to read them all.
constexpr std::chrono::seconds kReadLimit{90};

struct Header {
    std::string file;
    double bytes = 0;
    /// The build that was read, without a file for its images.
    MemoryProfile profile;
    DeclaredAbilities declared;
    /// The estimate for this build, or for another of the same repository: the context costs the same, and the weights
    /// follow the size (gguf::Tensors::resized). A file for its images counts by its size.
    MemoryProfile of(const HubBuild& build, const std::optional<HubBuild>& companion) const;
};

/// What one build needs, from the figures of another whose file takes `from` bytes: the context costs the same and the
/// weights follow the size. A file for its images counts by its size.
MemoryProfile scaled(MemoryProfile profile, double from, const HubBuild& build, const std::optional<HubBuild>& companion);

/// Reads the header of a build: a ranged request for each part, through the download's own hosts, that stops when the
/// list of tensors ends, up to four parts at once. What was read is kept while Mason is open. It throws when the file can't be read.
/// `request` stands in for the network in tests.
Header read(const HubRepository& repository, const HubBuild& build, const CancelToken& cancel = nullptr, const downloads::Source& source = downloads::Source(), const RangeRequest& request = nullptr);

/// A name in place of the file it isn't yet: what the Models card shows while nothing is downloaded.
LocalModel stand_in(const HubRepository& repository, const HubBuild& build);
/// "Up to 64K": the fit of a build in this memory, in the words of the model lists.
model_card::Fits fits(const Header& header, const HubRepository& repository, const HubBuild& build, const std::optional<HubBuild>& companion, const MemoryReading& memory);

}  // namespace mason::hub
