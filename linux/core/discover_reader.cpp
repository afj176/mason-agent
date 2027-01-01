#include "discover_reader.hpp"
#include "rx.hpp"

#include <cmath>
#include <thread>

namespace mason::discover {

namespace {

const char* const kFields = "expand[]=pipeline_tag&expand[]=tags&expand[]=trendingScore&expand[]=baseModels&expand[]=downloads&expand[]=gated";
constexpr const char* kNoAnswer = "Hugging Face didn’t answer.";
constexpr const char* kBusy = "Hugging Face asked Mason to wait a few minutes.";
/// Up to which wait something that got no answer is worth asking for once more.
constexpr std::chrono::seconds kPatient{20};
constexpr std::time_t kShapeFresh = 30 * 24 * 3600;
constexpr size_t kKeptShapes = 400, kKeptBuilds = 60, kMostJson = 24 * 1024 * 1024, kMostPage = 400 * 1024, kMostPicture = 1024 * 1024;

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

json weights_json(const BuildWeights& weights) { return {{"chip", weights.chip}, {"host", weights.host}, {"tied", weights.tied}, {"ahead", weights.ahead}, {"layerBits", weights.layer_bits}}; }
BuildWeights weights_from(const json& saved) {
    return {saved.at("chip").get<double>(), saved.value("host", 0.0), saved.value("tied", 0.0), saved.value("ahead", 0.0), saved.value("layerBits", 0.0)};
}
/// A build's first file by its hash, the same in every repository that has it.
std::string file_of(const HubBuild& build) { return build.files().front().sha256; }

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

WebReply Reader::follow(std::string url, double seconds, size_t most, const CancelToken& cancel) {
    for (int hop = 0; hop < 6; hop++) {
        if (!own_host(url)) throw Error(kNoAnswer);
        WebReply reply = get_(url, seconds, most, cancel);
        if (reply.status < 300 || reply.status >= 400 || reply.location.empty()) return reply;
        url = reply.location[0] == '/' ? url.substr(0, url.find('/', 8)) + reply.location : reply.location;
    }
    throw Error(kNoAnswer);
}

std::optional<std::string> Reader::attempt(const std::string& url, double seconds, size_t most, Budget& budget, const CancelToken& cancel, const std::function<bool(const std::string&)>& good) {
    using Clock = std::chrono::steady_clock;
    for (bool second = false;; second = true) {
        if (budget.stopped()) {
            budget.miss();
            return std::nullopt;
        }
        if (!budget.take()) return std::nullopt;
        Clock::time_point began;
        {
            const Turn turn(*this, cancel);
            began = Clock::now();
            try {
                WebReply reply = follow(url, seconds, most, cancel);
                if (reply.status == 200 && (!good || good(reply.body))) return std::move(reply.body);
                if (reply.status == 429) {
                    budget.stop();
                    return std::nullopt;
                }
                // That something isn't there, or isn't open, is an answer.
                if (reply.status == 401 || reply.status == 403 || reply.status == 404 || reply.status == 410) return std::nullopt;
            } catch (const Cancelled&) {
                throw;
            } catch (const std::exception&) {
                check_cancel(cancel);
            }
        }
        if (second || Clock::now() - began > kPatient) {
            budget.miss();
            return std::nullopt;
        }
        for (const auto until = Clock::now() + again; Clock::now() < until;) {
            check_cancel(cancel);
            std::this_thread::sleep_for(std::min<Clock::duration>(std::chrono::milliseconds(50), until - Clock::now()));
        }
    }
}

std::optional<json> Reader::ask(const std::string& path, Budget& budget, const CancelToken& cancel) {
    json read;
    const auto text = attempt("https://huggingface.co/api/" + replace_all(path, "[]", "%5B%5D"), 45, kMostJson, budget, cancel, [&](const std::string& body) {
        read = outside_json(body);
        return !read.is_discarded();
    });
    return text ? std::optional(std::move(read)) : std::nullopt;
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
            if (other->stopped) budget.stop();
            if (other->missed) budget.miss();
            if (other->entry) return other->entry;
            if (!other->cancelled) return nullptr;
        }
    }
    // What went wrong is told to everyone who waits for it.
    Budget own(2);
    const auto finish = [&](std::shared_ptr<const Entry> entry, bool cancelled) {
        {
            std::lock_guard<std::mutex> guard(lock_);
            if (!entry) entries_.erase(key);
            slot->entry = std::move(entry);
            slot->cancelled = cancelled;
            slot->missed = own.missed();
            slot->stopped = own.stopped();
            slot->done = true;
        }
        freed_.notify_all();
        if (own.stopped()) budget.stop();
        if (own.missed()) budget.miss();
    };
    try {
        if (!budget.take()) {
            own.miss();
            finish(nullptr, false);
            return nullptr;
        }
        const std::optional<json> read = ask("models/" + id + "?" + kFields + "&expand[]=createdAt&expand[]=childrenModelCount&expand[]=evalResults&expand[]=safetensors&expand[]=cardData", own, cancel);
        std::shared_ptr<const Entry> entry;
        if (read && read->is_object()) {
            if (auto item = read_entry(*read)) entry = std::make_shared<const Entry>(std::move(*item));
        }
        finish(entry, false);
        return entry;
    } catch (...) {
        finish(nullptr, true);
        throw;
    }
}

