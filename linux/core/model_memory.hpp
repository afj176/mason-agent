// How much memory a local model needs at a given context length, read from the file's own metadata (never its
// tensor data), and how that compares with the memory free right now. The rules are the same on Windows, macOS
// and Linux, so the numbers a person sees match on every computer.
#pragma once
#include <chrono>
#include "models.hpp"
#include <map>

namespace mason {

constexpr double kGiB = 1073741824.0;
/// Where the sizes start: they double from here up to what the model declares (docs/design/models-page.md).
constexpr int kSmallestContext = 2048;
/// A model that declares no context gets sizes up to this; Custom size still takes more.
constexpr int kUndeclaredContext = 32768;

/// What a model needs, per its metadata. When `unknown` is set there is no estimate, only the reason, though
/// `weight_bytes`, `max_context` and `context_declared` may still be known.
struct MemoryProfile {
    double weight_bytes = 0;
    double kv_bytes_per_token = 0;
    double workspace_bytes = 0;
    double workspace_per_token = 0;
    int max_context = 4096;
    bool context_declared = false;
    std::string architecture;
    /// general.parameter_count from the header, or 0 when the file does not say.
    int64_t parameters = 0;
    /// tokenizer.chat_template from the header, or empty.
    std::string chat_template;
    std::string basis;
    std::string unknown;
    /// general.file_type from the GGUF header (llama.cpp's quantisation number), or -1 when the file does not say.
    int file_type = -1;
    int blocks = 0;
    bool experts = false, scoped = false;
    double window_bytes = 0, projector_bytes = 0;
    std::map<int, std::vector<double>> observations;
    std::string evidence(int context) const;
    /// File bytes (all shards) × 8 / general.parameter_count, when both are known.
    std::optional<double> bits_per_weight() const;
    bool estimated() const { return unknown.empty(); }
    /// The largest context the sizes offer: the declared one, else kUndeclaredContext.
    int context_cap() const { return context_declared ? max_context : kUndeclaredContext; }
};

/// The parts of a split GGUF (`-00001-of-00003.gguf`) in order, or just the file itself.
std::vector<fs::path> gguf_parts(const fs::path& file);
/// The size of a GGUF on disk, all parts together.
int64_t gguf_total_bytes(const fs::path& file);
/// Reads a GGUF header (at most 16 MiB of it).
MemoryProfile read_gguf_profile(const fs::path& file);
/// Reads a Transformers folder's config.json and safetensors headers.
MemoryProfile read_transformers_profile(const fs::path& folder);
MemoryProfile read_profile(const LocalModel& model);

/// Free memory where the model would run: the NVIDIA GPU with the most free, else the computer's memory.
struct MemoryReading {
    std::string device;  ///< the GPU's name, or "System memory"
    double free_bytes = 0, total_bytes = 0;
    bool gpu = false;
    bool ambiguous = false;
    /// Beside a graphics card: the system memory that is free, where the part of a model that does not fit goes.
    /// 0 when it was not read.
    double system_free_bytes = 0;
    bool usable() const { return total_bytes > 0 && free_bytes >= 0 && free_bytes <= total_bytes; }
    double free_gib() const { return free_bytes / kGiB; }
    double total_gib() const { return total_bytes / kGiB; }
    /// "RTX 4070 · 8.2 GiB free", "System memory · 12.4 GiB free".
    std::string label() const;
};
MemoryProfile configured(MemoryProfile profile, const CachePlan& plan);
std::string plan_detail(const CachePlan& plan, const MemoryProfile& profile);
fs::path fit_file(const LocalModel& model, const std::string& runtime, const MemoryReading& memory, const CachePlan& plan, bool cpu);
void learn_fit(const fs::path& path, int context, double gib);
void load_fit(MemoryProfile& profile, const fs::path& path);

/// What `nvidia-smi --query-gpu=name,memory.free,memory.total --format=csv,noheader,nounits` printed, as the GPU with the most free.
std::optional<MemoryReading> parse_nvidia_memory(const std::string& output);
/// /proc/meminfo as "System memory": MemAvailable of MemTotal.
std::optional<MemoryReading> parse_meminfo(const std::string& text);
/// Takes a reading now. An empty device and zero sizes when nothing could be read.
MemoryReading read_memory();
/// The last reading when it is at most `max_age` old, else a new one: a model start does not run nvidia-smi again
/// when the picker just did (docs/design/harness-speed.md §9).
MemoryReading recent_memory(std::chrono::seconds max_age);
/// Forgets the last reading: memory was freed or taken (a model stopped or started).
void forget_memory_reading();
/// A GPU's name without the vendor's brand words: "NVIDIA GeForce RTX 4070" → "RTX 4070".
std::string short_device_name(const std::string& name);

enum class Fit { Likely, Tight, TooLarge, Unverified, Waiting };
/// "Likely fits", "Just fits", "Too large for free memory", "Fit unverified", "Waiting for a memory reading".
std::string fit_label(Fit fit);

struct FitAssessment {
    Fit fit = Fit::Waiting;
    /// Too large judged on the weights alone, since context memory is not estimated for this model.
    bool lower_bound = false;
    /// `low_gib` and `high_gib` hold an estimate.
    bool estimated = false;
    int tokens = 0;
    double low_gib = 0, high_gib = 0, weight_gib = 0, free_gib = 0, total_gib = 0, spare_gib = 0;
    std::string label() const { return fit_label(fit); }
};
FitAssessment assess(const MemoryProfile& profile, const MemoryReading& memory, int context);

/// The one rule for the sizes a model offers (docs/design/models-page.md, "Sizes come from the model"): they double
/// from 2K up to the context it declares, and the declared size is always last, whatever it is (200K, 1M, 4M). There
/// is no upper limit. `declared` 0 is a model that declares nothing: sizes up to kUndeclaredContext.
std::vector<int> ladder_steps(int64_t declared);
std::vector<int> ladder_steps(const MemoryProfile& profile);
/// The one rule for a size's label. Below a million: "16K", "128K" (128000 and 131072), "200K". From a million: "1M"
/// (1,048,576 and 1,000,000), "2M", "1.5M". Below a thousand the number itself.
std::string context_label(int tokens);
/// "16384", "16k" and "16K" are 16384; "1m" is 1,048,576; "1.5m" and "200000" work too. Nothing for text that is not
/// a size of at least 512 tokens.
std::optional<int> parse_context_size(const std::string& text);
/// About how much memory a model of these weights needs at a context when its header says too little for an estimate:
/// the weights, a tenth more for buffers, 0.5 GiB of workspace and 64 KiB a token.
double rough_need(double weight_bytes, int tokens);
/// 32768 → "32,768".
std::string group_digits(int64_t value);
/// One decimal: 6.04 → "6.0".
std::string gib_text(double gib);

/// The line under the fit, for the panel. `step` is the context label ("16K").
std::string fit_detail(const FitAssessment& fit, const MemoryProfile& profile, bool cpu);
/// How the estimate is made, shown behind the "?" button and the CLI's ? key.
std::string fit_explanation(const MemoryProfile& profile);

/// The fit of a model at a glance, for the terminal's list: a mark for each size on show and a short note
/// (sizes::summarize_fit).
enum class Tone { Good, Tight, Over, Muted };
Tone tone_of(Fit fit);
struct FitMark {
    std::string symbol;
    Tone tone = Tone::Muted;
};
struct FitSummary {
    std::vector<FitMark> marks;
    std::string note;
};

/// The quantisation named in a file name, such as Q4_K_M, or empty.
std::string quant_in_name(const std::string& name);

/// The quantisation general.file_type names ("Q4_K_M", "IQ1_S"), or empty for a number Mason does not know.
std::string file_type_name(int type);
/// "IQ1_S · 1.6 bits/weight": the header's quantisation (else the one in the file name) and bits per weight, when known.
std::string precision_label(const MemoryProfile& profile, const std::string& file_name);
/// Below this many bits per weight a file gets the low-precision line. A property of the file, not the model family.
constexpr double kLowPrecisionBits = 3.0;
inline constexpr const char* kLowPrecision = "Very low precision: coding tool calls are often unreliable.";
/// The weight types of models trained as ternary (-1/0/+1): about 1.6–2.5 bits per weight lose nothing for them.
/// PTQ1_0 and PQ2_0 are PrismML's (Ternary Bonsai 2.5, Thor-T); PQ2_0 has no upstream number and shows only in file names.
inline constexpr const char* kTernaryTypes[] = {"TQ1_0", "TQ2_0", "TQ1_S", "PTQ1_0", "PQ2_0"};
/// Whether a quantisation name ("TQ1_S") is one of kTernaryTypes.
bool is_ternary(const std::string& type);
/// kLowPrecision below 3.0 bits per weight, else empty. Never for a ternary weight type: the header's file type, else
/// the quantisation in `file_name` when the header names none.
std::string precision_warning(const MemoryProfile& profile, const std::string& file_name = "");

}  // namespace mason
