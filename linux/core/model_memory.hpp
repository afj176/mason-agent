// How much memory a local model needs at a given context length, read from the file's own metadata (never its
// tensor data), and how that compares with the memory free right now. The rules are the same on Windows, macOS
// and Linux, so the numbers a person sees match on every computer.
#pragma once
#include <chrono>
#include "engine_options.hpp"
#include "gguf_file.hpp"
#include "models.hpp"
#include <map>
#include <memory>

namespace mason {

namespace needs { struct Table; }

constexpr double kGiB = 1073741824.0;
/// Where the sizes start: they double from here up to what the model declares (docs/design/models-page.md).
constexpr int kSmallestContext = 2048;
/// A model that declares no context gets sizes up to this; Custom size still takes more.
constexpr int kUndeclaredContext = 32768;

/// The layers a model has to guess its own next tokens (docs/design/faster-replies.md §2): how many, and what they weigh,
/// what they add to each token of context, and the model's embedding length, which their working memory follows.
struct Prediction {
    int layers = 0;
    double weight_bytes = 0, kv_bytes_per_token = 0, hidden = 0;
};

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
    /// Every chat template in the header, one after another: tokenizer.chat_template and the named ones
    /// (tokenizer.chat_template.tool_use). What any of them can do, the model can. Empty when there is none.
    std::string chat_template;
    /// What a companion file (mmproj) reads: clip.has_vision_encoder and clip.has_audio_encoder. Nothing when it doesn't say.
    std::optional<bool> sees_images, hears_audio;
    /// The header can't be read at all, not even the architecture: silence about something means nothing.
    bool unreadable = false;
    std::string basis;
    std::string unknown;
    /// general.file_type from the GGUF header (llama.cpp's quantisation number), or -1 when the file does not say.
    int file_type = -1;
    int blocks = 0;
    bool experts = false, scoped = false;
    double window_bytes = 0, projector_bytes = 0;
    /// The file's own list of tensors, every part together. Without it the weights are taken from the file's size.
    std::optional<gguf::Tensors> tensors;
    /// The file's own prediction layers, which `tensors` leaves out of its layers; nothing when it has none.
    std::optional<Prediction> prediction;
    /// What they add where the model runs, when the plan uses them: their weights, working memory and, beside a figure of
    /// the engine's, their context, which the estimate from the header already counts.
    double prediction_bytes(int tokens, bool context) const;
    /// How many numbers the model has and the bits for each in its layers, from that list; 0 when it doesn't say.
    double numbers = 0, layer_bits = 0;
    /// docs/design/repeating-replies.md §2: a model this small, with this few bits, no longer follows instructions. A large
    /// one with as few still does.
    static constexpr double kSmallNumbers = 10e9, kFewBits = 3;
    bool squeezed_too_far() const { return numbers > 0 && numbers < kSmallNumbers && layer_bits > 0 && layer_bits < kFewBits; }
    /// False for a model that runs some of its layers several times: split between the chip and system memory, the
    /// engine's working memory is larger than the model.
    bool splits = true;
    /// What the author recommends for generating (docs/design/model-fit.md, section 8).
    gguf::Sampling sampling;
    std::map<int, std::vector<double>> observations;
    /// What llama.cpp itself says the model needs (model_needs), and the setup this profile stands for.
    std::shared_ptr<const needs::Table> exact;
    CachePlan plan{};
    bool on_processor = false;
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
/// What a GGUF file's header says it needs. What was read before a value that can't be read still counts.
MemoryProfile read_gguf_profile(const fs::path& file);
/// The same from a header alone, such as one read on Hugging Face. Its tensors are not filled in: they come from every
/// part of a file. A null header is one that can't be read.
MemoryProfile header_profile(const gguf::Header* header, double weight_bytes);
/// Gives a profile the tensors of all of its parts.
void add_tensors(MemoryProfile& profile, std::optional<gguf::Tensors> tensors);
/// Reads a Transformers folder's config.json and safetensors headers.
MemoryProfile read_transformers_profile(const fs::path& folder);
MemoryProfile read_profile(const LocalModel& model);

/// The one reading of where a model would run and what is free there (docs/design/model-fit.md, sections 1 and 2): the
/// graphics chip the engine would use, else the computer's memory.
struct MemoryReading {
    std::string device;  ///< the GPU's name, or "System memory"
    double free_bytes = 0, total_bytes = 0;
    bool gpu = false;
    bool ambiguous = false;
    /// Beside a graphics card: the system memory that is free, where the part of a model that does not fit goes.
    /// 0 when it was not read.
    double system_free_bytes = 0;
    /// The chip shares the computer's memory: `free_bytes` and `system_free_bytes` are the same memory, never added.
    bool shared = false;
    double system_total_bytes = 0;
    /// Memory set aside for a shared chip in the BIOS, which is not part of the system's own total, and what is free of it.
    double aside_total_bytes = 0, aside_free_bytes = 0;
    /// Free memory left alone on cards used together. No other app uses it.
    double kept_bytes = 0;
    /// The engine's name for it, as --device takes it ("Vulkan0", "CUDA0,CUDA1"). Empty for system memory, and when
    /// the engine could not be asked.
    std::string devices = {};
    /// What stands between the engine and the graphics chip.
    enum class Engine {
        Ready,      ///< nothing: it was asked and uses what is here, or there is no chip to use
        Unasked,    ///< there is no engine, or it did not answer, with or without a chip here: checked when a model loads
        NoBackend,  ///< the build can't use graphics chips
        NoDevice,   ///< it can, and sees none
        NoDriver,   ///< the system has no Vulkan loader
    } engine = Engine::Ready;
    /// Every chip the engine can use, when it was asked.
    std::vector<MemoryReading> cards = {};
    /// The chip the system lists that the engine can't use.
    std::shared_ptr<const MemoryReading> chip = {};
    /// Where Transformers models run (PyTorch): an NVIDIA chip, or system memory. Null when it is no different.
    std::shared_ptr<const MemoryReading> python = {};
    /// What the prompts a model's server keeps may take of the computer's memory (saved_prompts.hpp). It is free for a
    /// model; the size Mason suggests leaves it when it can.
    double prompt_bytes = 0;
    /// What the engine can be told at a start.
    EngineOptions options = {};
    /// System memory as a reading: where a model on the processor runs.
    MemoryReading processor() const;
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
/// Takes a reading now: the engine Mason would use is asked which devices it has, the system says the rest. An empty
/// device and zero sizes when nothing could be read. It can take seconds, so never on the app's main loop.
MemoryReading read_memory();
/// The last reading when it is at most `max_age` old, else a new one: a model start does not run nvidia-smi again
/// when the picker just did (docs/design/harness-speed.md §9).
MemoryReading recent_memory(std::chrono::seconds max_age);
/// The reading the pages show. One that moved by less than a quarter of a gigabyte on every device (half for system memory)
/// since the one in view says the same, so nothing on them blinks (docs/design/model-pages.md §2).
MemoryReading steady(const std::optional<MemoryReading>& shown, MemoryReading now);
/// Whether a new reading says the same as the one in view.
bool still(const MemoryReading& shown, const MemoryReading& now);
/// Forgets the last reading: memory was freed or taken (a model stopped or started).
void forget_memory_reading();
/// A graphics chip's name without the brand words: "NVIDIA GeForce RTX 5090 Laptop GPU" → "RTX 5090 Laptop",
/// "AMD Radeon(TM) 8065S Graphics" → "Radeon 8065S", "AMD Radeon Graphics" → "Radeon Graphics".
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
/// The weights where a model would run: without the tables llama.cpp keeps in system memory on a card with its own
/// memory, with them on a shared chip and on the processor.
double weights_at(const MemoryProfile& profile, const MemoryReading& memory);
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

/// "6.1–7.4", or one number when it is known exactly.
std::string gib_range(const FitAssessment& fit);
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
/// What a model that was squeezed too far says, whatever its context (docs/design/repeating-replies.md §2).
inline constexpr const char* kSqueezedTooFar = "Squeezed too far to follow instructions. Try a 4-bit size.";

}  // namespace mason