std::string Reader::page(const std::string& id, Budget& budget, const CancelToken& cancel) { return attempt("https://huggingface.co/" + id + "/raw/main/README.md", 30, kMostPage, budget, cancel).value_or(""); }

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

/// Everything Discover shows about a model. Nothing when Hugging Face doesn't have it. One that got no answer is there with
/// what is known of it (Model::unread).
std::optional<Model> Reader::fill(const std::string& id, double trending, Budget& whole, const CancelToken& cancel) {
    {
        std::lock_guard<std::mutex> guard(lock_);
        if (const auto known = models_.find(to_lower(id)); known != models_.end()) {
            Model model = known->second;
            model.trending = std::max(model.trending, trending);
            return model;
        }
    }
    Budget about(whole), builds(whole), other(whole);
    std::shared_ptr<const Entry> entry;
    std::vector<Entry> copies;
    std::string card;
    each(3, 3, [&](size_t i) {
        if (i == 0) entry = one(id, about, cancel);
        else if (i == 1) copies = list("limit=20&sort=downloads&filter=gguf&filter=" + encoded("base_model:quantized:" + id) + "&expand[]=downloads&expand[]=gated&expand[]=tags&expand[]=pipeline_tag&expand[]=gguf", builds, cancel);
        else card = page(id, other, cancel);
    });
    if (!entry) {
        if (!about.missed()) return std::nullopt;
        Model model;
        model.id = id;
        model.trending = trending;
        model.unread = model.missed = true;
        return model;
    }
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
        if (declared.is_null()) declared = ask("models/" + from + "?expand[]=gguf&expand[]=pipeline_tag&expand[]=tags", builds, cancel).value_or(json(nullptr));
        if (const auto info = ask("models/" + from + "?blobs=true", builds, cancel)) {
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
    model.unread = builds.missed() && !build;
    model.missed = builds.missed() || other.missed();
    model.build = whole_model(std::move(build), model.parameters);
    if (!model.missed) {
        std::lock_guard<std::mutex> guard(lock_);
        models_[to_lower(model.id)] = model;
    }
    return model;
}

std::vector<Model> Reader::fill_all(const std::vector<std::pair<std::string, double>>& ids, Budget& budget, const CancelToken& cancel, const std::function<void(const Model&)>& arrived) {
    std::vector<std::optional<Model>> filled(ids.size());
    each(ids.size(), 6, [&](size_t i) {
        filled[i] = fill(ids[i].first, ids[i].second, budget, cancel);
        if (filled[i] && arrived) arrived(*filled[i]);
    });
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

Day Reader::kept(Day day) {
    try {
        fs::create_directories(home_);
        write_file_atomic(home_ / kCacheFile, to_json(day).dump(-1, ' ', false, json::error_handler_t::replace));
    } catch (const std::exception&) {
        // Without the file the list is read again next time.
    }
    return day;
}

Day Reader::with(Day day, const std::vector<Model>& newer) {
    bool better = false;
    for (const Model& own : newer) {
        for (Model& model : day.models) {
            if (to_lower(model.id) != to_lower(own.id) || !model.missed || (own.missed && !(model.unread && !own.unread))) continue;
            const double trending = model.trending;
            model = own;
            model.trending = trending;
            better = true;
        }
    }
    if (!better) return day;
    day.makers = makers();
    return kept(std::move(day));
}

Day Reader::mend(const Day& day, const CancelToken& cancel) {
    std::vector<std::pair<std::string, double>> missed;
    for (const Model& model : day.models) {
        if (model.missed) missed.push_back({model.id, model.trending});
    }
    if (missed.empty()) return day;
    Budget budget(80);
    const std::vector<Model> read = fill_all(missed, budget, cancel);
    read_makers(read, false, budget, cancel);
    return with(day, read);
}

Day Reader::day(const CancelToken& cancel, const Arrived& arrived) {
    Budget budget(kDayRequests);
    const std::vector<Entry> found = list(std::string("limit=100&sort=trendingScore&filter=gguf&") + kFields, budget, cancel);
    const auto none = [&] {
        if (budget.stopped()) throw HubBusy(kBusy);
        throw Error(kNoAnswer);
    };
    if (found.empty()) none();
    Budget grouping(budget);
    std::vector<std::pair<std::string, double>> groups = group(found, {}, grouping, cancel);
    std::stable_sort(groups.begin(), groups.end(), [](const auto& a, const auto& b) { return a.second > b.second; });
    if (groups.size() > kDayModels) groups.resize(kDayModels);
    Day day;
    day.facts = Day::kFacts;
    day.loose = grouping.missed();
    std::mutex coming;
    std::vector<Model> here;
    if (arrived) arrived(here, groups.size());
    day.models = fill_all(groups, budget, cancel, !arrived ? std::function<void(const Model&)>() : [&](const Model& model) {
        read_maker(model.maker(), budget, cancel);
        std::lock_guard<std::mutex> guard(coming);
        here.insert(std::upper_bound(here.begin(), here.end(), model, [](const Model& a, const Model& b) { return a.trending > b.trending; }), model);
        arrived(here, groups.size());
    });
    if (std::all_of(day.models.begin(), day.models.end(), [](const Model& model) { return model.unread; })) none();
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
    read_makers(day.models, true, budget, cancel);
    day.makers = makers();
    day.at = std::time(nullptr);
    return kept(std::move(day));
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
            if (auto answer = day_from(one.at("answer")); answer && answer->facts == Day::kFacts) kept.push_back({one.at("asked").get<std::string>(), std::move(*answer)});
        }
    } catch (const std::exception&) {
        kept.clear();
    }
    return kept;
}

