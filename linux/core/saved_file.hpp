// A saved file that can't be read is never written over, because everything in it would be lost (docs/design/review-fixes.md
// §26). What the user entered, such as servers, notes and the lists of sites and apps, stays as it is: the change is refused
// and the file named. What Mason remembers for itself is put aside under another name, and a new file begins.
//
// `make` turns the JSON in a file into what its reader works with, and throws when it is something else. It is given null
// when there is no file yet, or nothing in it. `what` says what the file holds, in the user's words: "The saved notes".
#pragma once
#include "util.hpp"

namespace mason::saved_file {

/// A change that was not made, because the file can't be read. Its words name the file.
struct Refused : Error {
    using Error::Error;
};

/// For `make`: a list or an object, an empty one when there is none yet.
json list(const json& saved);
json object(const json& saved);

namespace detail {
/// What is in the file. Nothing when there is none, or only blanks and the zero bytes a power cut can leave. Throws when it
/// can't be opened.
std::string text(const fs::path& path);
json parsed(const std::string& text);
/// Notes whether this program could read the file when it last tried. Where it could not, it goes on with defaults, and
/// those are not to be saved, also when the file is right again by then. Once nothing is in it any more, or it is gone,
/// there is nothing to lose.
void tried(const fs::path& path, bool well);
bool unread(const fs::path& path);
Error shown(const std::string& what, const fs::path& path);
Refused refused(const std::string& what, const fs::path& path);
/// Renames it to NAME.damaged.json, or to the next free number after that, and returns the new name.
std::string put_aside(const fs::path& path);

template <class Make>
auto look(const fs::path& path, const Make& make) {
    try {
        auto found = make(parsed(text(path)));
        tried(path, true);
        return found;
    } catch (const std::exception&) {
        tried(path, false);
        throw;
    }
}
}  // namespace detail

/// What the file holds. "WHAT could not be read: NAME.json." is thrown when it can't be read as that.
template <class Make>
auto read(const fs::path& path, const std::string& what, const Make& make) -> decltype(make(json())) {
    try {
        return detail::look(path, make);
    } catch (const std::exception&) {
        throw detail::shown(what, path);
    }
}

/// The same for those who only go on without it. Where the list is shown, `problem` says why it is empty.
template <class Make>
auto read_or_nothing(const fs::path& path, const Make& make) -> decltype(make(json())) {
    try {
        return detail::look(path, make);
    } catch (const std::exception&) {
        return make(json());
    }
}

/// What a step says when the user's "Always" could not be saved: “Always” was not saved: WHY. It still counts where it was given.
std::string always_unsaved(const std::exception& why);

/// The sentence for a file whose name says nothing to the user, or that work waits for: it gives the whole path.
std::string unread_at(const std::string& what, const fs::path& path);

/// The sentence `read` would throw; "" when the file can be read, or there is none.
template <class Make>
std::string problem(const fs::path& path, const std::string& what, const Make& make) {
    try {
        read(path, what, make);
        return "";
    } catch (const std::exception& error) {
        return error.what();
    }
}

/// What the file holds, to change it. "WHAT could not be read, so nothing was changed. …" is thrown when it can't be read.
template <class Make>
auto to_change(const fs::path& path, const std::string& what, const Make& make) -> decltype(make(json())) {
    try {
        return detail::look(path, make);
    } catch (const std::exception&) {
        throw detail::refused(what, path);
    }
}

/// Replaces the file with `text`, which says what this program has in memory.
template <class Make>
void write(const fs::path& path, const std::string& text, const std::string& what, const Make& make) {
    if (detail::unread(path)) throw detail::refused(what, path);
    to_change(path, what, make);
    write_file_atomic(path, text);
}

/// For what Mason remembers for itself: what the file holds. One that can't be understood is put aside first, and then
/// there is none; `aside` gets the name it was given. One that can't be opened stays where it is, and this throws.
template <class Make>
auto read_or_put_aside(const fs::path& path, const Make& make, std::string* aside = nullptr) -> decltype(make(json())) {
    const std::string text = detail::text(path);
    try {
        return make(detail::parsed(text));
    } catch (const std::exception&) {
    }
    const std::string kept = detail::put_aside(path);
    if (aside) *aside = kept;
    return make(json());
}

}  // namespace mason::saved_file
