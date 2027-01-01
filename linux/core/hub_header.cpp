#include "hub_header.hpp"

#include <algorithm>
#include <atomic>
#include <mutex>
#include <thread>

namespace mason::hub {

namespace {

/// One part's header, from the first bytes of the file. The header doesn't say how long it is, so it is tried again as
/// more arrives, each time after an eighth more: little is read past its end.
gguf::Header read_part(const std::string& url, int64_t bytes, const CancelToken& cancel, const downloads::Source& source, std::chrono::steady_clock::time_point deadline, const std::atomic<bool>& stop,
                       const RangeRequest& request, std::string* first_bytes) {
    if (bytes <= 0) throw Error("The size of this file is not known.");
    constexpr size_t kStep = 256 * 1024;
    const size_t most = static_cast<size_t>(std::min(bytes, kPartLimit));
    std::string held;
    std::optional<gguf::Header> header;
    size_t next = kStep;
    const auto attempt = [&] {
        try {
            gguf::FirstBytes first(held, bytes);
            header = gguf::read(first);
        } catch (const gguf::NeedMore&) {
        }
        next = held.size() + std::max(kStep, held.size() / 8);
        return header.has_value();
    };
    try {
        http_first_bytes(url, static_cast<int64_t>(most), source.hosts, [&](const char* data, size_t size) {
            if (stop) throw Error("Another part of this file could not be read.");
            held.append(data, std::min(size, most - held.size()));
            if (held.size() >= next && attempt()) return false;
            return held.size() < most;
        }, cancel, deadline, request);
        if (!header) attempt();
    } catch (const gguf::Invalid&) {
    }
    if (!header || header->cut_off) throw Error("The header of this file could not be read.");
    if (first_bytes) *first_bytes = std::move(held);
    return std::move(*header);
}

}  // namespace

MemoryProfile Header::of(const HubBuild& build, const std::optional<HubBuild>& companion) const { return scaled(profile, build.file == file ? 0 : bytes, build, companion); }

MemoryProfile scaled(MemoryProfile other, double from, const HubBuild& build, const std::optional<HubBuild>& companion) {
    if (from > 0) {
        other.weight_bytes = static_cast<double>(build.bytes);
        other.file_type = -1;
        const double before = other.tensors ? other.tensors->squeezed_bytes : 0;
        if (other.tensors) {
            const double chip = other.tensors->chip();
            other.tensors = other.tensors->resized(from, other.weight_bytes);
            if (other.prediction && chip > 0) other.prediction->weight_bytes *= other.tensors->chip() / chip;
        }
        // Another build has the same numbers in fewer or more bits.
        other.layer_bits *= before > 0 ? other.tensors->squeezed_bytes / before : other.weight_bytes / from;
    }
    if (companion) {
        other.projector_bytes = static_cast<double>(companion->bytes);
        other.workspace_bytes += other.projector_bytes;
    }
    return other;
}

LocalModel stand_in(const HubRepository& repository, const HubBuild& build) {
    return {fs::path(build.file).stem().string(), "hf://" + repository.id + "/" + repository.revision + "/" + build.file, build.bytes, "Hugging Face"};
}

bool stands_in(const LocalModel& model) { return starts_with(model.path, "hf://"); }

model_card::Fits fits(const Header& header, const HubRepository& repository, const HubBuild& build, const std::optional<HubBuild>& companion, const MemoryReading& memory) {
    const LocalModel model = stand_in(repository, build);
    const MemoryProfile profile = header.of(build, companion);
    const model_card::Room room = model_card::room_for({memory, {}, {}}, model, profile, "");
    return model_card::fits(model_card::under(model, profile, {}, "", room.memory), room.memory);
}

Header read(const HubRepository& repository, const HubBuild& build, const CancelToken& cancel, const downloads::Source& source, const RangeRequest& request, FitCheck* copies) {
    static std::mutex lock;
    static std::map<std::string, Header> kept;
    const std::string key = source.base + repository.id + "/" + repository.revision + "/" + build.file;
    if (!copies) {
        std::lock_guard<std::mutex> guard(lock);
        if (const auto found = kept.find(key); found != kept.end()) return found->second;
    }
    const auto deadline = std::chrono::steady_clock::now() + kReadLimit;
    const std::vector<HubBuild> files = build.files();
    std::optional<gguf::Header> first;
    std::vector<std::optional<gguf::Tensors>> tensors(files.size());
    std::atomic<size_t> next = 0, copied = 0;
    std::atomic<bool> stop = false;
    std::exception_ptr failure;
    std::mutex failed;
    const auto work = [&] {
        for (size_t i; !stop && (i = next++) < files.size();) {
            try {
                std::string first_bytes;
                gguf::Header header = read_part(downloads::file_url(repository, files[i].file, source), files[i].bytes, cancel, source, deadline, stop, request, copies ? &first_bytes : nullptr);
                if (copies && header.tensors && copies->add(files[i].file, first_bytes, files[i].bytes)) copied++;
                tensors[i] = header.tensors;
                if (i == 0) first = std::move(header);
            } catch (...) {
                // The first thing that went wrong is the one to tell, and the other parts stop.
                std::lock_guard<std::mutex> guard(failed);
                if (!failure) failure = std::current_exception();
                stop = true;
            }
        }
    };
    {
        std::vector<std::jthread> others;
        for (size_t i = 1; i < std::min<size_t>(files.size(), 4); i++) others.emplace_back(work);
        work();
    }
    if (failure) std::rethrow_exception(failure);
    Header found;
    found.file = build.file;
    found.bytes = static_cast<double>(build.bytes);
    found.profile = header_profile(&*first, found.bytes);
    if (found.profile.architecture.empty()) throw Error("The header of this file could not be read.");
    found.tensors = gguf::sum(tensors);
    found.place = first->place;
    found.copied = copied == files.size();
    add_tensors(found.profile, found.tensors);
    // The file says what the model can do, and the repository's entry what its card says.
    found.declared = abilities::from_profile(found.profile, found.profile.chat_template);
    const DeclaredAbilities entry = abilities::parse_hub(repository.entry);
    found.declared.identity = repository.id;
    found.declared.pipeline_tag = entry.pipeline_tag;
    found.declared.card_tags = entry.card_tags;
    if (!found.declared.vision) found.declared.vision = entry.vision;
    if (!found.declared.audio) found.declared.audio = entry.audio;
    if (!found.declared.tool_calls) found.declared.tool_calls = entry.tool_calls;
    found.declared.reasons = found.declared.reasons || entry.reasons;
    if (repository.reads_images() && repository.projector()) found.declared.companion = true;
    std::lock_guard<std::mutex> guard(lock);
    kept[key] = found;
    return found;
}

std::optional<gguf::Tensors> tensors_of(const HubRepository& repository, const HubBuild& build, const gguf::Place& like, const CancelToken& cancel, const downloads::Source& source, const RangeRequest& request) {
    // How much is read around the place where another build has its list: their metadata differ by a few words.
    constexpr int64_t kBefore = 8192, kAfter = 16384, kPartHeader = 1 << 20;
    constexpr size_t kMostParts = 12;
    const std::vector<HubBuild> files = build.files();
    if (files.empty() || files.size() > kMostParts || like.end - like.start > kPartLimit) return std::nullopt;
    std::vector<std::optional<gguf::Tensors>> parts;
    for (size_t i = 0; i < files.size(); i++) {
        const int64_t length = files[i].bytes;
        if (length <= 0) return std::nullopt;
        // Only the first part has the model's metadata, and in some split builds it has nothing else.
        if (i == 0 && files.size() > 1 && length <= like.start + kAfter) {
            parts.push_back(gguf::Tensors{});
            continue;
        }
        const int64_t from = i == 0 ? std::max<int64_t>(0, like.start - kBefore) : 0, to = std::min(length, i == 0 ? like.end + kAfter : kPartHeader);
        if (from >= to) return std::nullopt;
        const auto held = http_part(downloads::file_url(repository, files[i].file, source), from, to, source.hosts, cancel, std::chrono::steady_clock::now() + kReadLimit, request);
        if (!held) return std::nullopt;
        std::optional<gguf::Tensors> own;
        if (i == 0) {
            own = gguf::list_in(*held, from, like, length);
        } else {
            try {
                gguf::FirstBytes first(*held, length);
                own = gguf::read(first).tensors;
            } catch (const gguf::NeedMore&) {
            } catch (const gguf::Invalid&) {
            }
        }
        if (!own) return std::nullopt;
        parts.push_back(std::move(own));
    }
    return gguf::sum(parts);
}

}  // namespace mason::hub
