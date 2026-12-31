// What this computer has with nothing else open (docs/design/model-pages.md §5): not a guess, but the least that other
// programs have held since Mason was installed. Learned from the readings the pages use, kept in least-used.json, and
// shared by the app and the terminal.
#pragma once
#include <map>

#include "model_card.hpp"

namespace mason::least_used {

constexpr const char* kFile = "least-used.json";
/// With less than this to give back there is nothing to say.
constexpr double kWorthMib = 512, kWorthSystemGib = 2;

/// The least that other programs have held: on each graphics chip in MiB, and of system memory in GiB.
struct Least {
    std::map<std::string, double> devices;
    std::optional<double> system_gib;
    std::optional<double> on(const MemoryReading& card) const;
};
/// "Vulkan0|AMD Radeon 8065S|163840": a chip of another size, or another one in its place, has a least of its own.
std::string key(const MemoryReading& card);

/// The least after one more value. It counts once it was seen twice in a row (the larger of the two), so one odd reading
/// changes nothing.
std::optional<double> next(const std::optional<double>& least, const std::optional<double>& before, double now);
/// Learns from a reading. What Mason's own models hold is still in it, which can only make it larger, never the least.
void learn(const MemoryReading& reading, const fs::path& home = data_home());
Least read(const fs::path& home = data_home());

/// The same room when other apps hold no more than the least they ever did.
model_card::Room opened(model_card::Room room, const Least& least);
/// What other programs would give back.
struct Gain {
    double graphics_mib = 0, system_gib = 0;
};
Gain gain(const model_card::Room& now, const model_card::Room& open);
/// The room with nothing else open; nothing when that would give back too little to speak of.
std::optional<model_card::Room> room(const model_card::Room& now, const fs::path& home = data_home());
/// What to say about other apps now: "Other apps are using 8.0 GB of graphics memory.", of the memory the difference is in.
std::string apps_line(const model_card::Room& now, const model_card::Room& open);

}  // namespace mason::least_used
