// Generation settings kept for one model connection: how the model picks its words when it works as the coding
// agent. A setting left unset is not sent, so the server's own default applies. Top K, Min P and repeat penalty are
// llama.cpp's; another server may ignore them.
#pragma once

#include <map>

#include "gguf_file.hpp"
#include "model.hpp"
#include "util.hpp"

namespace mason {

struct GenerationField {
    std::string key, label;
    double low, high;
    bool whole;
};

namespace generation {
const std::vector<GenerationField>& fields();
/// Says that the settings can't be read; empty when they can.
std::string problem(const fs::path& home = data_home());
/// The settings kept for a connection (a server and a model on it), by request field.
std::map<std::string, double> values(const ModelEndpoint& endpoint, const fs::path& home = data_home());
/// The same settings as they go in a request: whole numbers where the server expects them.
json body(const ModelEndpoint& endpoint, const fs::path& home = data_home());
/// A value as it is shown: no trailing zeros, and no decimal point for a whole-number field.
std::string shown(double value, const GenerationField& field);
/// What is used for a setting nobody set (docs/design/model-fit.md, section 8): what the model's author recommends, from
/// its file, and what the running server says it uses.
struct Defaults {
    gguf::Sampling author, server;
};
/// The sampling a request starts from when it sends none, from a server's /props.
gguf::Sampling parse_props(const json& props);
/// Asks the server, and reads the model's file: `path`, or the one a server on this computer names. It waits for the
/// server for up to 3 seconds, so not for the main loop.
Defaults defaults(const ModelEndpoint& endpoint, const std::string& path = "", const CancelToken& cancel = nullptr);
/// "0.005 · set by the model", "0.8 · server default" or "Model default".
std::string unset(const GenerationField& field, const Defaults& defaults);
/// The /generation command, shared by the command line and the app.
std::string command(const std::string& rest, const std::optional<ModelEndpoint>& endpoint, const fs::path& home = data_home(), const Defaults& defaults = {});
extern const char* const kHelp;
}  // namespace generation

}  // namespace mason
