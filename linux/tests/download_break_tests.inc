// docs/design/review-fixes.md §21: what a download does when something goes wrong. It keeps what it has, waits and goes on
// by itself, and says so. Hugging Face is a stand-in on this computer, and no second really passes.
#include "download_retry.hpp"

namespace download_breaks {

/// What the stand-in does instead of its normal answer: a status, a connection cut at a byte, another ETag, the whole file
/// although a part was asked for, or nothing at all.
struct Odd {
    int status = 0;
    std::string headers = "";
    int64_t until = -1;
    std::string tag = "\"v1\"";
    bool whole = false, gone = false;
};
using Script = std::function<std::optional<Odd>(bool stored, int number)>;

constexpr int64_t kSize = 600 * 1024, kCut = 200 * 1024;

const std::string& content() {
    static const std::string bytes = [] {
        std::string made(static_cast<size_t>(kSize), '\0');
        for (size_t i = 0; i < made.size(); i++) made[i] = static_cast<char>((i * 31 + i / 977) & 0xff);
        return made;
    }();
    return bytes;
}

/// Hugging Face sends on to the host that keeps the files; that one honours Range and If-Range.
struct Hub {
    Script script;
    std::atomic<int> asked{0}, stored{0};
    RawHttp files, hub;
    explicit Hub(Script how) : script(std::move(how)), files([this](const std::string& request) { return file(request); }), hub([this](const std::string&) { return send_on(); }) {}

    static RawHttp::Reply plain(const Odd& odd) {
        RawHttp::Reply reply{"HTTP/1.1 " + std::to_string(odd.status) + " Odd\r\n" + odd.headers + "Content-Length: 0\r\nConnection: close\r\n\r\n"};
        if (odd.gone) reply.cut = 0;
        return reply;
    }
    RawHttp::Reply send_on() {
        if (const auto odd = script(false, ++asked)) return plain(*odd);
        return {"HTTP/1.1 302 Found\r\nLocation: " + files.url() + "blob/model\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"};
    }
    RawHttp::Reply file(const std::string& request) {
        const Odd odd = script(true, ++stored).value_or(Odd());
        if (odd.status > 0 || odd.gone) return plain(odd);
        const std::string range = request_header(request, "Range"), same = request_header(request, "If-Range"), size = std::to_string(kSize);
        size_t from = 0;
        std::string head = "HTTP/1.1 200 OK\r\n";
        if (!range.empty() && !odd.whole && (same.empty() || same == odd.tag)) {
            from = std::stoul(range.substr(range.find('=') + 1));
            head = "HTTP/1.1 206 Partial Content\r\nContent-Range: bytes " + std::to_string(from) + "-" + std::to_string(kSize - 1) + "/" + size + "\r\n";
        }
        RawHttp::Reply reply{head + "ETag: " + odd.tag + "\r\nContent-Length: " + std::to_string(content().size() - from) + "\r\nConnection: close\r\n\r\n"};
        const size_t start = reply.raw.size();
        reply.raw += content().substr(from);
        if (odd.until >= 0) reply.cut = start + static_cast<size_t>(odd.until) - from;
        return reply;
    }
    /// The Range of each request for the file itself.
    std::vector<std::string> ranges() {
        std::vector<std::string> found;
        for (const std::string& request : files.requests()) found.push_back(request_header(request, "Range"));
        return found;
    }
};

struct End {
    bool whole = false;
    std::string problem;
    std::vector<std::string> said, ranges, retried;
    int64_t kept = 0;
    bool has(const std::string& line) const { return std::find(said.begin(), said.end(), line) != said.end(); }
};

HubRepository repository() {
    HubRepository made;
    made.id = "owner/Coder-GGUF";
    made.revision = std::string(40, 'a');
    return made;
}
HubBuild build() {
    static const std::string hash = [] {
        Sha256 whole;
        whole.update(content().data(), content().size());
        return whole.hex();
    }();
    return {"Coder-Q4_K_M.gguf", kSize, hash};
}

/// Downloads under a script. When it stopped, the server answers normally again and Retry is pressed.
End get(const fs::path& home, const Script& script, const std::function<void()>& before_retry = nullptr) {
    const UnfinishedDownload job = downloads::prepare(repository(), build());
    const fs::path target = downloads::target_of(job.repository.id, build()), partial = downloads::partial_of(job.repository.id, build());
    std::error_code ignored;
    fs::remove(target, ignored);
    End end;
    {
        Hub hub(script);
        try {
            const fs::path file = downloads::run(job, nullptr, nullptr, home, {hub.hub.url(), {"127.0.0.1"}, [] {}}, [&](const std::string& note) { end.said.push_back(note); });
            end.whole = read_file(file) == content();
        } catch (const std::exception& error) {
            end.problem = error.what();
        }
        end.ranges = hub.ranges();
    }
    if (end.problem.empty()) return end;
    end.kept = fs::exists(partial) ? static_cast<int64_t>(fs::file_size(partial)) : -1;
    const auto listed = downloads::unfinished(home);
    CHECK(listed.size() == 1 && !listed.front().running() && listed.front().problem == end.problem);
    if (before_retry) before_retry();
    Hub well([](bool, int) { return std::nullopt; });
    CHECK(!listed.empty() && read_file(downloads::run(listed.front(), nullptr, nullptr, home, {well.hub.url(), {"127.0.0.1"}, [] {}})) == content());
    CHECK(downloads::unfinished(home).empty());
    end.retried = well.ranges();
    return end;
}

const std::vector<std::string> kThenTheRest{"", "bytes=204800-"};

}  // namespace download_breaks