void Reader::keep_search(const std::string& asked, const std::vector<Model>& models) {
    Day answer;
    answer.at = std::time(nullptr);
    answer.facts = Day::kFacts;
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
            if (all.size() < wanted || budget.missed() || !std::all_of(all.begin(), all.end(), [&](const Model& own) { return models_.count(to_lower(own.id)) > 0; })) return;
        }
        keep_search(asked, all);
    };
    // "There is none" is only said of an answer.
    const auto answered = [&] {
        if (budget.stopped()) throw HubBusy(kBusy);
        if (budget.missed()) throw Error(kNoAnswer);
    };
    if (!ask_for.repository.empty()) {
        if (std::optional<Model> exact = model(ask_for.repository, budget, cancel)) {
            keep_whole({*exact}, 1);
            return {std::move(*exact)};
        }
        answered();
    }
    // An OWNER/NAME that isn't there may be the start of one that is: Hugging Face finds those by the same words.
    const std::string& name = ask_for.repository.empty() ? ask_for.name : ask_for.repository;
    const std::string words = ask_for.repository.empty() ? name : name.substr(name.find('/') + 1);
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
    if (found.empty()) answered();
    std::vector<Model> models;
    if (day) {
        if (!named_or_maker) models = day->models;
        std::lock_guard<std::mutex> guard(lock_);
        for (const Model& own : day->models) {
            if (day->facts == Day::kFacts && !own.missed) models_.try_emplace(to_lower(own.id), own);
        }
    }
    // The search's own order holds: a group stands where its first repository does.
    std::vector<std::pair<std::string, double>> groups = group(found, split(words, ' ', false), budget, cancel);
    std::erase_if(groups, [&](const auto& item) { return std::any_of(models.begin(), models.end(), [&](const Model& own) { return to_lower(own.id) == to_lower(item.first); }); });
    if (groups.size() > (named_or_maker ? 14U : 8U)) groups.resize(named_or_maker ? 14 : 8);
    std::vector<Model> filled = fill_all(groups, budget, cancel);
    read_makers(filled, false, budget, cancel);
    if (!found.empty()) keep_whole(filled, groups.size());
    std::move(filled.begin(), filled.end(), std::back_inserter(models));
    return models;
}

