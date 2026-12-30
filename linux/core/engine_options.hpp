// What a llama-server build can be told at a start, from its own help: Mason never passes an option the build doesn't
// list (docs/design/faster-replies.md §4). The help is read once for each build.
#pragma once
#include <string>
#include <vector>

namespace mason {

/// Every current build has them all, so one that wasn't asked yet counts as one of them.
struct EngineOptions {
    bool cache_ram = true;    ///< how much memory saved prompts may take (saved_prompts.hpp)
    bool guess_ahead = true;  ///< guessing from the conversation
    bool predicts = true;     ///< guessing with the model's own prediction layers
    bool experts_out = true;  ///< keeping the experts of some layers in system memory
    bool operator==(const EngineOptions&) const = default;
};

namespace engine_options {

constexpr const char *kCacheRam = "--cache-ram", *kGuesses = "--spec-type", *kExperts = "--n-cpu-moe";
constexpr EngineOptions kNone{false, false, false, false};

EngineOptions parse(const std::string& help);
/// What this build lists, without what the user set for llama-server themselves. A build that doesn't answer has none,
/// and is asked again the next time. Not for the main loop.
EngineOptions ask(const std::string& server);
/// What is known about a build without asking it.
EngineOptions of(const std::string& server);
/// The arguments for the ways of guessing that are on; none when there are none, which is what the engine does unasked.
std::vector<std::string> guessing(bool conversation, bool layers);

}  // namespace engine_options
}  // namespace mason
