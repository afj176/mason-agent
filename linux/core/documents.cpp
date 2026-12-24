#include "documents.hpp"

#include "programs.hpp"

#include <sys/wait.h>
#include <unistd.h>

namespace mason::documents {

namespace {

std::string base64(const std::string& bytes) {
    static const char* alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    std::string text;
    for (size_t i = 0; i < bytes.size(); i += 3) {
        const unsigned a = static_cast<unsigned char>(bytes[i]), b = i + 1 < bytes.size() ? static_cast<unsigned char>(bytes[i + 1]) : 0, c = i + 2 < bytes.size() ? static_cast<unsigned char>(bytes[i + 2]) : 0;
        text += alphabet[a >> 2];
        text += alphabet[((a & 3) << 4) | (b >> 4)];
        text += i + 1 < bytes.size() ? alphabet[((b & 15) << 2) | (c >> 6)] : '=';
        text += i + 2 < bytes.size() ? alphabet[c & 63] : '=';
    }
    return text;
}

std::string extension(const std::string& path) { return to_lower(fs::path(path).extension().string()); }

std::string joined(const json& source) {
    if (source.is_string()) return source.get<std::string>();
    std::string out;
    if (source.is_array()) {
        for (const json& piece : source) {
            if (piece.is_string()) out += piece.get<std::string>();
        }
    }
    return out;
}

}  // namespace

std::string kind_of(const std::string& path) {
    const std::string ext = extension(path);
    if (ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".gif" || ext == ".webp") return "image";
    if (ext == ".pdf") return "pdf";
    if (ext == ".ipynb") return "notebook";
    return "";
}

std::string data_url(const std::string& path, const std::string& bytes) {
    std::string ext = extension(path).substr(1);
    if (ext == "jpg") ext = "jpeg";
    return "data:image/" + ext + ";base64," + base64(bytes);
}

std::string pdf_text(const std::string& file, const std::string& project, const CancelToken& cancel) {
    check_cancel(cancel);
    const std::string program = programs::find("pdftotext", project);
    if (program.empty()) throw Error("Reading a PDF needs pdftotext (the poppler-utils package), which is not installed.");
    // pdftotext (poppler-utils) writes the text to stdout; run directly, without a shell.
    int out[2];
    if (pipe(out) != 0) throw Error("The PDF could not be read.");
    const pid_t child = fork();
    if (child == 0) {
        dup2(out[1], 1);
        close(out[0]);
        close(out[1]);
        execl(program.c_str(), "pdftotext", "-layout", "-q", file.c_str(), "-", static_cast<char*>(nullptr));
        _exit(127);
    }
    close(out[1]);
    std::string text;
    char buffer[16384];
    ssize_t n;
    while ((n = read(out[0], buffer, sizeof buffer)) > 0) {
        if (text.size() < 8 * 1024 * 1024) text.append(buffer, static_cast<size_t>(n));
    }
    close(out[0]);
    int status = 0;
    if (child > 0) waitpid(child, &status, 0);
    if (child < 0 || !WIFEXITED(status) || WEXITSTATUS(status) != 0) throw Error("pdftotext could not read this PDF.");
    if (!is_valid_utf8(text)) {
        for (char& c : text) {
            if (static_cast<unsigned char>(c) >= 0x80) c = '?';
        }
    }
    return text;
}

std::string notebook_text(const std::string& bytes) {
    const json notebook = outside_json(bytes);
    if (!notebook.is_object() || !notebook.contains("cells") || !notebook["cells"].is_array()) throw Error("This .ipynb file is not a notebook Mason can read.");
    std::string out;
    int number = 0;
    for (const json& cell : notebook["cells"]) {
        if (!cell.is_object()) continue;
        number++;
        out += "# --- cell " + std::to_string(number) + " (" + cell.value("cell_type", "code") + ") ---\n";
        out += joined(cell.value("source", json())) + "\n";
        if (!cell.contains("outputs") || !cell["outputs"].is_array()) continue;
        for (const json& output : cell["outputs"]) {
            if (!output.is_object()) continue;
            std::string shown;
            if (output.contains("text")) shown = joined(output["text"]);
            else if (output.contains("data") && output["data"].is_object() && output["data"].contains("text/plain")) shown = joined(output["data"]["text/plain"]);
            else if (output.contains("ename")) shown = output.value("ename", "") + ": " + output.value("evalue", "");
            else if (output.contains("data") && output["data"].is_object() && output["data"].contains("image/png")) shown = "[an image]";
            if (!shown.empty()) out += "# output:\n" + utf8_prefix(shown, 4000) + "\n";
        }
    }
    return out;
}

}  // namespace mason::documents