std::optional<Model> Reader::model(const std::string& id, const CancelToken& cancel) {
    Budget budget(30);
    std::optional<Model> found = model(id, budget, cancel);
    if (!found && budget.stopped()) throw HubBusy(kBusy);
    if (!found && budget.missed()) throw Error(kNoAnswer);
    return found;
}
std::optional<Model> Reader::model(const std::string& id, Budget& budget, const CancelToken& cancel) {
    std::shared_ptr<const Entry> entry = one(id, budget, cancel);
    if (!entry) return std::nullopt;
    const std::shared_ptr<const Entry> asked = entry;
    // Only from a build to what it is a build of: a fine-tune that was asked for stays itself.
    for (int step = 0; step < 6 && entry->made && entry->made->relation == "quantized" && entry->made->models.size() == 1 && to_lower(entry->made->models.front()) != to_lower(entry->id); step++) {
        const auto above = one(entry->made->models.front(), budget, cancel);
        if (!above) break;
        entry = above;
    }
    std::optional<Model> found = fill(entry->id, 0, budget, cancel);
    if (found) {
        // A repository of builds that was asked for shows its own, not those most people get.
        const bool gguf = std::any_of(asked->tags.begin(), asked->tags.end(), [](const std::string& tag) { return to_lower(tag) == "gguf"; });
        if (!found->unread && gguf && to_lower(asked->id) != to_lower(entry->id) && to_lower(asked->id) != to_lower(found->build ? found->build->id : "")) {
            Budget files(budget);
            std::optional<HubRepository> own = build(asked->id, files, cancel);
            if (own && !runnable(own).empty()) {
                found->build = whole_model(std::move(*own), found->parameters);
            } else if (!own && files.missed()) {
                found->build.reset();
                found->unread = found->missed = true;
            }
            // What it has can't be used, or isn't there: the model's own builds stay.
        }
        read_makers({*found}, true, budget, cancel);
    }
    return found;
}

HubRepository Reader::build(const std::string& id, const CancelToken& cancel) {
    Budget budget(2);
    std::optional<HubRepository> found = build(id, budget, cancel);
    if (!found && budget.stopped()) throw HubBusy(kBusy);
    if (!found) throw Error("Its files couldn’t be read.");
    return std::move(*found);
}
std::optional<HubRepository> Reader::build(const std::string& id, Budget& budget, const CancelToken& cancel) {
    const std::optional<json> info = repository_name(id) ? ask("models/" + id + "?blobs=true", budget, cancel) : std::nullopt;
    if (!info) return std::nullopt;
    const json declared = ask("models/" + id + "?expand[]=gguf&expand[]=pipeline_tag&expand[]=tags", budget, cancel).value_or(json(nullptr));
    try {
        return hub_repository(id, *info, declared);
    } catch (const std::exception&) {
        // It names no commit: there is nothing to download.
        return std::nullopt;
    }
}

std::vector<Reader::Made> Reader::made_from(const std::string& id, const std::string& kind, const CancelToken& cancel) {
    Budget budget(2);
    std::vector<Made> made;
    if (!repository_name(id)) return made;
    for (const Entry& entry : list("limit=60&sort=downloads&expand[]=downloads&expand[]=tags&filter=" + encoded("base_model:" + kind + ":" + id), budget, cancel))
        made.push_back({entry.id, entry.downloads, std::find(entry.tags.begin(), entry.tags.end(), "gguf") != entry.tags.end()});
    if (budget.stopped()) throw HubBusy(kBusy);
    if (budget.missed()) throw Error(kNoAnswer);
    return made;
}

// ---- what models need -----------------------------------------------------------------------------------------------

std::optional<FitEngine> FitEngine::of(const std::string& server, const MemoryReading& reading) {
    if (server.empty() || !reading.usable() || reading.engine == MemoryReading::Engine::Unasked) return std::nullopt;
    if (!reading.gpu) return FitEngine{server, "", true};
    const std::string device = reading.devices.substr(0, reading.devices.find(','));
    return device.empty() ? std::nullopt : std::optional(FitEngine{server, device, false});
}

void Reader::use(std::optional<FitEngine> engine) {
    std::lock_guard<std::mutex> guard(lock_);
    engine_ = std::move(engine);
}

