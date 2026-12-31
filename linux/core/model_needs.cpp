#include "model_needs.hpp"

#include <algorithm>
#include <mutex>
#include <set>
#include <utility>

#include <unistd.h>

#include "engine_devices.hpp"
#include "planning.hpp"
#include "rx.hpp"

namespace mason::needs {

namespace {
constexpr double kMiB = 1048576.0;

std::mutex lock, running;
std::set<std::string> asked;
json kept;
std::map<std::string, std::shared_ptr<const Table>> tables;
fs::path kept_home;

/// Path, size and time of a file; empty when it can't be read.
std::string version(const std::string& path) {
    std::error_code failure;
    const auto size = fs::file_size(path, failure);
    if (failure) return "";
    const auto changed = fs::last_write_time(path, failure);
    return path + "|" + std::to_string(size) + "|" + std::to_string(failure ? 0 : changed.time_since_epoch().count());
}

std::string key_of(const std::string& model, const std::string& server, const std::string& devices) {
    const std::string file = version(model), engine = version(server);
    return file.empty() || engine.empty() ? "" : sha256_hex("2|" + file + "|" + engine + "|" + devices).substr(0, 32);
}

/// The kept figures, read once for a data folder. Called with the lock held.
json& load(const fs::path& home) {
    if (kept.is_object() && kept_home == home) return kept;
    kept_home = home;
    tables.clear();
    try {
        kept = json::parse(read_file(home / kFile), nullptr, false);
    } catch (const std::exception&) {
        kept = json();
    }
    if (!kept.is_object()) kept = json::object();
    return kept;
}
}  // namespace

std::string Table::name(const std::string& kv, bool cpu, int layers, int tokens) {
    return (cpu ? "cpu" : kv) + "|" + std::to_string(cpu ? 0 : layers) + "|" + std::to_string(tokens);
}

std::optional<Need> Table::at(const std::string& kv, bool cpu, int layers, int tokens) const {
    if (const auto exact = figures.find(name(kv, cpu, layers, tokens)); exact != figures.end()) return exact->second;
    std::string prefix = name(kv, cpu, layers, 0);
    prefix.pop_back();
    int below = 0, above = 0;
    const Need *low = nullptr, *high = nullptr;
    for (const auto& [named, need] : figures) {
        if (!starts_with(named, prefix)) continue;
        const int size = std::atoi(named.c_str() + prefix.size());
        if (size < tokens && (!low || size > below)) low = &need, below = size;
        if (size > tokens && (!high || size < above)) high = &need, above = size;
    }
    if (!low || !high) return std::nullopt;
    const double share = static_cast<double>(tokens - below) / (above - below);
    const auto mix = [&](double a, double b) { return a + (b - a) * share; };
    return Need{mix(low->model, high->model), mix(low->context, high->context), mix(low->compute, high->compute), mix(low->host, high->host)};
}

namespace {
/// What a setup takes, in the engine's own parts.
std::optional<Need> setup_need(const Table& table, const CachePlan& plan, bool cpu, int tokens, int blocks, const gguf::Tensors* tensors) {
    if (cpu) {
        if (const auto need = table.at("f16", true, -1, tokens)) return need;
        // Measured only on the graphics chip: all of it moves to system memory, with what the engine keeps there anyway.
        auto moved = table.at("f16", false, -1, tokens);
        if (moved) moved->model += std::exchange(moved->host, 0);
        return moved;
    }
    if (plan.experts_out == 0) {
        if (const auto need = table.at(plan.kv, false, plan.layers, tokens)) return need;
    }
    auto need = table.at(plan.kv, false, -1, tokens);
    if (!need) {
        need = table.at("f16", false, -1, tokens);
        if (need) need->context *= plan.scale();
    }
    if (need && plan.layers > 0 && blocks > 0) {
        const double share = std::min(1.0, static_cast<double>(plan.layers) / blocks);
        const double all = tensors ? tensors->chip() : 0;
        // Layers are not all the same size: the part on the chip weighs what those layers weigh.
        need->model *= all > 0 ? tensors->chip(plan.layers, blocks) / all : share;
        need->context *= share;
    }
    // Every layer is on the chip, and with it the conversation: only the experts of the first ones aren't.
    if (const double all = tensors ? tensors->chip() : 0; need && plan.experts_out > 0 && all > 0) need->model *= tensors->chip(-1, blocks, plan.experts_out) / all;
    return need;
}
}  // namespace

std::optional<double> Table::bytes(const CachePlan& plan, bool cpu, int tokens, int blocks, bool shared, const gguf::Tensors* tensors) const {
    const auto need = setup_need(*this, plan, cpu, tokens, blocks, tensors);
    return need ? std::optional<double>((need->model + need->context + need->compute + (shared && !cpu ? need->host : 0)) * kMiB) : std::nullopt;
}

Table Table::moved(double chip, double beside, double tied) const {
    Table other;
    for (const auto& [name, need] : figures) {
        Need own = need;
        if (starts_with(name, "cpu|")) own.model = std::max(0.0, own.model + chip - tied + beside);
        else own.model = std::max(0.0, own.model + chip), own.host = std::max(0.0, own.host + beside);
        other.figures[name] = own;
    }
    return other;
}

std::optional<double> Table::context_bytes(const CachePlan& plan, bool cpu, int tokens, int blocks) const {
    const auto need = setup_need(*this, plan, cpu, tokens, blocks, nullptr);
    return need ? std::optional<double>((need->context + need->compute) * kMiB) : std::nullopt;
}

std::optional<Need> parse(const std::string& output, bool cpu) {
    static const rx::regex row(R"(^\s*([A-Za-z_]+\d*)\s+(\d+)\s+(\d+)\s+(\d+)\s*$)");
    Need need;
    bool found = false;
    for (const std::string& line : split(output, '\n', false)) {
        rx::smatch match;
        if (line.size() > 200 || !rx::regex_match(line, match, row)) continue;
        const double model = std::stod(match[2].str()), context = std::stod(match[3].str()), compute = std::stod(match[4].str());
        if ((to_lower(match[1].str()) == "host") != cpu) {
            need.host += model + context + compute;
            continue;
        }
        need.model += model;
        need.context += context;
        need.compute += compute;
        found = true;
    }
    return found && need.model > 0 ? std::optional<Need>(need) : std::nullopt;
}

std::string tool(const std::string& server) {
    if (server.empty()) return "";
    std::error_code failure;
    // A link on the PATH leads to the folder the engine is really in.
    const fs::path real = fs::canonical(server, failure);
    for (const fs::path& folder : {fs::path(server).parent_path(), real.parent_path()}) {
        const std::string found = (folder / "llama-fit-params").string();
        if (!folder.empty() && ::access(found.c_str(), X_OK) == 0) return found;
    }
    return "";
}

std::vector<std::string> arguments(const std::string& tool, const std::string& model, const std::string& devices, const std::string& kv, bool cpu, int tokens) {
    std::vector<std::string> args = {tool, "-m", model, "-c", std::to_string(tokens), "-ngl", cpu ? "0" : "999", "-b", std::to_string(kPromptBatch), "-ub",
                                     std::to_string(cpu ? kCpuMicrobatch : kGpuMicrobatch), "--parallel", "1", "--device", cpu ? "none" : devices};
    if (!cpu && devices.find(',') == std::string::npos) args.insert(args.end(), {"--split-mode", "none"});
    CachePlan{cpu ? "f16" : kv, -1}.apply(args);
    // On the processor the engine rearranges some weights, and its printed lines leave those out. Asked not to, it counts them
    // all, and they weigh the same.
    if (cpu) args.push_back("--no-repack");
    args.insert(args.end(), {"--fit-print", "on"});
    return args;
}

std::vector<int> few_sizes(const MemoryProfile& profile) {
    const std::vector<int> steps = ladder_steps(profile);
    std::vector<int> sizes;
    for (int tokens : {steps.front(), 131072, steps.back()}) {
        if (tokens >= steps.front() && tokens <= steps.back() && std::find(sizes.begin(), sizes.end(), tokens) == sizes.end()) sizes.push_back(tokens);
    }
    return sizes;
}

std::shared_ptr<const Table> find(const std::string& model, const std::string& server, const std::string& devices, const fs::path& home) {
    return server.empty() ? nullptr : of(key_of(model, server, devices), home);
}

std::string hub_key(const std::string& shape, double bytes, const std::string& devices) {
    char size[32];
    std::snprintf(size, sizeof size, "%.0f", bytes);
    return sha256_hex("hub|2|" + shape + "|" + size + "|" + devices::backend(devices) + "|" + std::to_string(kPromptBatch) + "|" + std::to_string(devices.empty() ? kCpuMicrobatch : kGpuMicrobatch)).substr(0, 32);
}

void forget(const std::string& key, const fs::path& home) {
    std::lock_guard<std::mutex> guard(lock);
    load(home).erase(key);
    tables.erase(key);
    std::erase_if(asked, [&](const std::string& one) { return starts_with(one, key); });
}

std::shared_ptr<const Table> of(const std::string& key, const fs::path& home) {
    if (key.empty()) return nullptr;
    std::lock_guard<std::mutex> guard(lock);
    const json& all = load(home);
    // One table for each, built once: a card asks for it at every size.
    if (const auto known = tables.find(key); known != tables.end()) return known->second;
    if (!all.contains(key) || !all[key].is_object() || !all[key].contains("figures") || !all[key]["figures"].is_object()) return nullptr;
    auto table = std::make_shared<Table>();
    for (const auto& [name, row] : all[key]["figures"].items()) {
        if (row.is_array() && row.size() == 4 && std::all_of(row.begin(), row.end(), [](const json& n) { return n.is_number() && n >= 0; }))
            table->figures[name] = {row[0].get<double>(), row[1].get<double>(), row[2].get<double>(), row[3].get<double>()};
    }
    if (table->figures.empty()) return nullptr;
    tables[key] = table;
    return table;
}

bool measure(const std::string& model, const std::string& server, const std::string& devices, bool cpu, const std::vector<int>& sizes, const CancelToken& cancel, const fs::path& home) {
    return measure_as(tool(server).empty() ? "" : key_of(model, server, devices), model, server, devices, cpu, sizes, cancel, home);
}

bool measure_as(const std::string& key, const std::string& model, const std::string& server, const std::string& devices, bool cpu, const std::vector<int>& sizes, const CancelToken& cancel, const fs::path& home) {
    const std::string program = tool(server);
    if (key.empty() || program.empty() || (!cpu && devices.empty())) return false;
    bool fresh = false;
    for (int tokens : sizes) {
        const std::string name = Table::name("f16", cpu, -1, tokens);
        std::lock_guard<std::mutex> one(running);
        if (is_cancelled(cancel)) break;
        {
            std::lock_guard<std::mutex> guard(lock);
            const json& all = load(home);
            if ((all.contains(key) && all[key].is_object() && all[key].contains("figures") && all[key]["figures"].contains(name)) || !asked.insert(key + name).second) continue;
        }
        const auto need = parse(program_output(arguments(program, model, devices, "f16", cpu, tokens), std::chrono::seconds(20), true, cancel), cpu);
        std::lock_guard<std::mutex> guard(lock);
        if (is_cancelled(cancel)) {
            asked.erase(key + name);
            break;
        }
        if (!need) continue;
        // The command line may have written since: its figures are kept too.
        kept = json();
        json& all = load(home);
        tables.erase(key);
        if (!all.contains(key) || !all[key].is_object() || !all[key].contains("figures") || !all[key]["figures"].is_object()) all[key] = {{"figures", json::object()}};
        all[key]["at"] = std::time(nullptr);
        all[key]["figures"][name] = {need->model, need->context, need->compute, need->host};
        while (all.size() > 600) {
            auto oldest = all.begin();
            for (auto it = all.begin(); it != all.end(); ++it) {
                const auto at = [](const json& item) { return item.is_object() && item.contains("at") && item["at"].is_number() ? item["at"].get<double>() : 0.0; };
                if (at(*it) < at(*oldest)) oldest = it;
            }
            all.erase(oldest);
        }
        try {
            fs::create_directories(home);
            write_file_atomic(home / kFile, all.dump());
        } catch (const std::exception&) {
        }
        fresh = true;
    }
    return fresh;
}

}  // namespace mason::needs
