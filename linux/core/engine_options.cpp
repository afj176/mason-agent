#include "engine_options.hpp"

#include <algorithm>
#include <cctype>
#include <chrono>
#include <cstdlib>
#include <filesystem>
#include <map>
#include <mutex>
#include <optional>

#include "models.hpp"

namespace mason::engine_options {

namespace fs = std::filesystem;

namespace {
constexpr const char *kConversation = "ngram-mod", *kLayers = "draft-mtp";
/// What llama-server reads when an option isn't given: a choice of the user's own, so Mason makes none.
constexpr const char *kGuessVariable = "LLAMA_ARG_SPEC_TYPE", *kExpertVariable = "LLAMA_ARG_N_CPU_MOE";

std::mutex lock;
std::map<std::string, EngineOptions> known;

/// One build, by path, size and time, so an answer never outlives it; empty when it can't be read.
std::string version(const std::string& server) {
    std::error_code failure;
    const auto size = server.empty() ? 0 : fs::file_size(server, failure);
    if (failure || size == 0) return "";
    const auto changed = fs::last_write_time(server, failure);
    return server + "|" + std::to_string(size) + "|" + std::to_string(failure ? 0 : changed.time_since_epoch().count());
}

std::optional<EngineOptions> answer(const std::string& build) {
    std::lock_guard<std::mutex> guard(lock);
    const auto found = known.find(build);
    return found == known.end() ? std::nullopt : std::optional(found->second);
}

EngineOptions allowed(EngineOptions options) {
    const auto set = [](const char* variable) {
        const char* value = std::getenv(variable);
        return value && *value;
    };
    if (set(kGuessVariable)) options.guess_ahead = options.predicts = false;
    if (set(kExpertVariable)) options.experts_out = false;
    return options;
}

bool in_word(char c) { return std::isalnum(static_cast<unsigned char>(c)) || c == '_' || c == '-'; }

/// The word that follows an option: "none,draft-mtp,ngram-mod", or "[none|ngram-mod]" in older builds.
std::string word_after(const std::string& help, const std::string& option) {
    for (size_t at = help.find(option); at != std::string::npos; at = help.find(option, at + 1)) {
        size_t from = at + option.size();
        while (from < help.size() && std::isspace(static_cast<unsigned char>(help[from]))) from++;
        if (from == at + option.size()) continue;
        if (from < help.size() && help[from] == '[') from++;
        size_t end = from;
        while (end < help.size() && (in_word(help[end]) || help[end] == ',' || help[end] == '|')) end++;
        if (end > from) return help.substr(from, end - from);
    }
    return "";
}

/// Whether the help names this option, and not only a longer one that begins the same.
bool names(const std::string& help, const std::string& option) {
    for (size_t at = help.find(option); at != std::string::npos; at = help.find(option, at + 1)) {
        if (at + option.size() == help.size() || !in_word(help[at + option.size()])) return true;
    }
    return false;
}
}  // namespace

EngineOptions parse(const std::string& help) {
    std::string kinds = word_after(help, kGuesses);
    std::replace(kinds.begin(), kinds.end(), '|', ',');
    kinds = "," + kinds + ",";
    const auto has = [&](const char* kind) { return kinds.find("," + std::string(kind) + ",") != std::string::npos; };
    return {help.find(kCacheRam) != std::string::npos, has(kConversation), has(kLayers), names(help, kExperts)};
}

EngineOptions ask(const std::string& server) {
    const std::string build = version(server);
    if (build.empty()) return kNone;
    if (const auto said = answer(build)) return allowed(*said);
    const std::string help = program_output({server, "--help"}, std::chrono::seconds(15), true);
    if (help.empty()) return kNone;
    const EngineOptions options = parse(help);
    {
        std::lock_guard<std::mutex> guard(lock);
        known[build] = options;
    }
    return allowed(options);
}

EngineOptions of(const std::string& server) { return allowed(answer(version(server)).value_or(EngineOptions{})); }

std::vector<std::string> guessing(bool conversation, bool layers) {
    if (!conversation && !layers) return {};
    return {kGuesses, std::string(conversation ? kConversation : "") + (conversation && layers ? "," : "") + (layers ? kLayers : "")};
}

}  // namespace mason::engine_options