static void test_downloads_that_break() {
    using namespace download_breaks;
    using Lines = std::vector<std::string>;
    Sandbox box;
    const fs::path home = box.base / "data";
    setenv("MASON_DATA_HOME", home.c_str(), 1);

    {
        const End end = get(home, [](bool stored, int number) { return stored && number < 3 ? std::optional(Odd{.until = number * kCut}) : std::nullopt; });
        CHECK(end.whole && end.ranges == Lines({"", "bytes=204800-", "bytes=409600-"}));
        // Bytes arrived in between, so the second wait is one second again.
        CHECK(end.said == Lines({"Connection lost. Trying again in 1 second.", "Connection lost. Trying again now.", "", "Connection lost. Trying again in 1 second.", "Connection lost. Trying again now.", ""}));
    }
    {
        const End end = get(home, [](bool stored, int number) { return stored ? std::optional(Odd{.until = kCut}) : number > 1 ? std::optional(Odd{.gone = true}) : std::nullopt; });
        CHECK(end.problem == "Connection lost. What is here so far is kept." && end.kept == kCut && end.ranges.size() == 1);
        // Where the number goes up a new wait begins; in between the seconds are counted down.
        Lines starts;
        int last = 0;
        for (const std::string& line : end.said) {
            const size_t at = line.find_first_of("0123456789");
            if (at == std::string::npos) continue;
            const int left = std::stoi(line.substr(at));
            if (left > last) starts.push_back(line);
            last = left;
        }
        CHECK(starts == Lines({"Connection lost. Trying again in 1 second.", "Connection lost. Trying again in 2 seconds.", "Connection lost. Trying again in 4 seconds.", "Connection lost. Trying again in 8 seconds.",
                               "Connection lost. Trying again in 16 seconds."}));
        CHECK(end.has("Connection lost. Trying again in 7 seconds.") && end.retried == Lines({"bytes=204800-"}));
    }

    // Too many requests: it waits as long as the server says and keeps what it has.
    for (const auto& [headers, words] : std::vector<std::pair<std::string, std::string>>{{"Retry-After: 30\r\n", "30 seconds"},
                                                                                         {"Date: Tue, 22 Dec 2026 10:00:00 GMT\r\nRetry-After: Tue, 22 Dec 2026 10:05:00 GMT\r\n", "5 minutes"},
                                                                                         {"RateLimit: \"resolvers\";r=0;t=90\r\n", "90 seconds"}}) {
        const End end = get(home, [&](bool stored, int number) { return stored && number == 1 ? std::optional(Odd{.until = kCut}) : !stored && number == 2 ? std::optional(Odd{.status = 429, .headers = headers}) : std::nullopt; });
        CHECK(end.whole && end.ranges == kThenTheRest && end.has("Hugging Face asked Mason to wait. Trying again in " + words + "."));
    }
    {
        const End end = get(home, [](bool stored, int number) { return stored ? std::optional(Odd{.until = kCut}) : number > 1 ? std::optional(Odd{.status = 429}) : std::nullopt; });
        CHECK(end.problem == "Hugging Face asked Mason to wait. What is here so far is kept." && end.kept == kCut);
    }

    // A server in trouble is asked again, and nothing is lost.
    {
        const End end = get(home, [](bool stored, int number) { return stored && number == 1 ? std::optional(Odd{.until = kCut}) : stored && number == 2 ? std::optional(Odd{.status = 503}) : std::nullopt; });
        CHECK(end.whole && end.ranges == Lines({"", "bytes=204800-", "bytes=204800-"}) && end.has("Hugging Face didn’t answer. Trying again in 2 seconds."));
    }

    // Hugging Face itself refuses: the words say what to do and the part stays. The host that keeps the files refuses an
    // address that ran out: Hugging Face gives a new one.
    for (const int status : {401, 403}) {
        const End end = get(home, [&](bool stored, int number) { return stored ? std::optional(Odd{.until = kCut}) : number > 1 ? std::optional(Odd{.status = status}) : std::nullopt; });
        CHECK(end.problem == "Access required. Accept the terms at https://huggingface.co/owner/Coder-GGUF and download the file there, then add its folder to Mason." && end.kept == kCut);
    }
    {
        const End end = get(home, [](bool stored, int number) { return stored && number == 1 ? std::optional(Odd{.until = kCut}) : stored && number == 2 ? std::optional(Odd{.status = 403}) : std::nullopt; });
        CHECK(end.whole && end.ranges == Lines({"", "bytes=204800-", "bytes=204800-"}));
    }

    // A changed file starts over and says so: no more bytes there (416), or another ETag.
    {
        const std::string changed = "The file changed on Hugging Face. Starting over.";
        End end = get(home, [](bool stored, int number) { return stored && number == 1 ? std::optional(Odd{.until = kCut}) : stored && number == 2 ? std::optional(Odd{.status = 416}) : std::nullopt; });
        CHECK(end.whole && end.ranges == Lines({"", "bytes=204800-", ""}) && end.has(changed));
        end = get(home, [](bool stored, int number) { return stored ? std::optional(number == 1 ? Odd{.until = kCut} : Odd{.tag = "\"v2\""}) : std::nullopt; });
        CHECK(end.whole && end.ranges == kThenTheRest && end.has(changed) && end.said.back().empty());
        // A server that can't go on, over a connection that keeps dropping, would fetch the same bytes for ever.
        end = get(home, [](bool stored, int) { return stored ? std::optional(Odd{.until = kCut, .whole = true}) : std::nullopt; });
        CHECK(end.problem == "The file had to start over too often. Retry when the connection is steady." && end.has("Hugging Face sent the file from the beginning. Starting over.") && end.ranges.size() == 5);
    }

    // Pause and Cancel work during a wait.
    for (const std::string how : {"pause", "cancel"}) {
        const UnfinishedDownload job = downloads::prepare(repository(), build());
        Hub hub([](bool stored, int number) { return stored ? std::optional(Odd{.until = kCut}) : number > 1 ? std::optional(Odd{.gone = true}) : std::nullopt; });
        std::atomic<bool> waiting{false};
        std::string outcome;
        std::error_code ignored;
        fs::remove(downloads::target_of(job.repository.id, build()), ignored);
        std::thread worker([&] {
            try {
                downloads::run(job, nullptr, nullptr, home, {hub.hub.url(), {"127.0.0.1"}, [] { std::this_thread::sleep_for(std::chrono::milliseconds(400)); }}, [&](const std::string&) { waiting = true; });
            } catch (const DownloadPaused&) {
                outcome = "pause";
            } catch (const Cancelled&) {
                outcome = "cancel";
            }
        });
        for (int tries = 0; !waiting && tries < 4000; tries++) std::this_thread::sleep_for(std::chrono::milliseconds(5));
        CHECK(waiting);
        CHECK(downloads::request_stop(job.key(), how, home));
        worker.join();
        const auto listed = downloads::unfinished(home);
        CHECK(outcome == how && fs::exists(downloads::partial_of(job.repository.id, build())) == (how == "pause"));
        CHECK(how == "pause" ? listed.size() == 1 && listed.front().problem.empty() && listed.front().done() == kCut : listed.empty());
        if (!listed.empty()) downloads::discard(listed.front(), home);
    }

    // A small disk in memory that really runs full, with Mason's own list on it as well.
    std::error_code none;
    if (const auto space = fs::space("/dev/shm", none); !none && space.available < (256u << 20)) {
        const fs::path disk = fs::path("/dev/shm") / ("mason-breaks-" + new_id()), filler = disk / "filler";
        fs::create_directories(disk);
        setenv("MASON_DATA_HOME", (disk / "data").c_str(), 1);
        {
            std::ofstream fill(filler, std::ios::binary);
            const std::string block(1 << 16, 'x');
            for (auto left = fs::space(disk).available; left > 500 * 1024; left = left > block.size() ? left - block.size() : 0) fill << block;
        }
        const End end = get(disk / "data", [](bool, int) { return std::nullopt; }, [&] { fs::remove(filler); });
        CHECK(end.problem == "The disk is full. Free some space, then retry.");
        CHECK(end.kept > 0 && end.kept < kSize - 200 * 1024 && end.retried == Lines({"bytes=" + std::to_string(end.kept) + "-"}));
        fs::remove_all(disk);
        setenv("MASON_DATA_HOME", home.c_str(), 1);
    } else {
        std::cerr << "  no small disk here, so a full one isn't tried\n";
    }
    CHECK(DownloadRetry::disk_words(ENOSPC) == "The disk is full. Free some space, then retry." && DownloadRetry::disk_words(EACCES).find("download folder") != std::string::npos);
    CHECK(DownloadRetry::line(DownloadRetry::busy, 121) == "Hugging Face asked Mason to wait. Trying again in 3 minutes." && DownloadRetry::line(DownloadRetry::lost, 7200) == "Connection lost. Trying again in 2 hours.");
}