/// With the lock held.
void Reader::read_shapes() {
    if (std::exchange(shapes_read_, true)) return;
    std::error_code problem;
    if (!fs::exists(home_ / kShapesFile, problem)) return;
    try {
        for (const json& saved : json::parse(read_file(home_ / kShapesFile))) {
            // One kept by an earlier version is read again: it says less.
            if (!saved.contains("at")) continue;
            Shape shape{saved.value("bytes", 0.0), profile_from(saved.at("profile")), saved["at"].get<std::time_t>(), {}, {}, {}};
            if (saved.contains("place")) {
                const json& place = saved["place"];
                shape.place = gguf::Place{place.at("start").get<int64_t>(), place.at("end").get<int64_t>(), place.at("first").get<std::string>(), place.at("alignment").get<int64_t>()};
            }
            if (saved.contains("own")) shape.own = weights_from(saved["own"]);
            for (const auto& [file, weights] : saved.at("builds").items()) shape.builds[file] = weights_from(weights);
            if (shape.bytes > 0) shapes_[saved.at("shape").get<std::string>()] = std::move(shape);
        }
    } catch (const std::exception&) {
        // They are read again from the files' headers.
    }
}

void Reader::keep_shapes() {
    std::lock_guard<std::mutex> guard(lock_);
    std::vector<const std::pair<const std::string, Shape>*> newest;
    for (const auto& item : shapes_) newest.push_back(&item);
    std::stable_sort(newest.begin(), newest.end(), [](const auto* a, const auto* b) { return a->second.at > b->second.at; });
    if (newest.size() > kKeptShapes) newest.resize(kKeptShapes);
    json saved = json::array();
    for (const auto* item : newest) {
        const Shape& shape = item->second;
        json one = {{"shape", item->first}, {"bytes", shape.bytes}, {"profile", profile_json(shape.profile)}, {"at", shape.at}, {"builds", json::object()}};
        if (shape.place) one["place"] = {{"start", shape.place->start}, {"end", shape.place->end}, {"first", shape.place->first}, {"alignment", shape.place->alignment}};
        if (shape.own) one["own"] = weights_json(*shape.own);
        for (const auto& [file, weights] : shape.builds) one["builds"][file] = weights_json(weights);
        saved.push_back(std::move(one));
    }
    try {
        fs::create_directories(home_);
        write_file_atomic(home_ / kShapesFile, saved.dump(-1, ' ', false, json::error_handler_t::replace));
    } catch (const std::exception&) {
        // Without the file the headers are read again next time.
    }
}

std::optional<MemoryProfile> Reader::known(const Model& model, const HubBuild& build) {
    const std::string key = shape_of(model);
    if (key.empty() || !model.build) return std::nullopt;
    Shape shape;
    std::optional<FitEngine> engine;
    {
        std::lock_guard<std::mutex> guard(lock_);
        read_shapes();
        const auto found = shapes_.find(key);
        if (found == shapes_.end()) return std::nullopt;
        shape = found->second;
        engine = engine_;
    }
    MemoryProfile profile = hub::scaled(shape.profile, shape.bytes, build, model.build->projector());
    // What the first build weighs, and this one: by its own list of tensors, else by the size of its file.
    BuildWeights from, own;
    if (shape.own) from = *shape.own;
    else from.chip = shape.bytes;
    if (const auto weights = shape.builds.find(file_of(build)); weights != shape.builds.end()) {
        profile = weights->second.on(std::move(profile));
        own = weights->second;
    } else if (shape.own && profile.tensors) {
        own.chip = profile.tensors->chip();
        own.host = profile.tensors->host;
        own.tied = profile.tensors->has_output ? 0 : profile.tensors->embedding;
    } else {
        own = from;
        own.chip += static_cast<double>(build.bytes) - shape.bytes;
    }
    constexpr double kMiB = 1048576.0;
    if (const auto figures = engine ? needs::of(needs::hub_key(key, shape.bytes, engine->devices), home_) : nullptr)
        profile.exact = std::make_shared<const needs::Table>(figures->moved((own.chip - from.chip) / kMiB, (own.host - from.host) / kMiB, (own.tied - from.tied) / kMiB));
    return profile;
}

bool Reader::checking(const Model& model) {
    const std::string key = model.build ? shape_of(model) : "";
    if (key.empty()) return false;
    std::lock_guard<std::mutex> guard(lock_);
    read_shapes();
    return !shapes_.count(key) && checking_.count(key);
}

