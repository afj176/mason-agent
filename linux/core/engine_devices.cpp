#include "engine_devices.hpp"

#include <algorithm>
#include <cmath>
#include <map>
#include <mutex>
#include <regex>

#include <unistd.h>

namespace mason::devices {

namespace {

constexpr double kMiB = 1048576.0;
constexpr std::chrono::seconds kFresh{15}, kLimit{15};

/// A program on the PATH or in the usual folder, looked up once: without it, no program is started for a reading.
bool has_nvidia_smi() {
    static const bool found = [] {
        const char* search = std::getenv("PATH");
        for (const std::string& folder : split(search ? search : "/usr/local/bin:/usr/bin", ':', false)) {
            if (::access((folder + "/nvidia-smi").c_str(), X_OK) == 0) return true;
        }
        return ::access("/usr/bin/nvidia-smi", X_OK) == 0;
    }();
    return found;
}

/// Path, size and time: an engine that was replaced is asked again.
std::string file_key(const std::string& path) {
    std::error_code failure;
    const auto size = fs::file_size(path, failure);
    if (failure) return "";
    const auto changed = fs::last_write_time(path, failure);
    return path + "|" + std::to_string(size) + "|" + std::to_string(failure ? 0 : changed.time_since_epoch().count());
}

struct Answer {
    std::optional<std::chrono::steady_clock::time_point> at;
    std::optional<std::vector<EngineDevice>> devices;
};
std::mutex answers_lock, asking;
std::map<std::string, Answer> answers;

/// nvidia-smi's reading of each device the engine named. Two chips with one name can't be told apart, so the engine's
/// own numbers are used for them.
const MemoryReading* driver_of(const EngineDevice& device, const std::vector<EngineDevice>& engine, const std::vector<MemoryReading>& driver) {
    const std::string name = short_device_name(device.name);
    if (std::count_if(engine.begin(), engine.end(), [&](const EngineDevice& other) { return short_device_name(other.name) == name; }) != 1) return nullptr;
    const MemoryReading* found = nullptr;
    for (const MemoryReading& reading : driver) {
        if (short_device_name(reading.device) != name) continue;
        if (found) return nullptr;
        found = &reading;
    }
    return found;
}

/// The chip the kernel lists that a device is: one of the same maker, the nearest in memory when there are several.
const GpuAdapter* listed_as(const EngineDevice& device, const std::vector<GpuAdapter>& listed) {
    const GpuAdapter* best = nullptr;
    double nearest = 0;
    for (const GpuAdapter& adapter : listed) {
        if (adapter.vendor.empty() || adapter.total_bytes <= 0 || device.name.find(adapter.vendor) == std::string::npos) continue;
        const double own = static_cast<double>(adapter.total_bytes), all = own + static_cast<double>(adapter.gtt_total_bytes);
        const double apart = std::min(device.shared == true ? INFINITY : std::abs(device.total_bytes - own), device.shared == false ? INFINITY : std::abs(device.total_bytes - all));
        if (!best || apart < nearest) best = &adapter, nearest = apart;
    }
    return best;
}

/// Whether an engine built for this backend could use a chip here: some are for one maker's chips only, and no driver
/// makes them see another's.
bool built_for(const std::string& backend, const SystemGraphics& system) {
    static const std::map<std::string, std::string> makers = {{"CUDA", "NVIDIA"}, {"HIP", "AMD"}, {"ROCM", "AMD"}, {"SYCL", "Intel"}};
    if (backend.empty() || backend == "CPU") return false;
    const auto maker = makers.find(backend);
    if (maker == makers.end() || (maker->second == "NVIDIA" && !system.nvidia.empty())) return true;
    return std::any_of(system.listed.begin(), system.listed.end(), [&](const GpuAdapter& adapter) { return adapter.vendor == maker->second; });
}

bool before(const MemoryReading& a, const MemoryReading& b) { return a.shared != b.shared ? !a.shared : a.free_bytes > b.free_bytes; }

/// The limits of a chip that shares the computer's memory: what is available there and what is set aside for the chip.
void share(MemoryReading& reading, const MemoryReading& system) {
    reading.shared = true;
    if (!system.usable()) return;
    reading.total_bytes = std::min(reading.total_bytes, system.total_bytes + reading.aside_total_bytes);
    reading.free_bytes = std::clamp(std::min(reading.free_bytes, system.free_bytes + reading.aside_free_bytes), 0.0, reading.total_bytes);
}

/// The chips the system reports, best first: what models would use if the engine could. One whose memory nothing
/// reports is last, with a total of 0.
std::vector<MemoryReading> system_chips(const SystemGraphics& system) {
    std::vector<MemoryReading> chips;
    for (MemoryReading reading : system.nvidia) {
        reading.gpu = true;
        if (reading.total_bytes <= 0 && system.system.usable()) {
            reading.total_bytes = system.system.total_bytes;
            reading.free_bytes = system.system.free_bytes;
            share(reading, system.system);
        }
        chips.push_back(reading);
    }
    for (const GpuAdapter& adapter : system.listed) {
        if (adapter.vendor == "NVIDIA" && !system.nvidia.empty()) continue;
        MemoryReading reading{adapter.name, 0, 0, true};
        const double own = static_cast<double>(adapter.total_bytes), used = std::min(own, static_cast<double>(adapter.used_bytes));
        reading.total_bytes = own;
        reading.free_bytes = own - used;
        // A chip in the processor has little memory of its own: under 2 GiB, or under a tenth of the computer's.
        if (own > 0 && (own < 2 * kGiB || own < system.system.total_bytes / 10)) {
            reading.aside_total_bytes = own;
            reading.aside_free_bytes = own - used;
            reading.total_bytes += static_cast<double>(adapter.gtt_total_bytes);
            reading.free_bytes += std::max(0.0, static_cast<double>(adapter.gtt_total_bytes - adapter.gtt_used_bytes));
            share(reading, system.system);
        }
        chips.push_back(reading);
    }
    std::stable_sort(chips.begin(), chips.end(), [](const MemoryReading& a, const MemoryReading& b) {
        const bool known = a.total_bytes > 0, other = b.total_bytes > 0;
        return known != other ? known : before(a, b);
    });
    return chips;
}

}  // namespace

std::string backend(const std::string& id) {
    const std::string first = id.substr(0, id.find(','));
    return first.substr(0, first.find_last_not_of("0123456789") + 1);
}

std::optional<std::vector<EngineDevice>> parse(const std::string& output) {
    static const std::regex numbers(R"(\((\d+) MiB, (\d+) MiB free\)\s*$)"), id(R"(^\s*([A-Za-z]+\d+)\s*:\s*(.*)$)"), uma(R"(ggml_([a-z]+): (\d+) = .*\| uma: ([01])\b)");
    std::map<std::string, bool> shared;
    std::optional<std::vector<EngineDevice>> found;
    for (const std::string& line : split(output, '\n', false)) {
        if (line.size() > 2000) continue;
        std::smatch match, size;
        if (std::regex_search(line, match, uma)) shared[match[1].str() + match[2].str()] = match[3].str() == "1";
        if (line.find("Available devices") != std::string::npos) {
            found.emplace();
            continue;
        }
        // The name may hold brackets of its own, so the numbers are matched from the end of the line.
        if (!found || !std::regex_match(line, match, id)) continue;
        const std::string rest = match[2].str();
        if (!std::regex_search(rest, size, numbers)) continue;
        EngineDevice device{match[1].str(), trim(rest.substr(0, static_cast<size_t>(size.position(0)))), std::stod(size[1].str()) * kMiB, std::stod(size[2].str()) * kMiB};
        // BLAS and remote entries are not a place for a model here.
        if (device.total_bytes > 0 && !starts_with(device.id, "RPC")) found->push_back(device);
    }
    if (found) {
        for (EngineDevice& device : *found) {
            if (const auto said = shared.find(to_lower(device.id)); said != shared.end()) device.shared = said->second;
        }
    }
    return found;
}

std::optional<std::vector<EngineDevice>> ask(const std::string& server, const std::function<bool(const std::vector<EngineDevice>&)>& measured) {
    const std::string key = server.empty() ? "" : file_key(server);
    if (key.empty()) return std::nullopt;
    std::lock_guard<std::mutex> one(asking);
    Answer known;
    {
        std::lock_guard<std::mutex> guard(answers_lock);
        if (const auto found = answers.find(key); found != answers.end()) known = found->second;
    }
    const auto now = std::chrono::steady_clock::now();
    if (known.at && now - *known.at < kFresh) return known.devices;
    if (known.devices && !known.devices->empty() && measured && measured(*known.devices)) return known.devices;
    auto devices = parse(program_output({server, "-lv", "5", "--list-devices"}, kLimit, true));
    // An engine that answered before and doesn't now keeps the devices it named.
    if (!devices) devices = known.devices;
    std::lock_guard<std::mutex> guard(answers_lock);
    answers[key] = {std::chrono::steady_clock::now(), devices};
    return devices;
}

void forget(bool names) {
    std::lock_guard<std::mutex> guard(answers_lock);
    if (names) answers.clear();
    for (auto& [key, answer] : answers) {
        // An engine that could not be asked is not asked again sooner for this.
        if (answer.devices) answer.at.reset();
    }
}

std::vector<MemoryReading> parse_nvidia(const std::string& output) {
    std::vector<MemoryReading> chips;
    for (const std::string& line : split(output, '\n', false)) {
        const size_t second = line.rfind(',');
        if (second == std::string::npos || second == 0) continue;
        const size_t first = line.rfind(',', second - 1);
        if (first == std::string::npos) continue;
        const auto number = [](const std::string& text) {
            try {
                size_t used = 0;
                const double value = std::stod(text, &used);
                return used == text.size() ? value : -1;
            } catch (const std::exception&) {
                return -1.0;
            }
        };
        const std::string total_text = trim(line.substr(second + 1));
        MemoryReading reading{trim(line.substr(0, first)), number(trim(line.substr(first + 1, second - first - 1))) * kMiB, number(total_text) * kMiB, true};
        if (reading.device.empty()) continue;
        // "[N/A]": the chip shares the computer's memory, and the tool has no total of its own to report.
        if (starts_with(total_text, "[")) reading.free_bytes = reading.total_bytes = 0, reading.shared = true;
        else if (!reading.usable()) continue;
        chips.push_back(reading);
    }
    return chips;
}

SystemGraphics read_system(const fs::path& drm_root) {
    SystemGraphics system;
    if (has_nvidia_smi()) system.nvidia = parse_nvidia(program_output({"nvidia-smi", "--query-gpu=name,memory.free,memory.total", "--format=csv,noheader,nounits"}, std::chrono::seconds(3)));
    system.listed = gpu::read_drm(drm_root, true);
    system.vulkan_loader = llama::vulkan_loader();
    try {
        if (auto read = parse_meminfo(read_file("/proc/meminfo"))) system.system = *read;
    } catch (const std::exception&) {
    }
    return system;
}

bool measured(const std::vector<EngineDevice>& engine, const SystemGraphics& system) {
    return std::all_of(engine.begin(), engine.end(), [&](const EngineDevice& device) {
        const MemoryReading* driver = driver_of(device, engine, system.nvidia);
        return driver && driver->total_bytes > 0;
    });
}

MemoryReading combine(const std::optional<std::vector<EngineDevice>>& engine, const std::string& backend, const SystemGraphics& system) {
    const MemoryReading& computer = system.system;
    const auto beside = [&](MemoryReading reading) {
        reading.system_free_bytes = computer.usable() ? computer.free_bytes : 0;
        reading.system_total_bytes = computer.usable() ? computer.total_bytes : 0;
        return reading;
    };
    const std::vector<MemoryReading> chips = system_chips(system);
    MemoryReading out = beside(computer);
    if (engine && !engine->empty()) {
        std::vector<MemoryReading> cards;
        for (const EngineDevice& device : *engine) {
            const MemoryReading* driver = driver_of(device, *engine, system.nvidia);
            MemoryReading reading{device.name, device.free_bytes, device.total_bytes, true};
            if (driver && driver->total_bytes > 0 && device.shared != true) {
                reading = *driver;
            } else {
                const GpuAdapter* adapter = listed_as(device, system.listed);
                if (device.shared.value_or((driver && driver->shared) || (adapter && device.total_bytes > static_cast<double>(adapter->total_bytes) + kGiB))) {
                    // Memory set aside for the chip in the BIOS is not in the system's own total.
                    if (adapter) {
                        reading.aside_total_bytes = static_cast<double>(adapter->total_bytes);
                        reading.aside_free_bytes = static_cast<double>(std::max<int64_t>(0, adapter->total_bytes - adapter->used_bytes));
                    }
                    share(reading, computer);
                }
                reading.free_bytes = std::clamp(reading.free_bytes, 0.0, reading.total_bytes);
            }
            reading.gpu = true;
            reading.devices = device.id;
            cards.push_back(beside(reading));
        }
        // Cards with their own memory come before a shared chip; among them, the one with the most free.
        out = *std::min_element(cards.begin(), cards.end(), before);
        out.cards = cards;
    } else if (!engine) {
        // Not asked or no answer: the system's own reading, which doesn't prove that the engine can use the chip.
        if (!chips.empty() && chips.front().total_bytes > 0) {
            out = beside(chips.front());
            out.ambiguous = std::count_if(chips.begin(), chips.end(), [](const MemoryReading& chip) { return chip.total_bytes > 0; }) > 1;
        }
        out.engine = MemoryReading::Engine::Unasked;
    } else if (!chips.empty()) {
        // The engine can use no graphics chip, and the computer has one: the engine is what to put right.
        const bool none = !built_for(backend, system);
        out.engine = !system.vulkan_loader && (none || backend == "Vulkan") ? MemoryReading::Engine::NoDriver : none ? MemoryReading::Engine::NoBackend : MemoryReading::Engine::NoDevice;
        out.chip = std::make_shared<const MemoryReading>(beside(chips.front()));
    }
    // Transformers models run through PyTorch, on an NVIDIA chip or the processor, whatever this engine can use.
    const auto cuda = std::find_if(chips.begin(), chips.end(), [&](const MemoryReading& chip) {
        return std::any_of(system.nvidia.begin(), system.nvidia.end(), [&](const MemoryReading& one) { return one.device == chip.device; });
    });
    out.python = std::make_shared<const MemoryReading>(cuda == chips.end() ? beside(computer) : beside(*cuda));
    return out;
}

namespace {
/// These cards as one place for a model.
MemoryReading sum_of(const MemoryReading& memory, const std::vector<const MemoryReading*>& cards) {
    MemoryReading sum = memory;
    sum.device = std::to_string(cards.size()) + " graphics cards";
    sum.devices.clear();
    sum.free_bytes = sum.total_bytes = 0;
    for (const MemoryReading* card : cards) {
        sum.devices += (sum.devices.empty() ? "" : ",") + card->devices;
        sum.free_bytes += card->free_bytes;
        sum.total_bytes += card->total_bytes;
    }
    // What is kept back is not something another app uses.
    sum.kept_bytes = std::min(sum.free_bytes, static_cast<double>(cards.size() - 1) * kGiB);
    sum.free_bytes -= sum.kept_bytes;
    sum.shared = false;
    return sum;
}
}  // namespace

std::optional<MemoryReading> together(const MemoryReading& memory) {
    std::map<std::string, std::vector<const MemoryReading*>> groups;
    for (const MemoryReading& card : memory.cards) {
        if (!card.shared) groups[backend(card.devices)].push_back(&card);
    }
    std::optional<MemoryReading> best;
    for (const auto& [name, cards] : groups) {
        if (cards.size() < 2) continue;
        const MemoryReading sum = sum_of(memory, cards);
        if (!best || sum.free_bytes > best->free_bytes) best = sum;
    }
    return best;
}

MemoryReading on(const MemoryReading& memory, const std::string& ids) {
    if (ids.empty() || ids == memory.devices) return memory;
    if (ids.find(',') != std::string::npos) {
        const std::vector<std::string> asked = split(ids, ',');
        std::vector<const MemoryReading*> cards;
        for (const MemoryReading& card : memory.cards) {
            if (std::find(asked.begin(), asked.end(), card.devices) != asked.end()) cards.push_back(&card);
        }
        return cards.size() == asked.size() ? sum_of(memory, cards) : memory;
    }
    for (const MemoryReading& card : memory.cards) {
        if (card.devices != ids) continue;
        MemoryReading reading = card;
        reading.cards = memory.cards;
        reading.python = memory.python;
        return reading;
    }
    return memory;
}

}  // namespace mason::devices
