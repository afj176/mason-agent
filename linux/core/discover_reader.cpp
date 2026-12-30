#include "discover_reader.hpp"
#include "rx.hpp"

#include <cmath>
#include <thread>

namespace mason::discover {

namespace {

const char* const kFields = "expand[]=pipeline_tag&expand[]=tags&expand[]=trendingScore&expand[]=baseModels&expand[]=downloads&expand[]=gated";
constexpr const char* kNoAnswer = "Hugging Face didn’t answer.";
constexpr const char* kBusy = "Hugging Face asked Mason to wait a few minutes.";
constexpr size_t kKeptShapes = 400, kMostJson = 24 * 1024 * 1024, kMostPage = 400 * 1024, kMostPicture = 1024 * 1024;

WebReply web_get(const std::string& url, double seconds, size_t most, const CancelToken& cancel) {
    std::map<std::string, std::string> headers;
    const HttpResponse response = http_send("GET", url, {}, "", seconds, most, &headers, cancel);
    return {response.status, response.body, headers["content-type"], headers["location"]};
}

std::string encoded(const std::string& text) {
    std::string out;
    char buffer[4];
    for (unsigned char c : text) {
        if (std::isalnum(c) || c == '-' || c == '_' || c == '.' || c == '~') out += static_cast<char>(c);
        else { std::snprintf(buffer, sizeof buffer, "%%%02X", c); out += buffer; }
    }
    return out;
}
std::string text_of(const json& item, const char* key) { return item.is_object() && item.contains(key) && item[key].is_string() ? item[key].get<std::string>() : ""; }
double number_of(const json& item, const char* key) { return item.is_object() && item.contains(key) && item[key].is_number() ? item[key].get<double>() : 0; }
/// The object under a key, or an empty one.
json object_of(const json& item, const char* key) { return item.is_object() && item.contains(key) && item[key].is_object() ? item[key] : json::object(); }
bool repository_name(const std::string& id) {
    static const rx::regex shaped(R"(^[A-Za-z0-9][\w.-]*/[A-Za-z0-9][\w.-]*$)");
    return id.size() < 200 && rx::regex_match(id, shaped) && id.find("..") == std::string::npos;
}

/// Runs `work` for each of `count` on up to `most` threads, and throws the first thing that went wrong.
void each(size_t count, size_t most, const std::function<void(size_t)>& work) {
    std::atomic<size_t> next = 0;
    std::atomic<bool> stop = false;
    std::exception_ptr failure;
    std::mutex failed;
    const auto run = [&] {
        for (size_t i; !stop && (i = next++) < count;) {
            try {
                work(i);
            } catch (...) {
                std::lock_guard<std::mutex> guard(failed);
                if (!failure) failure = std::current_exception();
                stop = true;
            }
        }
    };
    {
        std::vector<std::jthread> others;
        for (size_t i = 1; i < std::min(count, most); i++) others.emplace_back(run);
        run();
    }
    if (failure) std::rethrow_exception(failure);
}

std::vector<Score> scores_of(const json& entry) {
    std::vector<Score> scores;
    if (!entry.contains("evalResults") || !entry["evalResults"].is_array()) return scores;
    size_t read = 0;
    for (const json& result : entry["evalResults"]) {
        if (++read > 300) break;
        const json data = object_of(result, "data"), set = object_of(data, "dataset");
        if (!data.contains("value") || !data["value"].is_number() || text_of(set, "id").empty()) continue;
        scores.push_back({text_of(set, "id"), text_of(set, "task_id"), data["value"].get<double>(), result.contains("verified") && result["verified"] == true, utf8_prefix(text_of(data, "notes"), 300)});
    }
    return scores;
}

/// Models of one architecture, parameter count and declared context have the same layers, so what one file's header says
/// about memory holds for all of them: most fine-tunes cost no reading at all.
std::string shape_of(const Model& model) {
    return model.architecture.empty() || model.parameters <= 0 ? "" : model.architecture + "|" + std::to_string(model.parameters) + "|" + std::to_string(model.context);
}
json profile_json(const MemoryProfile& profile) {
    json saved = {{"weightBytes", profile.weight_bytes}, {"kvBytesPerToken", profile.kv_bytes_per_token}, {"workspaceBytes", profile.workspace_bytes}, {"workspacePerToken", profile.workspace_per_token},
                  {"maxContext", profile.max_context}, {"contextDeclared", profile.context_declared}, {"architecture", profile.architecture}, {"parameters", profile.parameters}, {"basis", profile.basis},
                  {"unknown", profile.unknown}, {"blocks", profile.blocks}, {"experts", profile.experts}, {"windowBytes", profile.window_bytes}, {"splits", profile.splits},
                  {"numbers", profile.numbers}, {"layerBits", profile.layer_bits}};
    if (profile.tensors) {
        const gguf::Tensors& own = *profile.tensors;
        saved["tensors"] = {{"host", own.host}, {"embedding", own.embedding}, {"rest", own.rest}, {"hasOutput", own.has_output}, {"even", own.even}, {"layers", own.layers}, {"squeezedBytes", own.squeezed_bytes}, {"experts", own.experts}};
    }
    if (const auto& ahead = profile.prediction) saved["prediction"] = {{"layers", ahead->layers}, {"weightBytes", ahead->weight_bytes}, {"kvBytesPerToken", ahead->kv_bytes_per_token}, {"hidden", ahead->hidden}};
    return saved;
}
MemoryProfile profile_from(const json& saved) {
    MemoryProfile profile;
    profile.weight_bytes = saved.at("weightBytes").get<double>();
    profile.kv_bytes_per_token = saved.value("kvBytesPerToken", 0.0);
    profile.workspace_bytes = saved.value("workspaceBytes", 0.0);
    profile.workspace_per_token = saved.value("workspacePerToken", 0.0);
    profile.max_context = saved.value("maxContext", 4096);
    profile.context_declared = saved.value("contextDeclared", false);
    profile.architecture = saved.value("architecture", "");
    profile.parameters = saved.value("parameters", int64_t{0});
    profile.basis = saved.value("basis", "");
    profile.unknown = saved.value("unknown", "");
    profile.blocks = saved.value("blocks", 0);
    profile.experts = saved.value("experts", false);
    profile.window_bytes = saved.value("windowBytes", 0.0);
    profile.splits = saved.value("splits", true);
    profile.numbers = saved.value("numbers", 0.0);
    profile.layer_bits = saved.value("layerBits", 0.0);
    if (saved.contains("tensors")) {
        const json& own = saved["tensors"];
        gguf::Tensors tensors;
        tensors.host = own.value("host", 0.0);
        tensors.embedding = own.value("embedding", 0.0);
        tensors.rest = own.value("rest", 0.0);
        tensors.has_output = own.value("hasOutput", false);
        tensors.even = own.value("even", false);
        tensors.layers = own.value("layers", std::vector<double>{});
        tensors.squeezed_bytes = own.value("squeezedBytes", 0.0);
        tensors.experts = own.value("experts", std::vector<double>{});
        profile.tensors = std::move(tensors);
    }
    if (saved.contains("prediction")) {
        const json& ahead = saved["prediction"];
        profile.prediction = Prediction{ahead.value("layers", 0), ahead.value("weightBytes", 0.0), ahead.value("kvBytesPerToken", 0.0), ahead.value("hidden", 0.0)};
    }
    return profile;
}

/// A maker's id as the name of a file: nothing that could leave the folder.
bool file_safe(const std::string& maker) {
    static const rx::regex shaped(R"(^[\w-][\w.-]{0,95}$)");
    return rx::regex_match(maker, shaped);
}
/// Hugging Face's own hosts, over HTTPS and with nothing before the name.
bool own_host(const std::string& url) {
    static const rx::regex shaped(R"(^https://([A-Za-z0-9-]+\.)*(huggingface\.co|hf\.co)$)", rx::regex::icase);
    return rx::regex_match(url.substr(0, url.find('/', 8)), shaped);
}

}  // namespace

class Reader::Turn {
public:
    Turn(Reader& reader, const CancelToken& cancel) : reader_(reader) {
        std::unique_lock<std::mutex> guard(reader_.lock_);
        while (reader_.asking_ >= 6) {
            check_cancel(cancel);
            reader_.freed_.wait_for(guard, std::chrono::milliseconds(50));
        }
        check_cancel(cancel);
        reader_.asking_++;
    }
    ~Turn() {
        {
            std::lock_guard<std::mutex> guard(reader_.lock_);
            reader_.asking_--;
        }
        reader_.freed_.notify_all();
    }
    Turn(const Turn&) = delete;
    Turn& operator=(const Turn&) = delete;

private:
    Reader& reader_;
};

Reader::Reader(fs::path home, WebGet get, RangeRequest header) : home_(std::move(home)), get_(get ? std::move(get) : WebGet(web_get)), header_(std::move(header)) {}

// ---- asking ---------------------------------------------------------------------------------------------------------

std::optional<json> Reader::ask(const std::string& path, Budget& budget, const CancelToken& cancel) {
    if (!budget.take()) return std::nullopt;
    const Turn turn(*this, cancel);
    if (budget.stopped) return std::nullopt;
    try {
        const WebReply reply = get_("https://huggingface.co/api/" + replace_all(path, "[]", "%5B%5D"), 45, kMostJson, cancel);
        if (reply.status == 429) budget.stopped = true;
        // That something isn't there, or isn't open, is an answer.
        if (reply.status != 200 && reply.status != 401 && reply.status != 403 && reply.status != 404) budget.missed = true;
        if (reply.status != 200) return std::nullopt;
        json read = outside_json(reply.body);
        if (read.is_discarded()) budget.missed = true;
        return read.is_discarded() ? std::nullopt : std::optional(std::move(read));
    } catch (const Cancelled&) {
        throw;
    } catch (const std::exception&) {
        budget.missed = true;
        return std::nullopt;
    }
}

std::optional<Reader::Entry> Reader::read_entry(const json& item) {
    Entry entry;
    entry.id = text_of(item, "id");
    if (!repository_name(entry.id)) return std::nullopt;
    if (const json from = object_of(item, "baseModels"); from.contains("models") && from["models"].is_array()) {
        Parent made{text_of(from, "relation"), {}};
        for (const json& up : from["models"]) {
            if (const std::string id = text_of(up, "id"); repository_name(id)) made.models.push_back(id);
        }
        entry.made = std::move(made);
    }
    if (item.contains("tags") && item["tags"].is_array()) {
        for (const json& tag : item["tags"]) {
            if (tag.is_string()) entry.tags.push_back(tag.get<std::string>());
        }
    }
    entry.task = text_of(item, "pipeline_tag");
    entry.trending = number_of(item, "trendingScore");
    entry.downloads = static_cast<int64_t>(number_of(item, "downloads"));
    entry.gated = item.contains("gated") && (item["gated"].is_string() || item["gated"] == true);
    entry.entry = item;
    return entry;
}

std::vector<Reader::Entry> Reader::list(const std::string& query, Budget& budget, const CancelToken& cancel) {
    std::vector<Entry> entries;
    const std::optional<json> found = ask("models?direction=-1&" + query, budget, cancel);
    if (!found || !found->is_array()) return entries;
    for (const json& item : *found) {
        if (auto entry = read_entry(item)) entries.push_back(std::move(*entry));
    }
    return entries;
}

/// One repository, asked for once while Mason is open; one that couldn't be read is asked for again.
std::shared_ptr<const Reader::Entry> Reader::one(const std::string& id, Budget& budget, const CancelToken& cancel) {
    if (!repository_name(id)) return nullptr;
    const std::string key = to_lower(id);
    std::shared_ptr<Slot> slot;
    {
        std::unique_lock<std::mutex> guard(lock_);
        while (!slot) {
            const auto [item, fresh] = entries_.try_emplace(key);
            if (fresh) {
                slot = item->second = std::make_shared<Slot>();
                break;
            }
            // Someone else is reading it: wait for theirs. When that one was cancelled, it is this one's turn.
            const std::shared_ptr<Slot> other = item->second;
            while (!other->done) {
                check_cancel(cancel);
                freed_.wait_for(guard, std::chrono::milliseconds(50));
            }
            if (other->entry) return other->entry;
            if (!other->cancelled) return nullptr;
        }
    }
    const auto finish = [&](std::shared_ptr<const Entry> entry, bool cancelled) {
        {
            std::lock_guard<std::mutex> guard(lock_);
            if (!entry) entries_.erase(key);
            slot->entry = std::move(entry);
            slot->cancelled = cancelled;
            slot->done = true;
        }
        freed_.notify_all();
    };
    try {
        const std::optional<json> read = ask("models/" + id + "?" + kFields + "&expand[]=createdAt&expand[]=childrenModelCount&expand[]=evalResults&expand[]=safetensors&expand[]=cardData", budget, cancel);
        std::shared_ptr<const Entry> entry;
        if (read && read->is_object()) {
            if (auto own = read_entry(*read)) entry = std::make_shared<const Entry>(std::move(*own));
        }
        finish(entry, false);
        return entry;
    } catch (...) {
        finish(nullptr, true);
        throw;
    }
}

std::string Reader::page(const std::string& id, Budget& budget, const CancelToken& cancel) {
    const Turn turn(*this, cancel);
    try {
        const WebReply reply = get_("https://huggingface.co/" + id + "/raw/main/README.md", 30, kMostPage, cancel);
        if (reply.status != 200 && reply.status != 401 && reply.status != 403 && reply.status != 404) budget.missed = true;
        return reply.status == 200 ? reply.body : "";
    } catch (const Cancelled&) {
        throw;
    } catch (const std::exception&) {
        budget.missed = true;
        return "";
    }
}

// ---- models ---------------------------------------------------------------------------------------------------------

/// Groups repositories under their models: the model's id and the trending score of everything under it, in the order found.
std::vector<std::pair<std::string, double>> Reader::group(const std::vector<Entry>& found, const std::vector<std::string>& words, Budget& budget, const CancelToken& cancel) {
    std::vector<std::string> roots(found.size());
    each(found.size(), 6, [&](size_t i) {
        const Entry& entry = found[i];
        if (!chats(entry.task) || helper(entry.id, entry.tags)) return;
        roots[i] = root(entry.id, entry.made, [&](const std::string& id) -> std::optional<Parent> {
            const auto up = one(id, budget, cancel);
            return up ? up->made : std::nullopt;
        }, words);
    });
    std::vector<std::pair<std::string, double>> groups;
    for (size_t i = 0; i < found.size(); i++) {
        if (roots[i].empty()) continue;
        // The model's own score counts too; it is added when the model is read.
        const double trending = to_lower(found[i].id) == to_lower(roots[i]) ? 0 : found[i].trending;
        const auto own = std::find_if(groups.begin(), groups.end(), [&](const auto& item) { return to_lower(item.first) == to_lower(roots[i]); });
        if (own == groups.end()) groups.push_back({roots[i], trending});
        else own->second += trending;
    }
    return groups;
}

/// Everything Discover shows about a model. Nothing when Hugging Face doesn't have it.
std::optional<Model> Reader::fill(const std::string& id, double trending, Budget& budget, const CancelToken& cancel) {
    {
        std::lock_guard<std::mutex> guard(lock_);
        if (const auto known = models_.find(to_lower(id)); known != models_.end()) {
            Model model = known->second;
            model.trending = std::max(model.trending, trending);
            return model;
        }
    }
    const std::shared_ptr<const Entry> entry = one(id, budget, cancel);
    if (!entry) return std::nullopt;
    const std::vector<Entry> copies = list("limit=20&sort=downloads&filter=gguf&filter=" + encoded("base_model:quantized:" + id) + "&expand[]=downloads&expand[]=gated&expand[]=tags&expand[]=pipeline_tag&expand[]=gguf", budget, cancel);
    const std::string card = page(id, budget, cancel);
    std::vector<std::pair<std::string, bool>> made;
    for (const Entry& copy : copies) made.push_back({copy.id, copy.gated});
    std::string from = build_of(id, made);
    if (from.empty() && std::any_of(entry->tags.begin(), entry->tags.end(), [](const std::string& tag) { return to_lower(tag) == "gguf"; })) from = entry->id;
    // What the file declares: the listing brought it for a copy, and a model that is itself a GGUF is asked for it.
    json declared = nullptr;
    for (const Entry& copy : copies) {
        if (copy.id == from) declared = copy.entry;
    }
    std::optional<HubRepository> build;
    if (!from.empty()) {
        if (declared.is_null()) declared = ask("models/" + from + "?expand[]=gguf&expand[]=pipeline_tag&expand[]=tags", budget, cancel).value_or(json(nullptr));
        if (const auto info = ask("models/" + from + "?blobs=true", budget, cancel)) {
            try {
                build = hub_repository(from, *info, declared);
            } catch (const Error&) {
                // It names no commit: there is nothing to download.
            }
        }
    }
    const DeclaredAbilities file = abilities::parse_hub(declared), told = abilities::parse_hub(entry->entry);
    const json children = object_of(entry->entry, "childrenModelCount");
    Model model;
    model.id = entry->id;
    model.task = entry->task;
    model.trending = trending + entry->trending;
    // Most people get a build, not the original.
    model.downloads = entry->downloads;
    for (const Entry& copy : copies) model.downloads += to_lower(copy.id) == to_lower(entry->id) ? 0 : copy.downloads;
    model.license = text_of(object_of(entry->entry, "cardData"), "license");
    model.created = parse_time(text_of(entry->entry, "createdAt"));
    model.parameters = static_cast<int64_t>(number_of(object_of(entry->entry, "safetensors"), "total"));
    if (model.parameters <= 0) model.parameters = told.parameters > 0 ? told.parameters : file.parameters;
    model.builds = static_cast<int>(number_of(children, "quantized"));
    model.fine_tunes = static_cast<int>(number_of(children, "finetune"));
    model.add_ons = static_cast<int>(number_of(children, "adapter"));
    model.speed_helpers = static_cast<int>(number_of(children, "drafter"));
    model.words = words(card, entry->id);
    model.scores = scores_of(entry->entry);
    model.tools = file.tool_calls ? file.tool_calls : told.tool_calls;
    if (!text_of(object_of(declared, "gguf"), "chat_template").empty()) model.thinks = file.thinks();
    // Files with no image reader can't read images here, whatever the maker's page says.
    model.images = build ? std::optional(build->projector().has_value() && told.vision != false) : told.vision;
    model.audio = told.audio;
    model.context = file.context_train > 0 ? file.context_train : told.context_train;
    model.architecture = file.architecture;
    model.build = whole_model(std::move(build), model.parameters);
    if (budget.whole() && (model.build || from.empty())) {
        std::lock_guard<std::mutex> guard(lock_);
        models_[to_lower(model.id)] = model;
    }
    return model;
}

std::vector<Model> Reader::fill_all(const std::vector<std::pair<std::string, double>>& ids, Budget& budget, const CancelToken& cancel) {
    std::vector<std::optional<Model>> filled(ids.size());
    each(ids.size(), 6, [&](size_t i) { filled[i] = fill(ids[i].first, ids[i].second, budget, cancel); });
    std::vector<Model> models;
    std::set<std::string> seen;
    for (auto& model : filled) {
        if (model && seen.insert(to_lower(model->id)).second) models.push_back(std::move(*model));
    }
    return models;
}

// ---- the day's list -------------------------------------------------------------------------------------------------

std::optional<Day> Reader::saved() {
    std::error_code problem;
    if (!fs::exists(home_ / kCacheFile, problem)) return std::nullopt;
    try {
        std::optional<Day> day = day_from(json::parse(read_file(home_ / kCacheFile)));
        if (day) {
            std::lock_guard<std::mutex> guard(lock_);
            makers_.insert(day->makers.begin(), day->makers.end());
        }
        return day;
    } catch (const std::exception&) {
        return std::nullopt;
    }
}

Day Reader::day(const CancelToken& cancel) {
    Budget budget(kDayRequests);
    const std::vector<Entry> found = list(std::string("limit=100&sort=trendingScore&filter=gguf&") + kFields, budget, cancel);
    if (found.empty()) {
        if (budget.stopped) throw HubBusy(kBusy);
        throw Error(kNoAnswer);
    }
    std::vector<std::pair<std::string, double>> groups = group(found, {}, budget, cancel);
    std::stable_sort(groups.begin(), groups.end(), [](const auto& a, const auto& b) { return a.second > b.second; });
    if (groups.size() > kDayModels) groups.resize(kDayModels);
    Day day;
    day.models = fill_all(groups, budget, cancel);
    if (day.models.empty()) throw Error(kNoAnswer);
    // Only benchmarks two models share can be the day's coding score, so only their pages are read.
    std::map<std::string, int> shared;
    for (const Model& model : day.models) {
        std::set<std::string> sets;
        for (const Score& own : model.scores) sets.insert(own.dataset);
        for (const std::string& set : sets) shared[set]++;
    }
    std::vector<std::string> sets;
    for (const auto& [set, times] : shared) {
        if (times > 1 && repository_name(set)) sets.push_back(set);
    }
    std::stable_sort(sets.begin(), sets.end(), [&](const std::string& a, const std::string& b) { return shared[a] > shared[b]; });
    if (sets.size() > 12) sets.resize(12);
    std::vector<json> pages(sets.size());
    each(sets.size(), 6, [&](size_t i) { pages[i] = ask("datasets/" + sets[i], budget, cancel).value_or(json(nullptr)); });
    const auto page_of = [&](const std::string& set) {
        const auto at = std::find(sets.begin(), sets.end(), set);
        return at == sets.end() ? json(nullptr) : pages[static_cast<size_t>(at - sets.begin())];
    };
    day.coding_key = coding_key(day.models, [&](const std::string& set) {
        std::vector<std::string> tags;
        const json about = page_of(set);
        if (!about.is_object() || !about.contains("tags") || !about["tags"].is_array()) return tags;
        for (const json& tag : about["tags"]) {
            if (tag.is_string()) tags.push_back(tag.get<std::string>());
        }
        return tags;
    });
    if (!day.coding_key.empty()) {
        const std::string name = text_of(object_of(page_of(day.coding_key.substr(0, day.coding_key.find('|'))), "cardData"), "pretty_name");
        if (utf8_length(name) < 40) day.coding_name = name;
    }
    std::set<std::string> names;
    for (const Model& model : day.models) {
        for (const std::string& name : {model.maker(), model.build_maker()}) {
            if (!name.empty()) names.insert(name);
        }
    }
    const std::vector<std::string> wanted(names.begin(), names.end());
    each(wanted.size(), 6, [&](size_t i) { read_maker(wanted[i], budget, cancel); });
    day.makers = makers();
    day.at = std::time(nullptr);
    try {
        fs::create_directories(home_);
        write_file_atomic(home_ / kCacheFile, to_json(day).dump(-1, ' ', false, json::error_handler_t::replace));
    } catch (const std::exception&) {
        // Without the file the list is read again next time.
    }
    return day;
}

// ---- search and one model -------------------------------------------------------------------------------------------

namespace {
/// What Hugging Face is asked for. The other filters are judged here, so searches that differ only in those share an answer.
std::string asked_for(const Ask& ask) {
    if (!ask.repository.empty()) return to_lower("repository " + ask.repository);
    if (!ask.name.empty() || !ask.maker.empty()) return to_lower("name " + ask.name + "|" + ask.maker);
    return std::string("kind ") + (ask.audio ? "audio" : ask.images ? "images" : "") + "|" + (ask.under_gb ? std::to_string(*ask.under_gb) : "");
}
std::mutex searches_lock;
}  // namespace

std::vector<Reader::Kept> Reader::kept_searches() const {
    std::vector<Kept> kept;
    std::error_code problem;
    if (!fs::exists(home_ / kSearchFile, problem)) return kept;
    try {
        for (const json& one : json::parse(read_file(home_ / kSearchFile))) {
            if (auto answer = day_from(one.at("answer"))) kept.push_back({one.at("asked").get<std::string>(), std::move(*answer)});
        }
    } catch (const std::exception&) {
        kept.clear();
    }
    return kept;
}

void Reader::keep_search(const std::string& asked, const std::vector<Model>& models) {
    Day answer;
    answer.at = std::time(nullptr);
    answer.models = models;
    for (const Model& own : models) {
        for (const std::string& name : {own.maker(), own.build_maker()}) {
            if (const auto about = maker_of(name)) answer.makers[to_lower(name)] = *about;
        }
    }
    std::lock_guard<std::mutex> guard(searches_lock);
    json saved = json::array({{{"asked", asked}, {"answer", to_json(answer)}}});
    for (const Kept& other : kept_searches()) {
        if (other.asked != asked && saved.size() < kSearchesKept) saved.push_back({{"asked", other.asked}, {"answer", to_json(other.answer)}});
    }
    try {
        fs::create_directories(home_);
        write_file_atomic(home_ / kSearchFile, saved.dump(-1, ' ', false, json::error_handler_t::replace));
    } catch (const std::exception&) {
        // Without the file the search is asked again.
    }
}

std::vector<Model> Reader::search(const Ask& ask_for, const Day* day, const CancelToken& cancel) {
    const std::string asked = asked_for(ask_for);
    std::optional<Kept> kept;
    for (Kept& one : kept_searches()) {
        if (one.asked == asked) kept = std::move(one);
    }
    // Without a name the answer leaves out what the day's list had, so it goes with that list.
    const bool of_the_day = starts_with(asked, "kind ");
    const auto answer = [&] {
        std::vector<Model> models;
        if (of_the_day && day) models = day->models;
        for (const Model& own : kept->answer.models) {
            if (std::none_of(models.begin(), models.end(), [&](const Model& other) { return to_lower(other.id) == to_lower(own.id); })) models.push_back(own);
        }
        std::lock_guard<std::mutex> guard(lock_);
        for (const Model& own : kept->answer.models) models_.try_emplace(to_lower(own.id), own);
        makers_.insert(kept->answer.makers.begin(), kept->answer.makers.end());
        return models;
    };
    if (kept) {
        const std::time_t age = std::time(nullptr) - kept->answer.at;
        if (age >= 0 && age < kSearchFresh && !(of_the_day && day && day->at > kept->answer.at)) return answer();
    }
    try {
        return ask_hub(ask_for, day, asked, cancel);
    } catch (const Cancelled&) {
        throw;
    } catch (const Error&) {
        if (kept) return answer();
        throw;
    }
}

std::vector<Model> Reader::ask_hub(const Ask& ask_for, const Day* day, const std::string& asked, const CancelToken& cancel) {
    Budget budget(120);
    // Only a whole answer is kept: one with something missing is asked for again.
    const auto keep_whole = [&](const std::vector<Model>& all, size_t wanted) {
        {
            std::lock_guard<std::mutex> guard(lock_);
            if (all.size() < wanted || !budget.whole() || !std::all_of(all.begin(), all.end(), [&](const Model& own) { return models_.count(to_lower(own.id)) > 0; })) return;
        }
        keep_search(asked, all);
    };
    if (!ask_for.repository.empty()) {
        std::optional<Model> exact = model(ask_for.repository, budget, cancel);
        if (!exact) return {};
        keep_whole({*exact}, 1);
        return {std::move(*exact)};
    }
    const std::string& name = ask_for.name;
    const std::string query = std::string("&") + kFields + (name.empty() ? "" : "&search=" + encoded(name));
    std::vector<Entry> found;
    const bool named_or_maker = !name.empty() || !ask_for.maker.empty();
    if (!ask_for.maker.empty()) {
        found = list("limit=40&sort=trendingScore&author=" + encoded(ask_for.maker) + query, budget, cancel);
    } else if (!name.empty()) {
        // What people get most, and what is new: a model from this week has few downloads yet.
        std::vector<Entry> both[2];
        each(2, 2, [&](size_t i) { both[i] = list((i == 0 ? "limit=50&sort=downloads&filter=gguf" : "limit=20&sort=trendingScore&filter=gguf") + query, budget, cancel); });
        std::set<std::string> seen;
        const auto take = [&](const std::vector<Entry>& from, size_t begin, size_t end) {
            for (size_t i = begin; i < std::min(end, from.size()); i++) {
                if (seen.insert(from[i].id).second) found.push_back(from[i]);
            }
        };
        take(both[0], 0, 8);
        take(both[1], 0, 8);
        take(both[0], 8, both[0].size());
        take(both[1], 8, both[1].size());
    } else {
        const std::string kind = ask_for.audio ? "&pipeline_tag=any-to-any" : ask_for.images ? "&pipeline_tag=image-text-to-text" : "";
        // About two billion parameters to a gigabyte at the smaller sizes; the real files are judged afterwards.
        const std::string size = ask_for.under_gb ? "&num_parameters=" + encoded("max:" + std::to_string(std::max(1, static_cast<int>(std::ceil(*ask_for.under_gb * 2)))) + "B") : "";
        found = list("limit=60&sort=trendingScore&filter=gguf" + kind + size + query, budget, cancel);
    }
    if (found.empty() && (named_or_maker || !day)) {
        if (!budget.stopped && !ask("models?limit=1", budget, cancel) && !budget.stopped) throw Error(kNoAnswer);
        if (budget.stopped) throw HubBusy(kBusy);
    }
    std::vector<Model> models;
    if (day) {
        if (!named_or_maker) models = day->models;
        std::lock_guard<std::mutex> guard(lock_);
        for (const Model& own : day->models) models_.try_emplace(to_lower(own.id), own);
    }
    // The search's own order holds: a group stands where its first repository does.
    std::vector<std::pair<std::string, double>> groups = group(found, split(name, ' ', false), budget, cancel);
    std::erase_if(groups, [&](const auto& item) { return std::any_of(models.begin(), models.end(), [&](const Model& own) { return to_lower(own.id) == to_lower(item.first); }); });
    if (groups.size() > (named_or_maker ? 14U : 8U)) groups.resize(named_or_maker ? 14 : 8);
    std::vector<Model> filled = fill_all(groups, budget, cancel);
    std::set<std::string> names;
    for (const Model& own : filled) names.insert(own.maker());
    const std::vector<std::string> wanted(names.begin(), names.end());
    each(wanted.size(), 6, [&](size_t i) { read_maker(wanted[i], budget, cancel); });
    if (!found.empty()) keep_whole(filled, groups.size());
    std::move(filled.begin(), filled.end(), std::back_inserter(models));
    return models;
}

std::optional<Model> Reader::model(const std::string& id, const CancelToken& cancel) {
    Budget budget(30);
    return model(id, budget, cancel);
}
std::optional<Model> Reader::model(const std::string& id, Budget& budget, const CancelToken& cancel) {
    std::shared_ptr<const Entry> entry = one(id, budget, cancel);
    if (!entry) {
        if (budget.stopped) throw HubBusy(kBusy);
        return std::nullopt;
    }
    // Only from a build to what it is a build of: a fine-tune that was asked for stays itself.
    for (int step = 0; step < 6 && entry->made && entry->made->relation == "quantized" && entry->made->models.size() == 1 && to_lower(entry->made->models.front()) != to_lower(entry->id); step++) {
        const auto above = one(entry->made->models.front(), budget, cancel);
        if (!above) break;
        entry = above;
    }
    std::optional<Model> found = fill(entry->id, 0, budget, cancel);
    if (found) {
        read_maker(found->maker(), budget, cancel);
        read_maker(found->build_maker(), budget, cancel);
    }
    return found;
}

HubRepository Reader::build(const std::string& id, const CancelToken& cancel) {
    Budget budget(2);
    const std::optional<json> info = repository_name(id) ? ask("models/" + id + "?blobs=true", budget, cancel) : std::nullopt;
    if (budget.stopped) throw HubBusy(kBusy);
    if (!info) throw Error("Its files couldn’t be read.");
    return hub_repository(id, *info, ask("models/" + id + "?expand[]=gguf&expand[]=pipeline_tag&expand[]=tags", budget, cancel).value_or(json(nullptr)));
}

std::vector<Reader::Made> Reader::made_from(const std::string& id, const std::string& kind, const CancelToken& cancel) {
    Budget budget(2);
    std::vector<Made> made;
    if (!repository_name(id)) return made;
    for (const Entry& entry : list("limit=60&sort=downloads&expand[]=downloads&expand[]=tags&filter=" + encoded("base_model:" + kind + ":" + id), budget, cancel))
        made.push_back({entry.id, entry.downloads, std::find(entry.tags.begin(), entry.tags.end(), "gguf") != entry.tags.end()});
    return made;
}

// ---- what models need -----------------------------------------------------------------------------------------------

/// With the lock held.
void Reader::read_shapes() {
    if (std::exchange(shapes_read_, true)) return;
    std::error_code problem;
    if (!fs::exists(home_ / kShapesFile, problem)) return;
    try {
        for (const json& saved : json::parse(read_file(home_ / kShapesFile))) {
            const json& profile = saved.at("profile");
            // One kept before its experts were counted is read again.
            if (profile.contains("tensors") && !profile["tensors"].contains("experts")) continue;
            Shape shape{saved.value("bytes", 0.0), profile_from(profile)};
            if (shape.bytes > 0) shapes_.push_back({saved.value("shape", ""), std::move(shape)});
        }
    } catch (const std::exception&) {
        // They are read again from the files' headers.
    }
}

std::optional<MemoryProfile> Reader::known(const Model& model, const HubBuild& build) {
    const std::string key = shape_of(model);
    if (key.empty() || !model.build) return std::nullopt;
    Shape shape;
    {
        std::lock_guard<std::mutex> guard(lock_);
        read_shapes();
        const auto found = std::find_if(shapes_.begin(), shapes_.end(), [&](const auto& item) { return item.first == key; });
        if (found == shapes_.end()) return std::nullopt;
        shape = found->second;
    }
    return hub::scaled(std::move(shape.profile), shape.bytes, build, model.build->projector());
}

void Reader::learn(const std::vector<Model>& wanted, size_t most, const std::function<void()>& changed, const CancelToken& cancel) {
    std::vector<const Model*> unknown;
    {
        std::lock_guard<std::mutex> guard(lock_);
        read_shapes();
        std::set<std::string> seen;
        for (const auto& [key, shape] : shapes_) seen.insert(key);
        for (const Model& model : wanted) {
            const std::string key = shape_of(model);
            if (unknown.size() < most && model.build && !model.build->gated && !key.empty() && seen.insert(key).second) unknown.push_back(&model);
        }
    }
    if (unknown.empty()) return;
    std::atomic<bool> learned = false;
    std::exception_ptr stopped;
    try {
        each(unknown.size(), 3, [&](size_t i) {
            const Model& model = *unknown[i];
            const std::vector<HubBuild> builds = runnable(model.build);
            if (builds.empty()) return;
            try {
                hub::Header header = hub::read(*model.build, builds.front(), cancel, downloads::Source(), header_);
                {
                    std::lock_guard<std::mutex> guard(lock_);
                    shapes_.push_back({shape_of(model), Shape{header.bytes, std::move(header.profile)}});
                }
                learned = true;
                if (changed) changed();
            } catch (const Cancelled&) {
                throw;
            } catch (const std::exception&) {
                // This one keeps the estimate from its size.
            }
        });
    } catch (...) {
        stopped = std::current_exception();
    }
    if (learned) {
        json saved = json::array();
        {
            std::lock_guard<std::mutex> guard(lock_);
            for (size_t i = shapes_.size() > kKeptShapes ? shapes_.size() - kKeptShapes : 0; i < shapes_.size(); i++) saved.push_back({{"shape", shapes_[i].first}, {"bytes", shapes_[i].second.bytes}, {"profile", profile_json(shapes_[i].second.profile)}});
        }
        try {
            fs::create_directories(home_);
            write_file_atomic(home_ / kShapesFile, saved.dump(-1, ' ', false, json::error_handler_t::replace));
        } catch (const std::exception&) {
        }
    }
    if (stopped) std::rethrow_exception(stopped);
}

// ---- makers ---------------------------------------------------------------------------------------------------------

std::optional<Maker> Reader::maker_of(const std::string& id) {
    std::lock_guard<std::mutex> guard(lock_);
    const auto found = makers_.find(to_lower(id));
    return found == makers_.end() ? std::nullopt : std::optional(found->second);
}
std::map<std::string, Maker> Reader::makers() {
    std::lock_guard<std::mutex> guard(lock_);
    return makers_;
}

void Reader::read_maker(const std::string& id, Budget& budget, const CancelToken& cancel) {
    static const rx::regex firm(R"(,? (Inc|Ltd|LLC|GmbH)\.?$)");
    if (!file_safe(id) || maker_of(id)) return;
    std::optional<json> about = ask("organizations/" + id + "/overview", budget, cancel);
    if (!about) about = ask("users/" + id + "/overview", budget, cancel);
    if (!about) return;
    const std::string name = text_of(*about, "fullname");
    std::lock_guard<std::mutex> guard(lock_);
    makers_[to_lower(id)] = {name.empty() || utf8_length(name) >= 60 ? id : rx::regex_replace(name, firm, ""), text_of(*about, "avatarUrl")};
}

std::string Reader::kept_picture(const std::string& maker) const {
    if (!file_safe(maker)) return "";
    const fs::path file = home_ / kPictureFolder / (to_lower(maker) + ".img");
    std::error_code problem;
    return fs::exists(file, problem) ? file.string() : "";
}

std::string Reader::picture(const std::string& maker, const CancelToken& cancel) {
    const std::string here = kept_picture(maker);
    const std::optional<Maker> about = maker_of(maker);
    if (!file_safe(maker) || !about || about->picture.empty()) return here;
    const fs::path file = home_ / kPictureFolder / (to_lower(maker) + ".img");
    std::error_code problem;
    if (!here.empty() && fs::file_time_type::clock::now() - fs::last_write_time(file, problem) < std::chrono::hours(24 * 30)) return here;
    try {
        std::string url = about->picture;
        for (int hop = 0; hop < 6; hop++) {
            // Pictures come only from Hugging Face's own hosts, also after a redirect.
            if (!own_host(url)) return here;
            WebReply reply;
            {
                const Turn turn(*this, cancel);
                reply = get_(url, 30, kMostPicture, cancel);
            }
            if (reply.status >= 300 && reply.status < 400 && !reply.location.empty()) {
                url = reply.location[0] == '/' ? url.substr(0, url.find('/', 8)) + reply.location : reply.location;
                continue;
            }
            if (reply.status != 200 || !starts_with(to_lower(reply.type), "image/") || reply.body.empty()) return here;
            fs::create_directories(file.parent_path());
            write_file_atomic(file, reply.body);
            return file.string();
        }
    } catch (const Cancelled&) {
        throw;
    } catch (const std::exception&) {
        // The picture that is here stays, else the first letter stands in for it.
    }
    return here;
}

}  // namespace mason::discover