bool Reader::wanting(const std::string& key) {
    std::optional<FitEngine> engine;
    double bytes = 0;
    {
        std::lock_guard<std::mutex> guard(lock_);
        read_shapes();
        const auto found = shapes_.find(key);
        if (found == shapes_.end()) return true;
        if (refused_.count(key)) return false;
        if (std::time(nullptr) - found->second.at > kShapeFresh) return true;
        bytes = found->second.bytes;
        engine = engine_;
    }
    return engine && !needs::tool(engine->server).empty() && !needs::of(needs::hub_key(key, bytes, engine->devices), home_);
}

bool Reader::read_header(const Model& model, const CancelToken& cancel) {
    const std::string key = shape_of(model);
    {
        std::unique_lock<std::mutex> guard(lock_);
        // Someone else is reading it: theirs is enough. When that one was cancelled, it is this one's turn.
        while (!learning_.insert(key).second) {
            while (learning_.count(key)) {
                check_cancel(cancel);
                freed_.wait_for(guard, std::chrono::milliseconds(50));
            }
            guard.unlock();
            const bool enough = !wanting(key);
            guard.lock();
            if (enough) return false;
        }
    }
    const auto finish = [&] {
        {
            std::lock_guard<std::mutex> guard(lock_);
            learning_.erase(key);
        }
        freed_.notify_all();
    };
    try {
        const bool more = read_header(key, model, cancel);
        finish();
        return more;
    } catch (...) {
        finish();
        throw;
    }
}

bool Reader::read_header(const std::string& key, const Model& model, const CancelToken& cancel) {
    const HubBuild smallest = runnable(model.build).front();
    std::optional<FitEngine> engine;
    bool before = false;
    {
        std::lock_guard<std::mutex> guard(lock_);
        engine = engine_;
        before = shapes_.count(key) > 0;
    }
    if (engine && needs::tool(engine->server).empty()) engine.reset();
    const std::unique_ptr<FitCheck> copies = engine ? FitCheck::open(home_) : nullptr;
    hub::Header header = hub::read(*model.build, smallest, cancel, downloads::Source(), header_, copies.get());
    // The weights are told apart also for a model whose context Mason can't work out from its header: the engine can.
    Shape shape{header.bytes, header.profile, std::time(nullptr), header.place, BuildWeights::of(header.tensors, header.profile), {}};
    const auto keep = [&] {
        std::lock_guard<std::mutex> guard(lock_);
        if (const auto older = shapes_.find(key); older != shapes_.end()) shape.builds = older->second.builds;
        if (const std::string file = file_of(smallest); shape.own && !file.empty()) shape.builds[file] = *shape.own;
        shapes_[key] = std::move(shape);
    };
    if (engine && header.copied && copies) {
        const std::string name = needs::hub_key(key, header.bytes, engine->devices);
        if (before) needs::forget(name, home_);
        try {
            needs::measure_as(name, copies->model(), engine->server, engine->devices, engine->cpu, needs::few_sizes(header.profile), cancel, home_);
        } catch (const Cancelled&) {
            // The header stays known also when nobody waits for the engine's answer.
            keep();
            throw;
        }
        if (needs::of(name, home_)) engine.reset();
    }
    keep();
    if (engine) {
        std::lock_guard<std::mutex> guard(lock_);
        refused_.insert(key);
    }
    return true;
}

