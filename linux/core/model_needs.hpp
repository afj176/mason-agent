// Exact memory needs (docs/design/model-fit.md, section 3): llama-fit-params, beside llama-server, works them out in
// under a second without loading weights. One runs at a time, in the background; the figures are kept in
// model-needs.json. Without the tool the estimate from the file's header stays.
#pragma once
#include "model_memory.hpp"

namespace mason::needs {

constexpr const char* kFile = "model-needs.json";

/// What a model takes at one size, in MiB: where it runs, and beside it in system memory.
struct Need {
    double model = 0, context = 0, compute = 0, host = 0;
};

/// The measured sizes of one model with one engine and device.
struct Table {
    std::map<std::string, Need> figures;
    static std::string name(const std::string& kv, bool cpu, int layers, int tokens);
    /// The figure at a size, or on the straight line between the measured sizes around it; nothing outside them.
    std::optional<Need> at(const std::string& kv, bool cpu, int layers, int tokens) const;
    /// The bytes a setup takes where it runs. A packed conversation or part of the layers that was not measured itself
    /// is worked out from the measured parts of the whole model. `shared`: what the engine keeps in system memory
    /// beside the chip comes out of the same memory, and counts too. `tensors`: what each layer weighs, when known.
    std::optional<double> bytes(const CachePlan& plan, bool cpu, int tokens, int blocks, bool shared = false, const gguf::Tensors* tensors = nullptr) const;
    /// The part of `bytes` that is the conversation and the work beside it, not the model.
    std::optional<double> context_bytes(const CachePlan& plan, bool cpu, int tokens, int blocks) const;
    /// The figures of another build of the same model: only its weights differ (docs/design/model-pages.md §4), here by so
    /// many MiB on the device and beside it. `tied` is the part of the first that the processor needs no copy of.
    Table moved(double chip, double beside, double tied) const;
};

/// "Vulkan0 16332 835 1575" and "Host 469 0 126". Nothing when no line says what the place asked for takes.
std::optional<Need> parse(const std::string& output, bool cpu);
/// llama-fit-params in the engine's folder, or empty.
std::string tool(const std::string& server);
/// The memory arguments the model would be started with.
std::vector<std::string> arguments(const std::string& tool, const std::string& model, const std::string& devices, const std::string& kv, bool cpu, int tokens);
/// The sizes that say enough about a model, since the others lie on the line between them: the smallest, 128K and the most
/// it holds.
std::vector<int> few_sizes(const MemoryProfile& profile);
/// What is known about a model with this engine and these devices; null when nothing is.
std::shared_ptr<const Table> find(const std::string& model, const std::string& server, const std::string& devices, const fs::path& home = data_home());
/// The key of a model that isn't here: its shape and the build that was asked about. Not the engine's version: the next one
/// says the same but for a few megabytes, and asking again costs a header. No devices: it runs on the processor.
std::string hub_key(const std::string& shape, double bytes, const std::string& devices);
/// What is known under such a key; null when nothing is.
std::shared_ptr<const Table> of(const std::string& key, const fs::path& home = data_home());
/// Figures that have become old are measured again.
void forget(const std::string& key, const fs::path& home = data_home());
/// Measures the sizes that are not known yet, in the order given. A size that failed is not tried again until Mason
/// restarts. True when there are new figures. Not for the main loop.
bool measure(const std::string& model, const std::string& server, const std::string& devices, bool cpu, const std::vector<int>& sizes, const CancelToken& cancel = nullptr,
             const fs::path& home = data_home());
/// The same under a key of the caller's own.
bool measure_as(const std::string& key, const std::string& model, const std::string& server, const std::string& devices, bool cpu, const std::vector<int>& sizes, const CancelToken& cancel = nullptr,
                const fs::path& home = data_home());

}  // namespace mason::needs
