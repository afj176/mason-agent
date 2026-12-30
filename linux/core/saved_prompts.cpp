#include "saved_prompts.hpp"

#include <algorithm>
#include <cmath>
#include <cstdlib>

namespace mason::saved_prompts {

namespace {
/// What llama-server reads when the option isn't given: an amount of the user's own, so Mason names none.
constexpr const char* kVariable = "LLAMA_ARG_CACHE_RAM";
constexpr double kMiB = 1048576.0;
constexpr int kStep = 256, kMost = 8192;

/// What the user set for llama-server themselves, as they wrote it.
std::string own() {
    const char* value = std::getenv(kVariable);
    return value ? value : "";
}
}  // namespace

int limit_mib(double memory_bytes) {
    return std::clamp(static_cast<int>(std::lround(std::clamp(memory_bytes / 8 / kMiB / kStep, 0.0, 1000.0))) * kStep, kStep, kMost);
}

int amount_mib(double memory_bytes, const std::optional<double>& left_bytes) {
    const int limit = limit_mib(memory_bytes);
    if (!left_bytes) return limit;
    const double left = std::floor(*left_bytes / kMiB / kStep) * kStep;
    return left < kStep ? kStep : static_cast<int>(std::min<double>(left, limit));
}

bool limited(const EngineOptions& engine) { return engine.cache_ram && own().empty(); }

std::vector<std::string> arguments(const std::optional<double>& share_bytes) {
    MemoryReading memory;
    try {
        if (const auto read = parse_meminfo(read_file("/proc/meminfo"))) memory = *read;
    } catch (const std::exception&) {
    }
    return {engine_options::kCacheRam, std::to_string(amount_mib(memory.total_bytes, share_bytes ? std::optional<double>(memory.free_bytes - *share_bytes) : std::nullopt))};
}

double room(const std::string& server, double memory_bytes) {
    if (!engine_options::of(server).cache_ram) return 0;
    const std::string set = own();
    if (!set.empty()) {
        char* end = nullptr;
        const double amount = std::strtod(set.c_str(), &end);
        if (*end == '\0' && amount >= 0) return std::min(amount * kMiB, memory_bytes);
    }
    return limit_mib(memory_bytes) * kMiB;
}

std::optional<MemoryReading> leaving_room(MemoryReading memory) {
    if (memory.prompt_bytes <= 0) return std::nullopt;
    if (!memory.gpu) memory.free_bytes = std::max(0.0, memory.free_bytes - memory.prompt_bytes);
    if (memory.system_free_bytes > 0) {
        // Never 0, which would read as memory that wasn't looked at.
        memory.system_free_bytes = std::max(1.0, memory.system_free_bytes - memory.prompt_bytes);
        if (memory.gpu && memory.shared) memory.free_bytes = std::min(memory.free_bytes, memory.system_free_bytes + memory.aside_free_bytes);
    }
    memory.prompt_bytes = 0;
    return memory;
}

}  // namespace mason::saved_prompts
