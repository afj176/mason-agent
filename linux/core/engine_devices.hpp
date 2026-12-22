// The one reading of where models can run (docs/design/model-fit.md, sections 1 and 2): the engine is asked which
// devices it can use and what they have; the kernel and nvidia-smi fill in when it can't be asked. Every page and the
// command line use it, through read_memory in model_memory.
#pragma once
#include "gpu.hpp"
#include "model_memory.hpp"

namespace mason {

/// One line of the engine's device list: "Vulkan0: AMD Radeon 8065S (163840 MiB, 158200 MiB free)".
struct EngineDevice {
    std::string id, name;
    double total_bytes = 0, free_bytes = 0;
    /// Whether the engine says the chip shares the computer's memory ("uma: 1"); nothing when it doesn't say.
    std::optional<bool> shared = std::nullopt;
};

/// What the system itself says about its graphics chips and memory.
struct SystemGraphics {
    /// From nvidia-smi. One that reports no memory total (it shares the computer's) has a total of 0.
    std::vector<MemoryReading> nvidia;
    /// From /sys/class/drm.
    std::vector<GpuAdapter> listed;
    /// /proc/meminfo.
    MemoryReading system;
    /// The Vulkan loader (libvulkan.so.1) is installed.
    bool vulkan_loader = true;
};

namespace devices {

/// The device lines of `llama-server --list-devices`. Nothing when the text holds no device list at all, which is not
/// the same as a list that names no device.
std::optional<std::vector<EngineDevice>> parse(const std::string& output);
/// The engine backend a device belongs to: "Vulkan" for Vulkan0.
std::string backend(const std::string& id);
/// Asks the engine, 15 seconds at most, and keeps the answer for its file. `measured` says whether another tool measures
/// every device it named: otherwise free memory older than 15 seconds is asked for again. Nothing when it can't be asked.
std::optional<std::vector<EngineDevice>> ask(const std::string& server, const std::function<bool(const std::vector<EngineDevice>&)>& measured = nullptr);
/// Asks again next time: memory was freed or taken, or the user pressed Check again. `names` forgets the devices too.
void forget(bool names);

/// What nvidia-smi printed for name, memory.free and memory.total, one reading for each chip.
std::vector<MemoryReading> parse_nvidia(const std::string& output);
/// Reads the system's own view now.
SystemGraphics read_system(const fs::path& drm_root = "/sys/class/drm");
/// Whether nvidia-smi measures every device the engine named.
bool measured(const std::vector<EngineDevice>& engine, const SystemGraphics& system);
/// One reading from what the engine and the system say. `engine` is nothing when the engine could not be asked.
/// `backend` is llama::backend_of ("Vulkan", "CPU", …), or empty without an engine.
MemoryReading combine(const std::optional<std::vector<EngineDevice>>& engine, const std::string& backend, const SystemGraphics& system);
/// The cards with their own memory of one backend used together, less 1 GiB of free for each after the first. Nothing
/// when there are not two.
std::optional<MemoryReading> together(const MemoryReading& memory);
/// The same reading for the devices a model was started on ("Vulkan0", or "CUDA0,CUDA1"); as it is when they are gone.
MemoryReading on(const MemoryReading& memory, const std::string& ids);

}  // namespace devices
}  // namespace mason
