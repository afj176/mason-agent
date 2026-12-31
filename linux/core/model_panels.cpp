#include "model_panels.hpp"

#include <algorithm>
#include <cmath>

namespace mason::model_panels {

using models_view::gb_text;

// ---- files ---------------------------------------------------------------------------------------------------------

Job job_of(const UnfinishedDownload& download) {
    // One that another window or `mason` is downloading is on its way too.
    const auto state = download.running() ? Job::State::Downloading : download.problem.empty() ? Job::State::Paused : Job::State::Stopped;
    return {state, static_cast<double>(download.done()), static_cast<double>(download.total())};
}

News files_news(const std::vector<Job>& jobs) {
    double received = 0, total = 0;
    bool moving = false;
    for (const Job& job : jobs) {
        if (job.state == Job::State::Stopped) return {"Stopped", true};
        if (!job.coming()) continue;
        moving = true;
        received += job.received;
        total += job.total;
    }
    if (!moving) return {jobs.empty() ? "" : "Paused"};
    // Never 100% before it is done.
    return {std::to_string(total > 0 ? std::clamp(static_cast<int>(received / total * 100), 0, 99) : 0) + "%"};
}

std::string Held::text() const { return std::to_string(models) + (models == 1 ? " model" : " models") + (models ? " · " + gb_text(bytes) : ""); }

Held held(const std::vector<LocalModel>& models, const std::set<std::string>& companions, const fs::path& folder) {
    std::vector<const LocalModel*> own;
    for (const LocalModel& model : models) {
        if (!companions.count(model.path) && (folder.empty() || in_folder(model, folder))) own.push_back(&model);
    }
    Held sum;
    sum.models = static_cast<decltype(sum.models)>(own.size());
    sum.bytes = static_cast<double>(together(own));
    return sum;
}

std::string files_line(const Held& all, bool looking) { return all.models ? all.text() : looking ? "Looking for models…" : "No models yet"; }

double free_bytes(const fs::path& folder) {
    std::error_code failure;
    fs::path existing = folder;
    // A folder that isn't made yet is on the disk of the one it will be in.
    while (!fs::exists(existing, failure) && existing.has_parent_path() && existing != existing.parent_path()) existing = existing.parent_path();
    const auto space = fs::space(existing, failure);
    return failure ? -1 : static_cast<double>(space.available);
}

std::vector<double> runnable_sizes(const std::vector<LocalModel>& models, const std::set<std::string>& companions) {
    std::vector<double> sizes;
    for (const LocalModel& model : models) {
        if (model.startable() && !companions.count(model.path)) sizes.push_back(static_cast<double>(model.on_disk()));
    }
    return sizes;
}

Disk disk(double free, const std::vector<Job>& jobs, std::vector<double> sizes) {
    if (free < 0) return {};
    double coming = 0;
    for (const Job& job : jobs) coming += job.coming() ? std::max(0.0, job.total - job.received) : 0;
    const double left = free - coming;
    if (left < 0) return {gb_text(free) + " free on this disk", "Not enough room on this disk for this download", "It needs " + gb_text(-left) + " more."};
    Disk disk{gb_text(left) + " free on this disk" + (coming > 0 ? " when this is done" : ""), "", ""};
    if (sizes.empty()) return disk;
    std::sort(sizes.begin(), sizes.end());
    if (left < sizes[(sizes.size() - 1) / 2]) {
        disk.title = gb_text(left) + " left on this disk";
        disk.text = "Most of your models are bigger than that.";
    }
    return disk;
}

std::vector<Choice> to_choose(std::vector<Choice> models, const std::string& on_card) {
    models.erase(std::remove_if(models.begin(), models.end(), [&](const Choice& model) { return model.path == on_card; }), models.end());
    std::stable_sort(models.begin(), models.end(), [](const Choice& a, const Choice& b) { return a.context != b.context ? a.context > b.context : a.bytes > b.bytes; });
    if (models.size() > 2) models.resize(2);
    return models;
}

// ---- engine --------------------------------------------------------------------------------------------------------

Notice engine_notice(const Engine& engine) {
    if (engine.problem) return Notice::Graphics;
    if (engine.working) return Notice::Working;
    if (!engine.installed) return Notice::SetUp;
    return engine.update ? Notice::Update : Notice::None;
}

std::optional<model_card::Notice> graphics_notice(const MemoryReading& memory) {
    std::optional<model_card::Notice> notice = model_card::engine_notice(memory, false);
    if (!notice) return notice;
    notice->heading = "Not using your " + short_device_name(memory.chip->device);
    notice->text = "Models run on the processor.";
    if (notice->fix == model_card::Notice::Fix::GetVulkan) notice->button = "Fix it";
    return notice;
}

News engine_news(const Engine& engine) {
    switch (engine_notice(engine)) {
        case Notice::Graphics: return {"Fix", true};
        case Notice::Working: return {"Working…"};
        case Notice::SetUp: return {"Set up"};
        case Notice::Update: return {"Update", false, true};
        case Notice::None: break;
    }
    return {};
}

Beside engine_beside(const Engine& engine) {
    if (engine.working) return Beside::Cancel;
    if (engine.problem) return Beside::Slow;
    return engine.installed ? Beside::Working : Beside::None;
}

std::string engine_build(const std::string& runtime) {
    if (runtime.empty()) return "";
    const int build = llama::build_of(runtime);
    return (build > 0 ? "b" + std::to_string(build) + " · " : "") + llama::backend_of(runtime);
}

std::string engine_facts(const std::string& runtime, const std::optional<llama::Release>& update, std::time_t checked) {
    if (runtime.empty()) return "";
    const std::string stands = !llama::managed(runtime) ? "your own" : update ? update->tag + " is out" : checked ? "up to date" : "";
    return engine_build(runtime) + (stands.empty() ? "" : " · " + stands);
}

std::string checked_text(const std::string& runtime, std::time_t checked, std::time_t now) {
    if (checked <= 0 || !llama::managed(runtime)) return "";
    // Whole days on the calendar, not hours: last night is yesterday.
    const auto noon = [](std::time_t at) {
        std::tm day{};
        localtime_r(&at, &day);
        day.tm_hour = 12, day.tm_min = day.tm_sec = 0;
        day.tm_isdst = -1;
        return std::mktime(&day);
    };
    const long days = std::lround(std::difftime(noon(now), noon(checked)) / 86400);
    return days <= 0 ? "Checked today" : days == 1 ? "Checked yesterday" : "Checked " + std::to_string(days) + " days ago";
}

// ---- the terminal --------------------------------------------------------------------------------------------------

Line files_summary(const Held& all, const Disk& disk) { return {"Files · " + files_line(all, false), disk.title.empty() ? disk.foot : disk.title, !disk.title.empty()}; }

Line engine_summary(const std::string& runtime, const std::optional<llama::Release>& update, std::time_t checked, const std::optional<model_card::Notice>& problem) {
    if (runtime.empty()) return {"Engine", problem ? problem->heading : "llama.cpp isn't set up", problem.has_value()};
    if (problem) return {"Engine · llama.cpp " + engine_build(runtime), problem->heading, true};
    const std::string build = engine_build(runtime), facts = engine_facts(runtime, update, checked);
    return {"Engine · llama.cpp " + build, facts.size() > build.size() ? facts.substr(build.size() + std::string(" · ").size()) : "", false};
}

}  // namespace mason::model_panels
