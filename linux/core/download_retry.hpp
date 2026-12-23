// How a model download goes on after a break (docs/design/review-fixes.md §21). It never deletes what it has. "Too many
// requests" waits as long as the server says; a dropped connection is tried again after 1, 2, 4, 8 and 16 seconds, and the
// count starts over when bytes arrive. After that it stops, and Retry goes on from the same place.
#pragma once
#include <chrono>
#include <filesystem>
#include <functional>
#include <map>
#include <optional>
#include <string>

namespace mason {

class DownloadRetry {
public:
    /// What broke a download off, when asking again can help: the bytes stopped coming; Hugging Face's answer says nothing
    /// about the file (it didn't come in time, the server has trouble, an address it gave has run out); it asked to wait.
    static constexpr const char* lost = "Connection lost.";
    static constexpr const char* silent = "Hugging Face didn’t answer.";
    static constexpr const char* busy = "Hugging Face asked Mason to wait.";
    static constexpr const char* changed = "The file changed on Hugging Face. Starting over.";
    static constexpr const char* not_continued = "Hugging Face sent the file from the beginning. Starting over.";
    static constexpr const char* too_often = "The file had to start over too often. Retry when the connection is steady.";

    /// Bytes arrived, so the connection works.
    void arrived() { tries_ = 0; }
    /// How many seconds to wait before asking again; `named` is the time the server asked for, 0 when it named none.
    /// Nothing when only the person can help.
    std::optional<int> next(int named);

    /// "Connection lost. Trying again in 8 seconds."
    static std::string line(const std::string& what, int seconds);
    /// What a download says that stopped after its last try.
    static std::string kept(const std::string& what) { return what + " What is here so far is kept."; }
    /// Mason has no place for a Hugging Face account on this computer, so the page is where the terms are and the file comes from.
    static std::string refused(const std::string& repository);
    /// How many seconds an answer asks to wait (header names in lower case): Retry-After in seconds or as a date, by the
    /// server's own clock, else when Hugging Face's RateLimit header says the count starts again ("resolvers";r=0;t=120).
    /// 0 when it doesn't say.
    static int asked(const std::map<std::string, std::string>& headers);
    /// What went wrong with the disk (an errno), in plain words.
    static std::string disk_words(int error);
    /// A full disk has no room for Mason's own small files either, such as the list of downloads. The last bit of the
    /// file that filled it makes some; it is fetched again with the rest.
    static void make_room(const std::filesystem::path& file);

private:
    int tries_ = 0;
};

/// The sentence under a download that says why nothing arrives. It goes when bytes arrive; the one about starting over stays
/// long enough to be read.
class DownloadNote {
public:
    /// `tell` gets the sentence, and an empty one when it goes.
    explicit DownloadNote(std::function<void(const std::string&)> tell) : tell_(std::move(tell)) {}
    void say(const std::string& text, bool stays = false);
    void arrived() {
        if (shown_ && std::chrono::steady_clock::now() >= until_) end();
    }
    /// The file is here, or the download stopped.
    void end();

private:
    std::function<void(const std::string&)> tell_;
    std::chrono::steady_clock::time_point until_;
    bool shown_ = false;
};

}  // namespace mason
