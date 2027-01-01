// Newer versions of models that are here (docs/design/model-pages.md §7): when Mason says there is one, and that an update
// fetches only what changed and changes places with the old version whole. Hugging Face is a stand-in on this computer.
#include "model_updates.hpp"

namespace model_updates_tests {

const std::string kOne = "UD-IQ1_S/Fox-35B-UD-IQ1_S-00001-of-00002.gguf", kTwo = "UD-IQ1_S/Fox-35B-UD-IQ1_S-00002-of-00002.gguf", kEye = "mmproj-F16.gguf", kId = "maker/Fox-35B-GGUF";

std::string bytes(int seed, size_t size) {
    std::string made(size, '\0');
    uint32_t at = static_cast<uint32_t>(seed) * 2654435761u + 1;
    for (char& byte : made) byte = static_cast<char>((at = at * 1664525u + 1013904223u) >> 24);
    // A header a scan takes for a model's.
    made.replace(0, 4, "GGUF");
    return made;
}
const std::string first = bytes(1, 600'000), second = bytes(2, 900'000), reader = bytes(3, 50'000), newer = bytes(4, 640'000), same = bytes(5, 600'000);

std::string hash_of(const std::string& content) {
    Sha256 whole;
    whole.update(content.data(), content.size());
    return whole.hex();
}
using Files = std::vector<std::pair<std::string, std::string>>;
HubRepository repository(char revision, const Files& files) {
    json siblings = json::array();
    for (const auto& [name, content] : files) siblings.push_back({{"rfilename", name}, {"lfs", {{"size", content.size()}, {"sha256", hash_of(content)}}}});
    HubRepository made{kId, std::string(40, revision), "mit", false, hub_builds(siblings)};
    made.pipeline_tag = "image-text-to-text";
    return made;
}
HubBuild main_of(const HubRepository& repository) {
    for (const HubBuild& build : repository.builds) {
        if (!build.is_projector()) return build;
    }
    throw Error("no build");
}
const Files kWas = {{kOne, first}, {kTwo, second}, {kEye, reader}}, kNow = {{kOne, newer}, {kTwo, second}, {kEye, reader}};

/// Serves the files of one version, and remembers the names that were asked for.
struct Hub {
    std::mutex lock;
    std::map<std::string, std::string> files;
    std::vector<std::string> asked;
    RawHttp server;
    Hub() : server([this](const std::string& request) { return answer(request); }) { publish(kWas); }
    void publish(const Files& now) {
        const std::lock_guard<std::mutex> guard(lock);
        for (const auto& [name, content] : now) files[name] = content;
        asked.clear();
    }
    RawHttp::Reply answer(const std::string& request) {
        const std::string path = request.substr(4, request.find(' ', 4) - 4);
        const size_t at = path.find("/resolve/");
        const std::lock_guard<std::mutex> guard(lock);
        const auto file = at == std::string::npos ? files.end() : files.find(path.substr(at + 50));
        if (file == files.end()) return {"HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"};
        asked.push_back(fs::path(file->first).filename().string());
        const std::string range = request_header(request, "Range");
        const size_t from = starts_with(range, "bytes=") ? std::stoul(range.substr(6)) : 0;
        std::string head = from > 0 ? "HTTP/1.1 206 Partial Content\r\nContent-Range: bytes " + std::to_string(from) + "-" + std::to_string(file->second.size() - 1) + "/" + std::to_string(file->second.size()) + "\r\n" : "HTTP/1.1 200 OK\r\n";
        return {head + "ETag: \"" + hash_of(file->second).substr(0, 8) + "\"\r\nContent-Length: " + std::to_string(file->second.size() - from) + "\r\nConnection: close\r\n\r\n" + file->second.substr(from)};
    }
    std::vector<std::string> since() {
        const std::lock_guard<std::mutex> guard(lock);
        return asked;
    }
    downloads::Source source() const { return {server.url(), {"127.0.0.1"}, [] {}}; }
};

/// A data folder with the version from before, downloaded by Mason.
struct Here {
    Sandbox box;
    fs::path home = box.home;
    Hub hub;
    LocalModel model;
    explicit Here(const Files& was = kWas) {
        setenv("MASON_DATA_HOME", home.c_str(), 1);
        fs::create_directories(home);
        const HubRepository before = repository('a', was);
        hub.publish(was);
        const fs::path file = downloads::run(downloads::prepare(before, main_of(before), before.projector()), nullptr, nullptr, home, hub.source());
        model = of(file);
        hub.publish(kNow);
    }
    static LocalModel of(const fs::path& file) {
        LocalModel found{file.stem().string(), file.string(), gguf_total_bytes(file), "Mason"};
        const fs::path eye = file.parent_path() / kEye;
        std::error_code failure;
        if (const auto size = fs::file_size(eye, failure); !failure) found.reader = eye.string(), found.reader_bytes = static_cast<int64_t>(size);
        return found;
    }
    fs::path folder() const { return fs::path(model.path).parent_path(); }
    fs::path at(const std::string& name) const { return folder() / fs::path(name).filename(); }
    std::string read(const std::string& name) const { return read_file(at(name)); }
    /// The names in the folder that a finished download doesn't leave behind.
    size_t left() const {
        size_t count = 0;
        for (const auto& entry : fs::directory_iterator(folder())) {
            const std::string name = entry.path().filename().string();
            count += ends_with(name, ".new") || name.find(".partial") != std::string::npos;
        }
        return count;
    }
    std::optional<ModelUpdate> newer_in(const HubRepository& now) const { return ModelUpdates(home).newer(model, now, {model}); }
    fs::path run(const UnfinishedDownload& job, const std::function<void(int64_t, int64_t)>& progress = nullptr) { return downloads::run(job, progress, nullptr, home, hub.source()); }
    void edit_records(const std::function<void(json&)>& change) const {
        json saved = json::parse(read_file(home / "model-downloads.json"));
        change(saved);
        write_file_atomic(home / "model-downloads.json", saved.dump(1));
    }
};

void write(const fs::path& file, const std::string& content) {
    fs::create_directories(file.parent_path());
    std::ofstream(file, std::ios::binary) << content;
}

/// When there is a newer version.
void rules() {
    Here here;
    const HubRepository now = repository('b', kNow);
    const auto update = here.newer_in(now);
    CHECK(update && update->fetch == 640'000 && update->replaces() && update->button() == "Update, " + models_view::gb_text(640'000) && starts_with(update->hint(), "Only what changed"));
    CHECK(!here.newer_in(repository('b', kWas)));
    const auto other = here.newer_in(repository('c', {{kOne, same}, {kTwo, second}, {kEye, reader}}));
    CHECK(other && other->fetch == 600'000);
    CHECK(!here.newer_in(repository('c', {{"UD-Q4_K_M/Fox-35B-UD-Q4_K_M.gguf", newer}})));
    const auto joined = here.newer_in(repository('c', {{"UD-IQ1_S/Fox-35B-UD-IQ1_S.gguf", newer}}));
    CHECK(joined && joined->fetch == 640'000 && joined->former.size() == 2 && joined->hint() == "It takes the place of the one you have.");
    CHECK(!here.newer_in(repository('c', {{kOne, first}, {kTwo, second}, {kEye, reader}, {"mmproj-BF16.gguf", newer}})));
    // The image reader that came with it counts, one that the user put there doesn't.
    const auto eye = here.newer_in(repository('c', {{kOne, first}, {kTwo, second}, {kEye, newer}}));
    CHECK(eye && eye->fetch == 640'000 && eye->reader && eye->kept.size() == 2);
    LocalModel twin = here.model;
    twin.path = (here.box.base / "models--maker--Fox-35B-GGUF/snapshots/abc/UD-IQ1_S" / fs::path(kOne).filename()).string();
    twin.bytes = static_cast<int64_t>(newer.size() + second.size());
    CHECK(!ModelUpdates(here.home).newer(here.model, now, {here.model, twin}));

    // A download from before hashes were kept: only another size says that it changed.
    here.edit_records([](json& saved) { saved.erase("files"); });
    const auto older = here.newer_in(now);
    CHECK(older && older->fetch == 640'000 && older->kept.size() == 2);
    CHECK(!here.newer_in(repository('c', {{kOne, same}, {kTwo, second}, {kEye, reader}})));
    // Also where not even a record is left, but the folder is Mason's.
    here.edit_records([](json& saved) { saved.erase("downloads"); });
    CHECK(here.newer_in(now) && here.newer_in(now)->replaces() && !here.newer_in(repository('c', {{kOne, first}, {kTwo, second}, {kEye, newer}})));
    LocalModel mine = here.model;
    mine.path = (here.box.base / "mine" / fs::path(kOne).filename()).string();
    CHECK(!ModelUpdates(here.home).newer(mine, now, {mine}) && ModelUpdates(here.home).repository_of(mine).empty());
}

/// A file in the Hugging Face cache: the newer version is a download of its own.
void cache() {
    Here here;
    const HubRepository now = repository('b', kNow);
    const fs::path root = here.box.base / "hub/models--maker--Fox-35B-GGUF", folder = root / "snapshots" / std::string(40, 'a') / "UD-IQ1_S";
    fs::create_directories(folder);
    for (const auto& [name, content] : Files{{kOne, first}, {kTwo, second}}) {
        write(root / "blobs" / hash_of(content), content);
        fs::create_symlink(fs::path("../../../blobs") / hash_of(content), folder / fs::path(name).filename());
    }
    const LocalModel copy = Here::of(folder / fs::path(kOne).filename());
    ModelUpdates updates(here.home);
    const auto update = updates.newer(copy, now, {copy});
    CHECK(update && !update->replaces() && update->fetch == main_of(now).bytes && starts_with(update->button(), "Get it, ") && update->hint().find("stays where it is") != std::string::npos);
    CHECK(!updates.newer(copy, repository('b', kWas), {copy}));
    // The same size, and the name of what it points to says that it is something else.
    CHECK(updates.newer(copy, repository('b', {{kOne, same}, {kTwo, second}}), {copy}).has_value());
    downloads::forget_files(trash_paths(here.model), here.home);
    fs::remove_all(here.folder());
    here.hub.publish(kNow);
    here.run(update->download(now));
    CHECK(read_file(folder / fs::path(kOne).filename()) == first && here.read(kOne) == newer && here.read(kTwo) == second);
    CHECK(!updates.newer(copy, now, {copy, Here::of(here.model.path)}));
}

/// Asking: once a day, one list for the app and every `mason`.
void asking() {
    Here here;
    const HubRepository now = repository('b', kNow);
    LocalModel mine = here.model;
    mine.path = (here.box.base / "mine/own.gguf").string();
    const std::vector<LocalModel> models = {here.model, mine};
    std::atomic<int> asked{0};
    const ModelUpdates::Read answers = [&](const std::string&, const CancelToken&) { return asked++, now; };
    const std::time_t day = 1798707600, hour = 3600;
    ModelUpdates app(here.home);
    CHECK(app.repository_of(here.model) == kId && starts_with(app.nothing(models, day), "Hugging Face didn") && starts_with(app.nothing({mine}, day), "None of these"));
    CHECK(!app.of(here.model, models) && app.check(models, nullptr, answers, day) && asked == 1);
    CHECK(app.of(here.model, models) && app.of(here.model, models)->fetch == 640'000 && !app.of(mine, models));
    CHECK(!app.check(models, nullptr, answers, day + 23 * hour) && asked == 1 && app.check(models, nullptr, answers, day + 25 * hour) && asked == 2);
    CHECK(app.nothing(models, day + 26 * hour) == "Your models are up to date." && starts_with(app.nothing(models, day + 50 * hour), "Hugging Face didn"));
    ModelUpdates terminal(here.home);
    CHECK(!terminal.check(models, nullptr, answers, day + 26 * hour) && asked == 2 && terminal.of(here.model, models));
    // Read once more right before an update: that is an answer of that moment too, and so is that there is nothing any more.
    CHECK(terminal.ask(kId, nullptr, [&](const std::string&, const CancelToken&) { return repository('a', kWas); }, day + 27 * hour).builds.size() == 2);
    CHECK(!app.check(models, nullptr, answers, day + 28 * hour) && asked == 2 && !app.of(here.model, models));
    // The file has the shape Windows gives it.
    const json saved = json::parse(read_file(here.home / "model-updates.json"));
    CHECK(saved["Version"] == 1 && saved["Repositories"][kId]["Checked"] == "2027-01-01T12:00:00Z" && saved["Repositories"][kId]["Files"].size() == 3 && saved["Repositories"][kId]["Files"][0].contains("Path") && saved["Repositories"][kId]["Files"][0]["Lfs"] == true);
    const ModelUpdates::Read silent = [&](const std::string&, const CancelToken&) -> HubRepository { asked++; throw Error("no network"); };
    CHECK(!app.check(models, nullptr, silent, day + 60 * hour) && !app.check(models, nullptr, silent, day + 60 * hour + 1800) && asked == 3);
    CHECK(app.check(models, nullptr, answers, day + 61 * hour + 60) && asked == 4);
    const ModelUpdates::Read gone = [&](const std::string&, const CancelToken&) -> HubRepository { asked++; throw HubMissing("gone"); };
    CHECK(!app.check(models, nullptr, gone, day + 90 * hour) && !app.check(models, nullptr, gone, day + 92 * hour) && asked == 5 && !app.of(here.model, models));
    // The one on Windows writes parts of a second and a time zone.
    write(here.home / "model-updates.json", replace_all(saved.dump(), "2027-01-01T12:00:00Z", "2027-01-01T14:00:00.1234567+02:00"));
    CHECK(!ModelUpdates(here.home).check(models, nullptr, answers, day + 50 * hour) && asked == 5);
    CHECK(ModelUpdates(here.home).check(models, nullptr, answers, day + 52 * hour) && asked == 6);
    updates::set_enabled(false, here.home);
    ModelUpdates off(here.home);
    off.ask(kId, nullptr, [&](const std::string&, const CancelToken&) { return now; }, day + 93 * hour);
    CHECK(!off.check(models, nullptr, answers, day + 200 * hour) && asked == 6 && !off.of(here.model, models) && starts_with(off.nothing(models), "Update checks are off"));
    updates::set_enabled(true, here.home);
    write(here.home / "model-updates.json", "{ not json");
    CHECK(ModelUpdates(here.home).check(models, nullptr, answers, day + 300 * hour) && asked == 7);

    // A question that was stopped halfway is no answer and no failure: the next one asks again at once.
    for (const bool quits : {true, false}) {
        fs::remove(here.home / "model-updates.json");
        ModelUpdates halted(here.home);
        const CancelToken stop = make_cancel();
        const ModelUpdates::Read stopped = [&](const std::string&, const CancelToken& cancel) -> HubRepository {
            cancel->store(true);
            if (quits) throw Cancelled();
            throw Error("the connection was closed");
        };
        CHECK(!halted.check(models, stop, stopped, day) && !fs::exists(here.home / "model-updates.json") && starts_with(halted.nothing(models, day), "Hugging Face didn"));
        asked = 0;
        CHECK(halted.check(models, nullptr, answers, day + 1) && asked == 1 && halted.of(here.model, models));
    }

    // Every model file of the repository is kept, also one that is small beside the others.
    json siblings = json::array({{{"rfilename", "README.md"}, {"size", 900}}});
    for (const auto& [name, content] : kNow) siblings.push_back({{"rfilename", name}, {"lfs", {{"size", content.size()}, {"sha256", hash_of(content)}}}});
    for (const char* name : {"Fox-35B-UD-Q4_K_M.gguf", "UD-Q8_K_XL/Fox-35B-UD-Q8_K_XL.gguf"}) siblings.push_back({{"rfilename", name}, {"lfs", {{"size", 20'000'000'000}, {"sha256", hash_of(name)}}}});
    const HubRepository several = hub_repository(kId, {{"sha", std::string(40, 'b')}, {"siblings", siblings}}, nullptr);
    fs::remove(here.home / "model-updates.json");
    ModelUpdates all(here.home);
    CHECK(all.check(models, nullptr, [&](const std::string&, const CancelToken&) { return several; }, day) && all.of(here.model, models) && all.of(here.model, models)->fetch == 640'000);
    CHECK(json::parse(read_file(here.home / "model-updates.json"))["Repositories"][kId]["Files"].size() == 5 && ModelUpdates(here.home).of(here.model, models));
    fs::remove(here.home / "model-updates.json");

    // Four at a time, and a stop ends it.
    std::vector<LocalModel> many;
    for (int i = 0; i < 12; i++) {
        LocalModel one = here.model;
        one.path = (here.box.base / ("models--maker--Fox-" + std::to_string(i)) / "snapshots/abc/a.gguf").string();
        many.push_back(one);
    }
    std::atomic<int> running{0}, most{0}, done{0};
    const ModelUpdates::Read slow = [&](const std::string&, const CancelToken&) {
        const int count = ++running;
        for (int seen = most; count > seen && !most.compare_exchange_weak(seen, count);) {}
        std::this_thread::sleep_for(std::chrono::milliseconds(30));
        running--;
        done++;
        return now;
    };
    CHECK(ModelUpdates(here.home).check(many, nullptr, slow, day) && done == 12 && most == 4);
    const CancelToken stop = make_cancel();
    stop->store(true);
    CHECK(!ModelUpdates(here.home).check(many, stop, slow, day + 48 * hour) && done == 12);
}

/// An update fetches what changed and takes the old one's place.
void update() {
    Here here;
    const HubRepository now = repository('b', kNow);
    write(here.folder() / "my notes.txt", "mine");
    UnfinishedDownload job = here.newer_in(now)->download(now);
    bool whole = true, counted = true, listed = true;
    const fs::path file = here.run(job, [&](int64_t, int64_t total) {
        whole = whole && here.read(kOne) == first;
        counted = counted && total == 640'000;
        const auto coming = ModelUpdates(here.home).coming(here.model, downloads::unfinished(here.home));
        listed = listed && coming && coming->key() == job.key() && ModelUpdate::coming_text(*coming, "1 of 2 GB") == "Newer version: 1 of 2 GB";
    });
    CHECK(whole && counted && listed);
    CHECK(here.hub.since() == std::vector<std::string>{fs::path(kOne).filename().string()});
    CHECK(file == fs::path(here.model.path) && here.read(kOne) == newer && here.read(kTwo) == second && here.read(kEye) == reader && here.left() == 0);
    CHECK(read_file(here.folder() / "my notes.txt") == "mine" && downloads::unfinished(here.home).empty() && !here.newer_in(now));
    // The one after that takes the same place.
    const Files last = {{kOne, same}, {kTwo, second}, {kEye, reader}};
    here.hub.publish(last);
    here.model = Here::of(file);
    here.run(here.newer_in(repository('d', last))->download(repository('d', last)));
    CHECK(here.read(kOne) == same && !here.newer_in(repository('d', last)) && here.newer_in(now));

    // Split another way: the old parts go, and a file of the user's with the new name stays beside it.
    const Files joined = {{"UD-IQ1_S/Fox-35B-UD-IQ1_S.gguf", newer}};
    here.hub.publish(joined);
    write(here.at("Fox-35B-UD-IQ1_S.gguf"), "my own");
    const fs::path single = here.run(here.newer_in(repository('e', joined))->download(repository('e', joined)));
    CHECK(read_file(single) == newer && !fs::exists(here.at(kOne)) && !fs::exists(here.at(kTwo)) && here.read(kEye) == reader && here.read("Fox-35B-UD-IQ1_S.gguf.before-update") == "my own");
    CHECK(downloads::records(here.home).size() == 2);

    // Nothing of the user's is thrown away: not where one was kept before, and not what came while it was downloaded. What is the
    // very same isn't kept twice.
    for (const std::string how : {"kept before", "came later", "the same"}) {
        Here theirs;
        theirs.hub.publish(joined);
        const fs::path named = theirs.at("Fox-35B-UD-IQ1_S.gguf");
        const fs::path beside = named.string() + ".before-update", second_one = named.string() + ".before-update-2";
        if (how == "kept before") write(beside, "from before"), write(named, "my own");
        const auto found = theirs.newer_in(repository('e', joined));
        CHECK(found.has_value());
        if (!found) continue;
        bool put = how == "kept before";
        theirs.run(found->download(repository('e', joined)), [&](int64_t, int64_t) {
            if (!std::exchange(put, true)) write(named, how == "the same" ? newer : "my own");
        });
        CHECK(read_file(named) == newer && !fs::exists(theirs.at(kOne)));
        if (how == "kept before") CHECK(read_file(beside) == "from before" && read_file(second_one) == "my own");
        else if (how == "came later") CHECK(read_file(beside) == "my own" && !fs::exists(second_one));
        else CHECK(!fs::exists(beside));
    }
    {
        // Who has the newer one already, as a file of their own, isn't offered it.
        Here has;
        write(has.at("Fox-35B-UD-IQ1_S.gguf"), newer);
        CHECK(!has.newer_in(repository('e', joined)));
    }

    // Getting a build again under the names of an older one is the same: whole or not at all.
    Here again;
    const UnfinishedDownload plain = downloads::prepare(now, main_of(now), now.projector());
    CHECK(plain.update() && plain.total() == 640'000 && !downloads::complete(plain));
    again.run(plain);
    CHECK(again.read(kOne) == newer && again.read(kTwo) == second && again.hub.since().size() == 1);
    for (const auto& entry : fs::directory_iterator(again.folder())) CHECK(entry.path().string().find(".before-update") == std::string::npos);
    // Also where the record is from before and names only the first part.
    for (const bool recorded : {true, false}) {
        Here older;
        older.edit_records([&](json& saved) { saved.erase("files"); if (!recorded) saved.erase("downloads"); });
        write(older.at(kTwo), bytes(9, 800'000));
        const Files both = {{kOne, newer}, {kTwo, same}, {kEye, reader}};
        older.hub.publish(both);
        older.run(downloads::prepare(repository('b', both), main_of(repository('b', both)), repository('b', both).projector()));
        CHECK(older.read(kOne) == newer && older.read(kTwo) == same);
        CHECK(fs::exists(older.at(kOne).string() + ".before-update") == !recorded && fs::exists(older.at(kTwo).string() + ".before-update") == !recorded);
    }
}

/// Cancelled, paused, deleted and damaged.
void stopped() {
    const HubRepository now = repository('b', kNow);
    for (const std::string how : {"pause", "cancel", "delete"}) {
        Here here;
        here.hub.server.pause_ms = 40;
        const UnfinishedDownload job = here.newer_in(now)->download(now);
        std::atomic<bool> going{false};
        std::string outcome;
        std::thread worker([&] {
            try {
                here.run(job, [&](int64_t done, int64_t) { going = going || done > 0; });
                outcome = "done";
            } catch (const DownloadPaused&) {
                outcome = "pause";
            } catch (const Cancelled&) {
                outcome = "cancel";
            } catch (const std::exception& error) {
                outcome = error.what();
            }
        });
        for (int tries = 0; !going && tries < 2000; tries++) std::this_thread::sleep_for(std::chrono::milliseconds(5));
        if (how == "delete") {
            CHECK(downloads::forget_files(trash_paths(here.model), here.home) == 1);
            for (const fs::path& part : trash_paths(here.model)) fs::remove(part);
        } else {
            CHECK(downloads::request_stop(job.key(), how, here.home));
        }
        worker.join();
        here.hub.server.pause_ms = 0;
        ModelUpdates updates(here.home);
        CHECK(outcome == (how == "pause" ? "pause" : "cancel"));
        if (how == "delete") {
            CHECK(!fs::exists(here.at(kOne)) && !fs::exists(here.at(kTwo)) && here.left() == 0 && downloads::unfinished(here.home).empty());
            CHECK(downloads::records(here.home).size() == 1);
            continue;
        }
        CHECK(here.read(kOne) == first && here.read(kTwo) == second && here.newer_in(now));
        if (how == "cancel") {
            CHECK(here.left() == 0 && !updates.coming(here.model, downloads::unfinished(here.home)));
            continue;
        }
        // Paused, and taken up again from where it was.
        const auto waiting = updates.coming(here.model, downloads::unfinished(here.home));
        CHECK(waiting && waiting->done() > 0 && waiting->total() == 640'000);
        here.run(*waiting);
        CHECK(here.read(kOne) == newer && here.left() == 0);
    }
    {
        // A part that is damaged here is fetched too, and counts.
        Here here;
        write(here.at(kTwo), bytes(9, second.size()));
        int64_t all = 0;
        here.run(here.newer_in(now)->download(now), [&](int64_t, int64_t total) { all = total; });
        CHECK(here.read(kOne) == newer && here.read(kTwo) == second && all == static_cast<int64_t>(newer.size() + second.size()) && here.hub.since().size() == 2);
    }
    {
        // What arrives isn't what was published: the old one stays, and the download says that it stopped.
        Here here;
        here.hub.publish({{kOne, same}});
        CHECK_THROWS(here.run(here.newer_in(now)->download(now)));
        const auto stopped = ModelUpdates(here.home).coming(here.model, downloads::unfinished(here.home));
        CHECK(here.read(kOne) == first && stopped && ModelUpdate::coming_text(*stopped, "") == "The newer version stopped downloading");
        downloads::discard(*stopped, here.home);
        CHECK(here.left() == 0 && here.read(kOne) == first);
    }
}

/// Mason was stopped while the files change places.
void crash() {
    const Files last = {{kOne, newer}, {kTwo, same}, {kEye, reader}};
    const HubRepository now = repository('b', last);
    const fs::path one = fs::path(kOne).filename(), two = fs::path(kTwo).filename();
    for (const int moved : {0, 1, 2}) {
        Here here;
        here.hub.publish(last);
        UnfinishedDownload job = here.newer_in(now)->download(now);
        CHECK(job.total() == static_cast<int64_t>(newer.size() + same.size()));
        write(here.at(one.string() + ".new"), newer);
        write(here.at(two.string() + ".new"), same);
        job.placing = true;
        job.pid = 0;
        downloads::remember(job, here.home);
        if (moved > 0) fs::rename(here.at(one.string() + ".new"), here.at(kOne));
        if (moved > 1) fs::rename(here.at(two.string() + ".new"), here.at(kTwo));
        // It can't be cancelled any more: half of each would be left.
        if (moved == 1) downloads::discard(downloads::unfinished(here.home).front(), here.home);
        else CHECK(downloads::prune(here.home) == 1);
        CHECK(here.read(kOne) == newer && here.read(kTwo) == same && here.read(kEye) == reader && here.left() == 0);
        CHECK(downloads::unfinished(here.home).empty() && here.hub.since().empty() && !here.newer_in(now));
    }
    {
        // Stopped before that: the old one is whole, and what is here isn't fetched again unless it is damaged.
        Here here;
        here.hub.publish(last);
        const UnfinishedDownload job = here.newer_in(now)->download(now);
        write(here.at(one.string() + ".new"), newer);
        write(here.at(two.string() + ".new"), bytes(9, same.size()));
        downloads::remember(job, here.home);
        CHECK(downloads::prune(here.home) == 0 && here.read(kOne) == first && here.read(kTwo) == second);
        here.run(downloads::unfinished(here.home).front());
        CHECK(here.read(kOne) == newer && here.read(kTwo) == same && here.hub.since() == std::vector<std::string>{two.string()} && here.left() == 0);
    }
}

}  // namespace model_updates_tests

static void test_model_updates() {
    const char* before = getenv("MASON_DATA_HOME");
    const std::string kept = before ? before : "";
    model_updates_tests::rules();
    model_updates_tests::cache();
    model_updates_tests::asking();
    model_updates_tests::update();
    model_updates_tests::stopped();
    model_updates_tests::crash();
    if (before) setenv("MASON_DATA_HOME", kept.c_str(), 1);
    else unsetenv("MASON_DATA_HOME");
}
