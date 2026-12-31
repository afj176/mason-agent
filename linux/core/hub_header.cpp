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
                       const RangeRequest& request) {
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

model_card::Fits fits(const Header& header, const HubRepository& repository, const HubBuild& build, const std::optional<HubBuild>& companion, const MemoryReading& memory) {
    const LocalModel model = stand_in(repository, build);
    const MemoryProfile profile = header.of(build, companion);
    const model_card::Room room = model_card::room_for({memory, {}, {}}, model, profile, "");
    return model_card::fits(model_card::under(model, profile, {}, "", room.memory), room.memory);
}

Header read(const HubRepository& repository, const HubBuild& build, const CancelToken& cancel, const downloads::Source& source, const RangeRequest& request) {
    static std::mutex lock;
    static std::map<std::string, Header> kept;
    const std::string key = source.base + repository.id + "/" + repository.revision + "/" + build.file;
    {
        std::lock_guard<std::mutex> guard(lock);
        if (const auto found = kept.find(key); found != kept.end()) return found->second;
    }
    const auto deadline = std::chrono::steady_clock::now() + kReadLimit;
    const std::vector<HubBuild> files = build.files();
    std::optional<gguf::Header> first;
    std::vector<std::optional<gguf::Tensors>> tensors(files.size());
    std::atomic<size_t> next = 0;
    std::atomic<bool> stop = false;
    std::exception_ptr failure;
    std::mutex failed;
    const auto work = [&] {
        for (size_t i; !stop && (i = next++) < files.size();) {
            try {
                gguf::Header header = read_part(downloads::file_url(repository, files[i].file, source), files[i].bytes, cancel, source, deadline, stop, request);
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
    add_tensors(found.profile, gguf::sum(tensors));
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

}  // namespace mason::hub
