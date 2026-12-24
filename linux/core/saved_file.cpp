#include "saved_file.hpp"

#include <fstream>
#include <iterator>
#include <mutex>
#include <set>
#include <string_view>

namespace mason::saved_file {

json list(const json& saved) {
    if (saved.is_null()) return json::array();
    if (!saved.is_array()) throw Error("Not a list.");
    return saved;
}

json object(const json& saved) {
    if (saved.is_null()) return json::object();
    if (!saved.is_object()) throw Error("Not an object.");
    return saved;
}

std::string unread_at(const std::string& what, const fs::path& path) { return what + " could not be read. Repair or remove this file first: " + path.string(); }

std::string always_unsaved(const std::exception& why) { return std::string("“Always” was not saved: ") + why.what(); }

namespace detail {

namespace {
struct Unread {
    std::mutex lock;
    std::set<fs::path> paths;
};
Unread& known() {
    static Unread all;
    return all;
}
}  // namespace

std::string text(const fs::path& path) {
    std::error_code failure;
    const fs::file_status status = fs::status(path, failure);
    if (status.type() == fs::file_type::not_found) return "";
    if (!fs::is_regular_file(status)) throw Error("Cannot read " + path.string() + ".");
    std::ifstream in(path, std::ios::binary);
    if (!in) throw Error("Cannot read " + path.string() + ".");
    // Read this way, an error in the middle of the file is thrown too, and a part is never taken for the whole.
    const std::string all{std::istreambuf_iterator<char>(in), std::istreambuf_iterator<char>()};
    constexpr std::string_view nothing(" \t\r\n\0", 5);
    const size_t first = all.find_first_not_of(nothing);
    return first == std::string::npos ? "" : all.substr(first, all.find_last_not_of(nothing) - first + 1);
}

json parsed(const std::string& text) {
    if (nests_too_deep(text)) throw Error("It nests too deep.");
    return text.empty() ? json() : json::parse(text);
}

void tried(const fs::path& path, bool well) {
    std::lock_guard<std::mutex> guard(known().lock);
    if (well) known().paths.erase(path);
    else known().paths.insert(path);
}

bool unread(const fs::path& path) {
    {
        std::lock_guard<std::mutex> guard(known().lock);
        if (known().paths.count(path) == 0) return false;
    }
    try {
        return !text(path).empty();
    } catch (const std::exception&) {
        return true;
    }
}

Error shown(const std::string& what, const fs::path& path) { return Error(what + " could not be read: " + path.filename().string() + "."); }

Refused refused(const std::string& what, const fs::path& path) { return Refused(what + " could not be read, so nothing was changed. Repair or remove this file first: " + path.string()); }

std::string put_aside(const fs::path& path) {
    for (int number = 1;; number++) {
        const std::string name = path.stem().string() + ".damaged" + (number == 1 ? "" : "-" + std::to_string(number)) + path.extension().string();
        std::error_code failure;
        if (fs::exists(fs::symlink_status(path.parent_path() / name, failure))) continue;
        fs::rename(path, path.parent_path() / name, failure);
        if (failure) throw Error("Cannot write " + path.string() + ": " + failure.message());
        tried(path, true);
        return name;
    }
}

}  // namespace detail

}  // namespace mason::saved_file
