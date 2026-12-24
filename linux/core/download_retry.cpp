#include "download_retry.hpp"

#include <algorithm>
#include <cerrno>
#include <ctime>
#include <curl/curl.h>
#include <utility>

#include "rx.hpp"

namespace mason {

namespace {
constexpr int kWaits[] = {1, 2, 4, 8, 16};
constexpr int kMost = static_cast<int>(std::size(kWaits));

std::string time_text(int seconds) {
    const auto [count, unit] = seconds < 120 ? std::pair(seconds, "second") : seconds < 7200 ? std::pair((seconds + 59) / 60, "minute") : std::pair((seconds + 3599) / 3600, "hour");
    return std::to_string(count) + " " + unit + (count == 1 ? "" : "s");
}
}  // namespace

std::optional<int> DownloadRetry::next(int named) {
    // A server that names a time is waited for however often it does; the series is the least that is waited.
    if (named <= 0 && tries_ >= kMost) return std::nullopt;
    const int wait = kWaits[std::min(tries_, kMost - 1)];
    tries_++;
    return std::max(wait, named);
}

std::string DownloadRetry::line(const std::string& what, int seconds) { return what + " Trying again " + (seconds > 0 ? "in " + time_text(seconds) : "now") + "."; }

std::string DownloadRetry::refused(const std::string& repository) {
    return "Access required. Accept the terms at https://huggingface.co/" + repository + " and download the file there, then add its folder to Mason.";
}

int DownloadRetry::asked(const std::map<std::string, std::string>& headers) {
    const auto header = [&](const char* name) {
        const auto found = headers.find(name);
        return found == headers.end() ? std::string() : found->second;
    };
    double wait = -1;
    if (const std::string after = header("retry-after"); !after.empty()) {
        if (after.find_first_not_of("0123456789") == std::string::npos) wait = std::strtod(after.c_str(), nullptr);
        else if (const time_t when = curl_getdate(after.c_str(), nullptr); when >= 0) {
            const time_t now = curl_getdate(header("date").c_str(), nullptr);
            wait = std::max(0.0, std::difftime(when, now >= 0 ? now : std::time(nullptr)));
        }
    }
    static const rx::regex reset(R"(;\s*t=(\d{1,6}))");
    const std::string limits = header("ratelimit");
    if (rx::smatch found; wait < 0 && rx::regex_search(limits, found, reset)) wait = std::strtod(found[1].str().c_str(), nullptr);
    return wait < 0 ? 0 : static_cast<int>(std::clamp(wait, 1.0, 86400.0));
}

std::string DownloadRetry::disk_words(int error) {
    if (error == ENOSPC || error == EDQUOT) return "The disk is full. Free some space, then retry.";
    return "The download folder can't be used right now. Check that it is still there and that you may write to it, then retry.";
}

void DownloadRetry::make_room(const std::filesystem::path& file) {
    constexpr std::uintmax_t bit = 256 * 1024;
    std::error_code failure;
    const std::uintmax_t size = std::filesystem::file_size(file, failure);
    if (!failure) std::filesystem::resize_file(file, size > bit ? size - bit : 0, failure);
}

void DownloadNote::say(const std::string& text, bool stays) {
    shown_ = true;
    until_ = std::chrono::steady_clock::now() + std::chrono::seconds(stays ? 10 : 0);
    if (tell_) tell_(text);
}

void DownloadNote::end() {
    if (std::exchange(shown_, false) && tell_) tell_("");
}

}  // namespace mason
