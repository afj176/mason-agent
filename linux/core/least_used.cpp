#include "least_used.hpp"

#include <algorithm>
#include <chrono>
#include <cmath>
#include <mutex>

#include "engine_devices.hpp"

namespace mason::least_used {

namespace {
constexpr double kMiB = 1048576.0;

std::mutex lock;
struct Kept {
    Least least;
    fs::path home;
    /// The file's own time when it was read: another Mason may have learned since.
    std::optional<fs::file_time_type> at;
    bool read = false;
};
Kept kept;
/// What was seen last and when, by chip; system memory has no name.
struct Seen {
    double value = 0;
    std::chrono::steady_clock::time_point at;
};
std::map<std::string, Seen> before;
/// An engine's answer is used for a while (devices::ask), so the same number again so soon may be the same answer.
constexpr std::chrono::seconds kSameAnswer{20};

std::optional<fs::file_time_type> changed(const fs::path& file) {
    std::error_code failure;
    const auto at = fs::last_write_time(file, failure);
    return failure ? std::nullopt : std::optional(at);
}

/// Called with the lock held.
Least& load(const fs::path& home) {
    const auto at = changed(home / kFile);
    if (kept.read && kept.home == home && kept.at == at) return kept.least;
    if (kept.home != home) before.clear();
    kept.least = Least();
    kept.home = home;
    kept.at = at;
    kept.read = true;
    if (!at) return kept.least;
    try {
        const json saved = json::parse(read_file(home / kFile));
        Least least;
        for (const auto& [name, value] : saved.at("Devices").items()) {
            if (value.is_number() && value >= 0) least.devices[name] = value.get<double>();
        }
        if (saved.contains("System") && saved["System"].is_number() && saved["System"] >= 0) least.system_gib = saved["System"].get<double>();
        kept.least = std::move(least);
    } catch (const std::exception&) {
        // A file that can't be read is nothing learned.
    }
    return kept.least;
}

/// What a model could use once the one in use has made room.
double free_on_chip(const model_card::Room& room) {
    const MemoryReading free = model_card::emptied(room);
    return free.gpu ? free.free_bytes : 0;
}
double free_in_system(const model_card::Room& room) { return model_card::emptied(room).system_free_bytes; }
}  // namespace

std::string key(const MemoryReading& card) { return card.devices + "|" + card.device + "|" + std::to_string(std::llround(card.total_bytes / kMiB)); }

std::optional<double> Least::on(const MemoryReading& card) const {
    const auto found = devices.find(key(card));
    return found == devices.end() ? std::nullopt : std::optional(found->second);
}

std::optional<double> next(const std::optional<double>& least, const std::optional<double>& before, double now) {
    if (!before || !std::isfinite(now) || now < 0) return least;
    const double seen = std::max(*before, now);
    return least ? std::min(*least, seen) : seen;
}

void learn(const MemoryReading& reading, const fs::path& home) {
    std::lock_guard<std::mutex> guard(lock);
    Least& all = load(home);
    bool lower = false;
    const auto after = [&](const std::string& name, const std::optional<double>& least, double now) {
        const auto last = before.find(name);
        const auto at = std::chrono::steady_clock::now();
        if (last != before.end() && last->second.value == now && at - last->second.at < kSameAnswer) return least;
        const auto own = next(least, last == before.end() ? std::nullopt : std::optional(last->second.value), now);
        before[name] = {now, at};
        lower |= own != least;
        return own;
    };
    std::vector<const MemoryReading*> chips;
    for (const MemoryReading& card : reading.cards) chips.push_back(&card);
    if (chips.empty() && reading.gpu) chips.push_back(&reading);
    for (const MemoryReading* card : chips) {
        if (!card->usable()) continue;
        if (const auto least = after(key(*card), all.on(*card), (card->total_bytes - card->free_bytes) / kMiB)) all.devices[key(*card)] = *least;
    }
    const MemoryReading system = reading.processor();
    if (system.usable()) all.system_gib = after("", all.system_gib, (system.total_bytes - system.free_bytes) / kGiB);
    if (!lower) return;
    json saved = {{"Devices", json::object()}, {"System", nullptr}};
    for (const auto& [name, value] : all.devices) saved["Devices"][name] = value;
    if (all.system_gib) saved["System"] = *all.system_gib;
    try {
        fs::create_directories(home);
        write_file_atomic(home / kFile, saved.dump(-1, ' ', false, json::error_handler_t::replace));
        kept.at = changed(home / kFile);
    } catch (const std::exception&) {
        // It still holds until Mason closes.
    }
}

Least read(const fs::path& home) {
    std::lock_guard<std::mutex> guard(lock);
    return load(home);
}

model_card::Room opened(model_card::Room room, const Least& least) {
    const auto chip = [&](MemoryReading& card, double others) {
        if (const auto own = least.on(card)) card.free_bytes = std::min(card.total_bytes, card.free_bytes + std::max(0.0, others - *own * kMiB));
    };
    const double system = least.system_gib ? std::max(0.0, room.processor().other_apps() - *least.system_gib * kGiB) : 0;
    const auto beside = [&](MemoryReading& reading) {
        if (reading.system_free_bytes > 0) reading.system_free_bytes = std::min(std::max(reading.system_total_bytes, reading.system_free_bytes), reading.system_free_bytes + system);
    };
    MemoryReading& memory = room.memory;
    if (memory.gpu) {
        const double others = room.other_apps();
        const bool several = memory.devices.find(',') != std::string::npos;
        if (!several) chip(memory, others);
        for (MemoryReading& card : memory.cards) {
            const model_card::Room own{card, room.loaded, room.connected};
            chip(card, own.other_apps());
            beside(card);
        }
        if (several) memory = devices::on(memory, std::exchange(memory.devices, ""));
    } else {
        memory.free_bytes = std::min(memory.total_bytes, memory.free_bytes + system);
    }
    beside(memory);
    if (memory.python) {
        // Where Transformers models run is the same chip, or the same system memory.
        MemoryReading python = *memory.python;
        if (!python.gpu) python.free_bytes = std::min(python.total_bytes, python.free_bytes + system);
        else for (const MemoryReading& card : memory.cards) {
            if (card.device == python.device) python.free_bytes = std::max(python.free_bytes, card.free_bytes);
        }
        beside(python);
        memory.python = std::make_shared<const MemoryReading>(std::move(python));
    }
    return room;
}

Gain gain(const model_card::Room& now, const model_card::Room& open) {
    return {std::max(0.0, free_on_chip(open) - free_on_chip(now)) / kMiB, std::max(0.0, free_in_system(open) - free_in_system(now)) / kGiB};
}

std::optional<model_card::Room> room(const model_card::Room& now, const fs::path& home) {
    if (!now.memory.usable()) return std::nullopt;
    model_card::Room open = opened(now, read(home));
    const Gain back = gain(now, open);
    return back.graphics_mib >= kWorthMib || back.system_gib >= kWorthSystemGib ? std::optional(std::move(open)) : std::nullopt;
}

std::string apps_line(const model_card::Room& now, const model_card::Room& open) {
    const auto said = [](double bytes, const char* of) { return "Other apps are using " + gib_text(bytes / kGiB) + " GB of " + of + "."; };
    const std::vector<model_card::Hold> hold = model_card::apps_hold(now);
    if (!hold.empty() && now.memory.gpu) {
        if (now.memory.shared) return said(hold.front().apps_gib * kGiB, "this computer’s memory");
        if (hold.front().apps_gib >= 0.05 && gain(now, open).graphics_mib >= kWorthMib) return said(hold.front().apps_gib * kGiB, "graphics memory");
    }
    return said(now.processor().other_apps(), "system memory");
}

}  // namespace mason::least_used
