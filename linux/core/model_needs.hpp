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
};

/// "Vulkan0 16332 835 1575" and "Host 469 0 126". Nothing when no line says what the place asked for takes.
std::optional<Need> parse(const std::string& output, bool cpu);
/// llama-fit-params in the engine's folder, or empty.
std::string tool(const std::string& server);
/// The memory arguments the model would be started with.
std::vector<std::string> arguments(const std::string& tool, const std::string& model, const std::string& devices, const std::string& kv, bool cpu, int tokens);
/// What is known about a model with this engine and these devices; null when nothing is.
std::shared_ptr<const Table> find(const std::string& model, const std::string& server, const std::string& devices, const fs::path& home = data_home());
/// Measures the sizes that are not known yet, in the order given. A size that failed is not tried again until Mason
/// restarts. True when there are new figures. Not for the main loop.
bool measure(const std::string& model, const std::string& server, const std::string& devices, bool cpu, const std::vector<int>& sizes, const CancelToken& cancel = nullptr,
             const fs::path& home = data_home());

}  // namespace mason::needs
