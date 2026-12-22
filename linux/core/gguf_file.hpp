// The one GGUF reader (docs/design/model-fit.md, section 6): the whole header, with the list of tensors that follows
// the metadata, and never tensor data. A file is read once for each version of it (path, size and time) and every screen
// takes its facts from that reading. A file on Hugging Face goes through the same reader, from its first bytes.
#pragma once
#include <map>
#include <memory>
#include <optional>
#include <set>
#include <string>
#include <vector>

#include "util.hpp"

namespace mason::gguf {

/// Tokenizer lists alone can take tens of megabytes (NemoChonk's header is 19 MB): the bound only stops a broken file.
constexpr int64_t kHeaderLimit = 256LL * 1024 * 1024;

/// Metadata that breaks the format's rules or Mason's bounds.
struct Invalid {};
/// The header goes on past the bytes that were given so far.
struct NeedMore {};

struct Value {
    enum class Kind { Number, Text, Flag, Numbers } kind = Kind::Text;
    double number = 0;
    std::string text;
    /// A kept array of numbers, such as a per-layer head count (0 for a layer that keeps no cache).
    std::vector<double> numbers;
};

/// A model's tensors by where llama.cpp puts them: the tables that always stay in system memory, the layers, and
/// everything that goes with the output.
struct Tensors {
    double host = 0;       ///< token_embd, per_layer_token_embd, position_embd and token_types
    double embedding = 0;  ///< token_embd alone
    double rest = 0;       ///< the output, and what belongs to no layer
    bool has_output = false;
    /// The list has another number of layers than the model says: each counts the same then.
    bool even = false;
    std::vector<double> layers;
    int64_t needed_bytes = 0;  ///< where the last tensor of this one file ends: a shorter file was cut off
    /// The bytes on the graphics chip. `-ngl N` puts the output and the last N-1 of the model's `blocks` layers there;
    /// -1 is all of them. A file with no output table of its own has a copy of token_embd there.
    double chip(int gpu_layers = -1, int blocks = 0) const;
    /// Everything, as it is on the processor.
    double all() const;
    /// The same model in a build of another size. The tables in system memory don't grow with a larger build, so the
    /// difference is in everything else.
    Tensors resized(double from, double to) const;
};

/// The settings the author recommends (general.sampling.*).
struct Sampling {
    std::optional<double> temperature, top_p, top_k, min_p, repeat_penalty;
};

struct Header {
    /// The metadata Mason uses, by key.
    std::map<std::string, Value> values;
    /// The list of tensors; nothing when it can't be read.
    std::optional<Tensors> tensors;
    /// The file ends inside its header.
    bool cut_off = false;
    Sampling sampling() const;
};

/// Where a header's bytes come from. `length` is how long the whole file is, however much of it is here.
class Source {
public:
    virtual ~Source() = default;
    virtual int64_t length() const = 0;
    /// Up to `bytes` from `at`, and how many came. It throws NeedMore for a place that is not here yet.
    virtual size_t read(int64_t at, char* into, size_t bytes) = 0;
};
/// The first bytes of a file, for a header that is being downloaded.
class FirstBytes : public Source {
public:
    FirstBytes(const std::string& held, int64_t length) : held_(held), length_(length) {}
    int64_t length() const override { return length_; }
    size_t read(int64_t at, char* into, size_t bytes) override;

private:
    const std::string& held_;
    int64_t length_;
};

/// Reads a header. What was found before something that can't be read still counts; Invalid when that is not even the
/// architecture.
Header read(Source& source);
/// A file's header, read once for each version of the file; null when it isn't one Mason can read.
std::shared_ptr<const Header> read(const fs::path& file);
/// The headers that were read of these files, to keep for the next start; `recall` puts them back. A file whose size or
/// time has changed is read again.
json remembered(const std::set<std::string>& files);
void recall(const json& kept);

/// The tensors of the parts of one model together; nothing when one of them is not known, or there are no layers.
std::optional<Tensors> sum(const std::vector<std::optional<Tensors>>& parts);
/// The tensors of a model on this computer, from every part of it.
std::optional<Tensors> all_tensors(const fs::path& file);
/// What a file that was cut off says instead of what it can do; empty when it is whole, or when nothing tells.
std::string incomplete(const fs::path& file);

}  // namespace mason::gguf
