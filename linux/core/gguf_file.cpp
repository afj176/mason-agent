#include "gguf_file.hpp"

#include <fcntl.h>
#include <unistd.h>

#include <algorithm>
#include <cerrno>
#include <cmath>
#include <cstring>
#include <mutex>
#include <numeric>

#include "model_memory.hpp"

namespace mason::gguf {

namespace {

constexpr uint64_t kArrayLimit = 16'777'216;
constexpr uint64_t kTemplateLimit = 1024 * 1024;
constexpr uint64_t kTensorLimit = 200'000;
/// The most that is kept of one header, however many keys it has: numbers in arrays, and bytes of text.
constexpr uint64_t kNumbersKept = 1'000'000, kTextKept = 8 * 1024 * 1024;
/// Past this no size is real, and the sums below stay exact.
constexpr double kLargest = 1e15;

/// The file is shorter than its header says.
struct CutOff {};

class FileSource : public Source {
public:
    explicit FileSource(const fs::path& file) : length_(static_cast<int64_t>(fs::file_size(file))), in_(::open(file.c_str(), O_RDONLY | O_CLOEXEC)) {
        if (in_ < 0) throw Error("The file could not be opened.");
    }
    ~FileSource() override { ::close(in_); }
    FileSource(const FileSource&) = delete;
    FileSource& operator=(const FileSource&) = delete;
    int64_t length() const override { return length_; }
    size_t read(int64_t at, char* into, size_t bytes) override {
        ssize_t count = 0;
        do count = ::pread(in_, into, bytes, static_cast<off_t>(at));
        while (count < 0 && errno == EINTR);
        // A disk or a share that didn't answer says nothing about the file.
        if (count < 0) throw Error("The file could not be read.");
        return static_cast<size_t>(count);
    }

private:
    int64_t length_;
    int in_;
};

/// Reads values one after another through one buffer. A value that is skipped only moves on in it: a tokenizer's half a
/// million merges take no seek each.
class Reader {
public:
    explicit Reader(Source& source) : source_(source), length_(source.length()), buffer_(1 << 20) {}
    template <typename T>
    T get() {
        T value{};
        read(reinterpret_cast<char*>(&value), sizeof value);
        return value;
    }
    int64_t position() const { return start_ + static_cast<int64_t>(at_); }
    int64_t length() const { return length_; }
    void bound() const {
        if (position() > length_) throw CutOff{};
        if (position() > kHeaderLimit) throw Invalid{};
    }
    std::string text(bool keep, uint64_t limit = 1024) {
        const uint64_t size = get<uint64_t>();
        if (!keep || size > limit) {
            skip(size);
            return "";
        }
        check(size);
        std::string out(static_cast<size_t>(size), '\0');
        read(out.data(), out.size());
        bound();
        return out;
    }
    void skip(uint64_t bytes) {
        check(bytes);
        if (bytes <= held_ - at_) {
            at_ += static_cast<size_t>(bytes);
        } else {
            start_ = position() + static_cast<int64_t>(bytes);
            at_ = held_ = 0;
        }
    }
    /// One value of the given type. A kept array of up to 4096 numbers comes back as Numbers; other arrays are skipped
    /// and come back as the text "unsupported array".
    Value value(uint32_t type, bool keep, uint64_t limit = 1024) {
        bound();
        Value out;
        if (type == 8) {
            out.text = text(keep, std::min(limit, text_left_));
            text_left_ -= out.text.size();
            return out;
        }
        if (type == 9) {
            const uint32_t element = get<uint32_t>();
            const uint64_t length = get<uint64_t>();
            if (element == 9 || element > 12 || length > kArrayLimit) throw Invalid{};
            if (keep && element != 8 && length <= 4096 && length <= numbers_left_) {
                numbers_left_ -= length;
                out.kind = Value::Kind::Numbers;
                for (uint64_t i = 0; i < length; i++) out.numbers.push_back(value(element, true).number);
                return out;
            }
            if (element == 8) {
                for (uint64_t i = 0; i < length; i++) skip(get<uint64_t>());
            } else {
                static constexpr uint64_t widths[] = {1, 1, 2, 2, 4, 4, 4, 1, 0, 0, 8, 8, 8};
                skip(length * widths[element]);
            }
            out.text = "unsupported array";
            return out;
        }
        out.kind = Value::Kind::Number;
        switch (type) {
            case 0: out.number = get<uint8_t>(); break;
            case 1: out.number = get<int8_t>(); break;
            case 2: out.number = get<uint16_t>(); break;
            case 3: out.number = get<int16_t>(); break;
            case 4: out.number = get<uint32_t>(); break;
            case 5: out.number = get<int32_t>(); break;
            case 6: out.number = get<float>(); break;
            case 7: out.kind = Value::Kind::Flag; out.number = get<uint8_t>(); break;
            case 10: out.number = static_cast<double>(get<uint64_t>()); break;
            case 11: out.number = static_cast<double>(get<int64_t>()); break;
            case 12: out.number = get<double>(); break;
            default: throw Invalid{};
        }
        bound();
        return out;
    }

private:
    void check(uint64_t bytes) const {
        if (bytes > static_cast<uint64_t>(kHeaderLimit)) throw Invalid{};
        if (static_cast<int64_t>(bytes) > length_ - position()) throw CutOff{};
        if (position() + static_cast<int64_t>(bytes) > kHeaderLimit) throw Invalid{};
    }
    void read(char* into, size_t bytes) {
        while (bytes > 0) {
            if (at_ == held_) {
                start_ += static_cast<int64_t>(held_);
                at_ = held_ = 0;
                if (start_ >= length_) throw CutOff{};
                if (start_ >= kHeaderLimit) throw Invalid{};
                held_ = source_.read(start_, buffer_.data(), buffer_.size());
                if (held_ == 0) throw CutOff{};
            }
            const size_t part = std::min(bytes, held_ - at_);
            std::memcpy(into, buffer_.data() + at_, part);
            at_ += part;
            into += part;
            bytes -= part;
        }
    }
    Source& source_;
    int64_t length_;
    std::vector<char> buffer_;
    /// Where the buffer starts in the file, how much of it is filled, and how far it has been read.
    int64_t start_ = 0;
    size_t held_ = 0, at_ = 0;
    uint64_t numbers_left_ = kNumbersKept, text_left_ = kTextKept;
};

bool kept_key(const std::string& key) {
    if (starts_with(key, "tokenizer.")) return false;
    return key == "general.architecture" || key == "general.parameter_count" || key == "general.file_type" || key == "general.alignment" || starts_with(key, "general.sampling.") || starts_with(key, "split.") ||
           ends_with(key, ".block_count") || ends_with(key, ".embedding_length") || key.find(".attention.head_count") != std::string::npos ||
           ends_with(key, ".attention.key_length") || ends_with(key, ".attention.value_length") || ends_with(key, ".context_length") || key.find(".ssm.") != std::string::npos ||
           key.find(".attention.sliding_window") != std::string::npos || ends_with(key, "_length_swa") || key.find(".loop.") != std::string::npos ||
           ends_with(key, ".expert_count") || ends_with(key, ".attention.shared_kv_layers") || ends_with(key, ".full_attention_interval") || ends_with(key, ".nextn_predict_layers") || ends_with(key, ".attention.recurrent_layers") ||
           key == "clip.has_vision_encoder" || key == "clip.has_audio_encoder";
}

/// ggml's types: how many values are in a block, and its bytes. Only the last tensor of a file needs them.
std::optional<std::pair<double, double>> block_of(uint32_t type) {
    static const std::map<uint32_t, std::pair<double, double>> blocks = {
        {0, {1, 4}},      {1, {1, 2}},      {2, {32, 18}},    {3, {32, 20}},    {6, {32, 22}},    {7, {32, 24}},   {8, {32, 34}},   {9, {32, 36}},   {10, {256, 84}},
        {11, {256, 110}}, {12, {256, 144}}, {13, {256, 176}}, {14, {256, 210}}, {15, {256, 292}}, {16, {256, 66}}, {17, {256, 74}}, {18, {256, 98}}, {19, {256, 50}},
        {20, {32, 18}},   {21, {256, 110}}, {22, {256, 82}},  {23, {256, 136}}, {24, {1, 1}},     {25, {1, 2}},    {26, {1, 4}},    {27, {1, 8}},    {28, {1, 8}},
        {29, {256, 56}},  {30, {1, 2}},     {34, {256, 54}},  {35, {256, 66}},  {39, {32, 17}},   {40, {64, 36}},  {41, {128, 18}}, {42, {64, 18}},  {43, {1, 1}},
    };
    const auto found = blocks.find(type);
    return found == blocks.end() ? std::nullopt : std::optional(found->second);
}

/// A type weights are squeezed to. In a ternary or one-bit type a model is stored the way it was trained, and a type that
/// isn't known says nothing.
bool squeezes(uint32_t type) { return type != 34 && type != 35 && type != 41 && type != 42 && block_of(type); }

/// The layer a tensor belongs to ("blk.12.ffn_up.weight" is layer 12), or -1.
int layer_of(const std::string& name) {
    if (!starts_with(name, "blk.")) return -1;
    size_t end = 4;
    while (end < name.size() && end < 8 && name[end] >= '0' && name[end] <= '9') end++;
    if (end == 4 || end >= name.size() || name[end] != '.') return -1;
    const int layer = std::stoi(name.substr(4, end - 4));
    return layer < 1000 ? layer : -1;
}

/// The tensors --n-cpu-moe leaves out: "blk.12.ffn_up_exps.weight", but not the experts all tokens share ("_shexp") nor
/// what chooses between them ("ffn_gate_inp").
bool is_expert(const std::string& name) {
    const std::string own = name.substr(name.find('.', 4) + 1);
    for (const char* part : {"ffn_up", "ffn_down", "ffn_gate", "ffn_gate_up"}) {
        for (const char* kind : {"_exps", "_chexps"}) {
            if (starts_with(own, std::string(part) + kind)) return true;
        }
    }
    return false;
}

}  // namespace

std::optional<Tensors> add_up(const std::vector<Listed>& list, int64_t data, int64_t length) {
    Tensors out;
    for (size_t i = 0; i < list.size(); i++) {
        const Listed& tensor = list[i];
        const double offset = static_cast<double>(tensor.offset);
        double bytes = 0;
        if (offset > kLargest) return std::nullopt;
        if (i + 1 < list.size()) {
            if (list[i + 1].offset < tensor.offset) return std::nullopt;
            bytes = static_cast<double>(list[i + 1].offset - tensor.offset);
        } else {
            const auto block = block_of(tensor.type);
            // A format Mason doesn't know is only checked by where it starts, never called cut off by mistake.
            bytes = block ? tensor.elements / block->first * block->second : std::max(0.0, static_cast<double>(length - data) - offset);
            if (!(bytes <= kLargest)) return std::nullopt;
            out.needed_bytes = data + static_cast<int64_t>(tensor.offset) + (block ? static_cast<int64_t>(bytes) : 1);
        }
        out.numbers += tensor.elements;
        if (tensor.name == "token_embd.weight" || tensor.name == "per_layer_token_embd.weight" || tensor.name == "position_embd.weight" || tensor.name == "token_types.weight") {
            out.host += bytes;
            if (tensor.name == "token_embd.weight") out.embedding = bytes;
        } else if (const int layer = layer_of(tensor.name); layer >= 0) {
            if (out.layers.size() <= static_cast<size_t>(layer)) out.layers.resize(static_cast<size_t>(layer) + 1);
            out.layers[static_cast<size_t>(layer)] += bytes;
            out.experts.resize(out.layers.size());
            if (is_expert(tensor.name)) out.experts[static_cast<size_t>(layer)] += bytes;
            out.predicts = out.predicts || tensor.name.find(".nextn.") != std::string::npos;
            if (squeezes(tensor.type)) {
                out.squeezed_numbers += tensor.elements;
                out.squeezed_bytes += bytes;
            }
        } else {
            out.has_output = out.has_output || tensor.name == "output.weight";
            out.rest += bytes;
        }
    }
    return out;
}

namespace {
/// "12.3 of 17.6 GB is here."
std::string size_text(double bytes) { return gib_text(bytes / kGiB); }

}  // namespace

double Tensors::chip(int gpu_layers, int blocks, int experts_out) const {
    double output = rest + (has_output ? 0 : embedding);
    // The layers that only predict are no part of `layers`, so neither are their experts.
    for (size_t i = 0; i < std::min(experts.size(), layers.size()) && static_cast<int>(i) < experts_out; i++) output -= std::min(experts[i], layers[i]);
    if (gpu_layers == 0) return 0;
    const int count = blocks > 0 ? blocks : static_cast<int>(layers.size());
    if (even) return std::accumulate(layers.begin(), layers.end(), output) * (gpu_layers < 0 || count <= 0 ? 1 : std::min(1.0, static_cast<double>(gpu_layers) / count));
    const int first = gpu_layers < 0 ? 0 : std::clamp(count + 1 - gpu_layers, 0, static_cast<int>(layers.size()));
    return std::accumulate(layers.begin() + first, layers.end(), output);
}

double Tensors::all() const { return std::accumulate(layers.begin(), layers.end(), host + rest); }

Tensors Tensors::resized(double from, double to) const {
    Tensors out = *this;
    if (from <= host) return out;
    out.host *= std::min(1.0, to / from);
    const double by = std::max(0.0, to - out.host) / (from - host);
    out.embedding *= by;
    out.rest *= by;
    for (double& layer : out.layers) layer *= by;
    for (double& layer : out.experts) layer *= by;
    out.squeezed_bytes *= by;
    return out;
}

Sampling Header::sampling() const {
    const auto number = [&](const char* key) -> std::optional<double> {
        const auto found = values.find(std::string("general.sampling.") + key);
        return found != values.end() && found->second.kind == Value::Kind::Number && std::isfinite(found->second.number) ? std::optional(found->second.number) : std::nullopt;
    };
    return {number("temp"), number("top_p"), number("top_k"), number("min_p"), number("penalty_repeat")};
}

size_t FirstBytes::read(int64_t at, char* into, size_t bytes) {
    if (at >= static_cast<int64_t>(held_.size())) throw NeedMore{};
    const size_t part = std::min(bytes, held_.size() - static_cast<size_t>(at));
    std::memcpy(into, held_.data() + at, part);
    return part;
}

Header read(Source& source) {
    Header header;
    Reader reader(source);
    const auto known = [&] { return header.values.count("general.architecture") || header.values.count("split.no"); };
    bool whole = false, started = false;
    try {
        if (reader.get<uint32_t>() != 0x46554747) throw Invalid{};
        const uint32_t version = reader.get<uint32_t>();
        if (version != 2 && version != 3) throw Invalid{};
        started = true;
        const uint64_t tensors = reader.get<uint64_t>(), count = reader.get<uint64_t>();
        if (tensors > kTensorLimit || count > 100'000) throw Invalid{};
        for (uint64_t i = 0; i < count; i++) {
            const std::string key = reader.text(true);
            const uint32_t type = reader.get<uint32_t>();
            // The chat templates say whether the model takes tools: each is read whole up to 1 MiB.
            const bool chat = key == "tokenizer.chat_template" || starts_with(key, "tokenizer.chat_template.");
            const bool keep = chat || kept_key(key);
            Value value = reader.value(type, keep, chat ? kTemplateLimit : 1024);
            if (keep) header.values[key] = std::move(value);
        }
        whole = true;
        const int64_t start = reader.position();
        std::vector<Listed> list(static_cast<size_t>(tensors));
        for (Listed& tensor : list) {
            tensor.name = reader.text(true);
            const uint32_t dimensions = reader.get<uint32_t>();
            if (dimensions > 8) throw Invalid{};
            for (uint32_t i = 0; i < dimensions; i++) tensor.elements *= static_cast<double>(reader.get<uint64_t>());
            tensor.type = reader.get<uint32_t>();
            tensor.offset = reader.get<uint64_t>();
        }
        reader.bound();
        const auto given = header.values.find("general.alignment");
        const int64_t alignment = given != header.values.end() && given->second.kind == Value::Kind::Number && given->second.number >= 1 && given->second.number <= 1 << 30 ? static_cast<int64_t>(given->second.number) : 32;
        header.tensors = add_up(list, (reader.position() + alignment - 1) / alignment * alignment, reader.length());
        if (header.tensors) header.place = Place{start, reader.position(), list.empty() ? "" : list.front().name, alignment};
    } catch (const CutOff&) {
        if (!started) throw Invalid{};
        header.cut_off = true;
    } catch (const Invalid&) {
        // Something later in the header that can't be read does not take back the architecture, context and layers
        // already found. Only a file whose architecture can't be read is unreadable.
        if (!whole && !known()) throw;
    }
    return header;
}

namespace {
/// Where a tensor ends in the file; nothing for a type that isn't known.
std::optional<int64_t> end_of(const Listed& tensor, int64_t data) {
    const auto block = block_of(tensor.type);
    const double bytes = block ? tensor.elements / block->first * block->second : 0;
    if (!block || static_cast<double>(tensor.offset) > kLargest || !(bytes <= kLargest)) return std::nullopt;
    return data + static_cast<int64_t>(tensor.offset) + static_cast<int64_t>(bytes);
}
}  // namespace

std::optional<Tensors> list_in(const std::string& part, int64_t at, const Place& like, int64_t length) {
    if (like.first.empty() || like.alignment <= 0) return std::nullopt;
    std::string mark(8, '\0');
    const uint64_t named = like.first.size();
    std::memcpy(mark.data(), &named, sizeof named);
    mark += like.first;
    for (size_t found = part.find(mark); found != std::string::npos; found = part.find(mark, found + 1)) {
        size_t here = found;
        const auto room = [&](uint64_t bytes) { return bytes <= part.size() - here; };
        const auto number = [&](auto value) {
            std::memcpy(&value, part.data() + here, sizeof value);
            here += sizeof value;
            return value;
        };
        std::vector<Listed> list;
        while (list.size() < kTensorLimit && room(8)) {
            const uint64_t size = number(uint64_t{0});
            if (size == 0 || size > 256 || !room(size + 4)) break;
            Listed tensor;
            tensor.name = part.substr(here, static_cast<size_t>(size));
            here += static_cast<size_t>(size);
            const uint32_t dimensions = number(uint32_t{0});
            if (dimensions > 8 || !room(dimensions * 8ULL + 12)) break;
            for (uint32_t i = 0; i < dimensions; i++) tensor.elements *= static_cast<double>(number(uint64_t{0}));
            tensor.type = number(uint32_t{0});
            tensor.offset = number(uint64_t{0});
            list.push_back(std::move(tensor));
            // Only the last tensor ends with the file, so the count, which stands at the file's start, isn't needed.
            const int64_t data = (at + static_cast<int64_t>(here) + like.alignment - 1) / like.alignment * like.alignment;
            if (const auto end = end_of(list.back(), data); end && *end <= length && length - *end < like.alignment) return list.front().offset == 0 ? add_up(list, data, length) : std::nullopt;
        }
    }
    return std::nullopt;
}

namespace {
/// By the file's path: its size and time, and what its header said.
struct Headers {
    std::mutex lock;
    std::map<std::string, std::pair<std::string, std::shared_ptr<const Header>>> kept;
};
Headers& headers() {
    static Headers all;
    return all;
}
}  // namespace

json remembered(const std::set<std::string>& files) {
    json saved = json::object();
    auto& [lock, kept] = headers();
    std::lock_guard<std::mutex> guard(lock);
    for (const auto& [path, entry] : kept) {
        if (!files.count(path)) continue;
        json one = {{"version", entry.first}};
        if (const Header* header = entry.second.get()) {
            json values = json::object();
            for (const auto& [key, value] : header->values) values[key] = {{"kind", static_cast<int>(value.kind)}, {"number", value.number}, {"text", value.text}, {"numbers", value.numbers}};
            one["values"] = std::move(values);
            one["cutOff"] = header->cut_off;
            if (const auto& own = header->tensors) {
                one["tensors"] = {{"host", own->host}, {"embedding", own->embedding}, {"rest", own->rest}, {"hasOutput", own->has_output}, {"even", own->even}, {"layers", own->layers}, {"needed", own->needed_bytes},
                                  {"count", own->numbers}, {"squeezed", own->squeezed_numbers}, {"squeezedBytes", own->squeezed_bytes}, {"experts", own->experts}, {"predicts", own->predicts}};
            }
        }
        saved[path] = std::move(one);
    }
    return saved;
}

void recall(const json& kept) {
    std::map<std::string, std::pair<std::string, std::shared_ptr<const Header>>> read;
    for (const auto& [path, one] : kept.items()) {
        // One kept before its experts were counted is read again.
        if (one.contains("tensors") && !one["tensors"].contains("experts")) continue;
        std::shared_ptr<Header> header;
        if (one.contains("values")) {
            header = std::make_shared<Header>();
            header->cut_off = one.at("cutOff").get<bool>();
            for (const auto& [key, value] : one.at("values").items()) {
                const int kind = value.at("kind").get<int>();
                if (kind < 0 || kind > static_cast<int>(Value::Kind::Numbers)) throw Invalid{};
                // A number that isn't one is saved as null.
                header->values[key] = {static_cast<Value::Kind>(kind), value.at("number").is_number() ? value["number"].get<double>() : 0, value.at("text").get<std::string>(), value.at("numbers").get<std::vector<double>>()};
            }
            if (one.contains("tensors")) {
                const json& own = one["tensors"];
                header->tensors = Tensors{own.at("host").get<double>(), own.at("embedding").get<double>(), own.at("rest").get<double>(), own.at("hasOutput").get<bool>(), own.at("even").get<bool>(),
                                          own.at("layers").get<std::vector<double>>(), own.at("needed").get<int64_t>(),
                                          own.at("count").get<double>(), own.at("squeezed").get<double>(), own.at("squeezedBytes").get<double>(),
                                          own.at("experts").get<std::vector<double>>(), own.at("predicts").get<bool>()};
            }
        }
        read[path] = {one.at("version").get<std::string>(), std::move(header)};
    }
    auto& [lock, all] = headers();
    std::lock_guard<std::mutex> guard(lock);
    all.merge(read);
}

std::shared_ptr<const Header> read(const fs::path& file) {
    auto& [lock, kept] = headers();
    std::error_code failure;
    const auto size = fs::file_size(file, failure);
    if (failure) return nullptr;
    const auto changed = fs::last_write_time(file, failure);
    const std::string version = std::to_string(size) + "|" + std::to_string(failure ? 0 : changed.time_since_epoch().count());
    {
        std::lock_guard<std::mutex> guard(lock);
        if (const auto found = kept.find(file.string()); found != kept.end() && found->second.first == version) return found->second.second;
    }
    std::shared_ptr<const Header> header;
    try {
        FileSource source(file);
        header = std::make_shared<const Header>(read(source));
    } catch (const Invalid&) {
    } catch (const std::exception&) {
        return nullptr;  // not kept: it is tried again the next time
    }
    std::lock_guard<std::mutex> guard(lock);
    if (kept.size() > 512) kept.clear();
    kept[file.string()] = {version, header};
    return header;
}

std::optional<Tensors> sum(const std::vector<std::optional<Tensors>>& parts) {
    Tensors all;
    for (const std::optional<Tensors>& part : parts) {
        if (!part) return std::nullopt;
        all.host += part->host;
        all.embedding += part->embedding;
        all.rest += part->rest;
        all.has_output = all.has_output || part->has_output;
        all.numbers += part->numbers;
        all.squeezed_numbers += part->squeezed_numbers;
        all.squeezed_bytes += part->squeezed_bytes;
        if (all.layers.size() < part->layers.size()) all.layers.resize(part->layers.size());
        for (size_t i = 0; i < part->layers.size(); i++) all.layers[i] += part->layers[i];
        if (all.experts.size() < part->experts.size()) all.experts.resize(part->experts.size());
        for (size_t i = 0; i < part->experts.size(); i++) all.experts[i] += part->experts[i];
        all.predicts = all.predicts || part->predicts;
    }
    return all.layers.empty() ? std::nullopt : std::optional(all);
}

std::optional<Tensors> all_tensors(const fs::path& file) {
    std::vector<std::optional<Tensors>> parts;
    for (const fs::path& part : gguf_parts(file)) {
        const auto header = read(part);
        parts.push_back(header ? header->tensors : std::nullopt);
    }
    return sum(parts);
}

std::string incomplete(const fs::path& file) {
    const std::string again = " Download it again.";
    double here = 0, whole = 0;
    bool cut = false;
    for (const fs::path& part : gguf_parts(file)) {
        std::error_code failure;
        const auto size = fs::file_size(part, failure);
        const double bytes = failure ? 0 : static_cast<double>(size);
        const auto header = read(part);
        if (header && header->cut_off) return "This file is incomplete." + again;
        const double needed = header && header->tensors ? static_cast<double>(header->tensors->needed_bytes) : 0;
        cut = cut || needed > bytes;
        here += bytes;
        whole += std::max(bytes, needed);
    }
    if (!cut) return "";
    // A few missing megabytes would read "17.6 of 17.6 GB".
    if (size_text(here) == size_text(whole)) return "This file is incomplete." + again;
    return "This file is incomplete: " + size_text(here) + " of " + size_text(whole) + " GB is here." + again;
}

}  // namespace mason::gguf