void Reader::learn(const std::vector<Model>& wanted, size_t most, const std::function<void()>& changed, const CancelToken& cancel, const std::function<std::vector<HubBuild>(const Model&)>& builds,
                   std::optional<std::chrono::milliseconds> longest) {
    const auto began = std::chrono::steady_clock::now();
    std::vector<const Model*> all, unknown;
    std::set<std::string> seen;
    for (const Model& model : wanted) {
        const std::string key = shape_of(model);
        if (!model.build || model.build->gated || key.empty() || runnable(model.build).empty()) continue;
        all.push_back(&model);
        if (unknown.size() < most && seen.insert(key).second && wanting(key)) unknown.push_back(&model);
    }
    if (!unknown.empty()) {
        std::lock_guard<std::mutex> guard(lock_);
        for (const Model* model : unknown) checking_[shape_of(*model)]++;
    }
    const auto tell = [&] {
        if (changed) changed();
    };
    if (!unknown.empty()) tell();
    std::vector<std::atomic<bool>> done(unknown.size());
    const auto finished = [&](size_t i) {
        if (done[i].exchange(true)) return;
        std::lock_guard<std::mutex> guard(lock_);
        const auto own = checking_.find(shape_of(*unknown[i]));
        if (own != checking_.end() && --own->second <= 0) checking_.erase(own);
    };
    std::atomic<bool> learned = false;
    std::exception_ptr stopped;
    try {
        each(unknown.size(), 3, [&](size_t i) {
            check_cancel(cancel);
            if (!longest || std::chrono::steady_clock::now() - began < *longest) {
                try {
                    if (read_header(*unknown[i], cancel)) learned = true;
                } catch (const Cancelled&) {
                    learned = true;
                    throw;
                } catch (const std::exception&) {
                    // This one keeps the estimate from its size.
                }
            }
            finished(i);
            tell();
        });
        if (builds) each(all.size(), 3, [&](size_t i) {
            const Model& model = *all[i];
            const std::string key = shape_of(model);
            // A build's own weights can make another one the best, which is then read too.
            for (int round = 0; round < 3; round++) {
                const std::vector<HubBuild> named = builds(model);
                std::vector<HubBuild> unread;
                gguf::Place place;
                MemoryProfile profile;
                {
                    std::lock_guard<std::mutex> guard(lock_);
                    const auto shape = shapes_.find(key);
                    if (shape == shapes_.end() || !shape->second.place || !shape->second.own) return;
                    place = *shape->second.place;
                    profile = shape->second.profile;
                    for (const HubBuild& build : named) {
                        if (const std::string file = file_of(build); !file.empty() && !shape->second.builds.count(file) && !refused_.count(file)) unread.push_back(build);
                    }
                }
                if (unread.empty()) return;
                for (size_t from = 0; from < unread.size(); from += 4) {
                    // Three at a time whether it is one model or the day's list.
                    each(std::min<size_t>(4, unread.size() - from), all.size() == 1 ? 3 : 1, [&](size_t j) {
                        const HubBuild& build = unread[from + j];
                        const std::string file = file_of(build);
                        std::optional<BuildWeights> weights;
                        try {
                            weights = BuildWeights::of(hub::tensors_of(*model.build, build, place, cancel, downloads::Source(), header_), profile);
                        } catch (const Cancelled&) {
                            throw;
                        } catch (const NotServed&) {
                            // It isn't there: that is an answer.
                        } catch (const std::exception&) {
                            return;
                        }
                        std::lock_guard<std::mutex> guard(lock_);
                        const auto shape = shapes_.find(key);
                        if (!weights || shape == shapes_.end()) {
                            refused_.insert(file);
                            return;
                        }
                        if (shape->second.builds.size() >= kKeptBuilds) shape->second.builds.clear();
                        shape->second.builds[file] = *weights;
                        learned = true;
                    });
                    tell();
                }
            }
        });
    } catch (...) {
        stopped = std::current_exception();
    }
    for (size_t i = 0; i < unknown.size(); i++) finished(i);
    // What was read stays known also when the rest is no longer waited for.
    if (learned) keep_shapes();
    if (stopped) {
        tell();
        std::rethrow_exception(stopped);
    }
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

void Reader::read_makers(const std::vector<Model>& models, bool builds, Budget& budget, const CancelToken& cancel) {
    std::set<std::string> names;
    for (const Model& model : models) {
        names.insert(model.maker());
        if (builds) names.insert(model.build_maker());
    }
    names.erase("");
    const std::vector<std::string> wanted(names.begin(), names.end());
    each(wanted.size(), 6, [&](size_t i) { read_maker(wanted[i], budget, cancel); });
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
        WebReply reply;
        {
            // Pictures come only from Hugging Face's own hosts, also after a redirect.
            const Turn turn(*this, cancel);
            reply = follow(about->picture, 30, kMostPicture, cancel);
        }
        if (reply.status != 200 || !starts_with(to_lower(reply.type), "image/") || reply.body.empty()) return here;
        fs::create_directories(file.parent_path());
        write_file_atomic(file, reply.body);
        return file.string();
    } catch (const Cancelled&) {
        throw;
    } catch (const std::exception&) {
        // The picture that is here stays, else the first letter stands in for it.
    }
    return here;
}

}  // namespace mason::discover
