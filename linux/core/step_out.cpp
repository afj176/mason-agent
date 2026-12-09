#include "step_out.hpp"

namespace mason::step_out {

const char* const kTitle = "Run outside the sandbox?";

const char* const kHint =
    "This ran inside the Auto sandbox: commands have no internet unless the session's internet setting asks, "
    "and only the project is writable. If the sandbox caused this failure (a package restore or download, a compiler or tool the sandbox refused, "
    "a write outside the project the sandbox blocked), run the same command again with outside_sandbox true and a short reason; the user is asked first. "
    "Do not use it for failures in the project's own code.";

const char* const kFields =
    " In Auto, add outside_sandbox: true with a short reason to ask the user to run this one command outside the sandbox, "
    "only when the sandbox blocks a step the request needs (a package restore, a compiler the sandbox does not admit). Leave both out otherwise.";

bool asked(const json& arguments) { return arguments.is_object() && (arguments.contains("outside_sandbox") || arguments.contains("reason")); }

bool wanted(const json& arguments, Permission permission) {
    if (!arguments.is_object() || !arguments.contains("outside_sandbox") || !arguments["outside_sandbox"].is_boolean()) throw Error("outside_sandbox must be true or false, together with reason.");
    if (!arguments.contains("reason") || !arguments["reason"].is_string()) throw Error("reason must be a short sentence, together with outside_sandbox.");
    const bool want = arguments["outside_sandbox"].get<bool>();
    const std::string reason = trim(arguments["reason"].get<std::string>());
    if (want && (reason.empty() || utf8_length(reason) > kReasonLimit)) {
        throw Error("outside_sandbox needs a nonblank reason of at most " + std::to_string(kReasonLimit) + " characters saying what the sandbox blocks.");
    }
    return want && permission == Permission::Auto;
}

std::string detail(const std::string& reason, const std::string& directory) {
    return "Why: " + trim(reason) + "\n\nWorking directory: " + directory +
           "\n\nThis one command runs outside the Auto sandbox, with your Linux account, internet and environment, like a reviewed command. "
           "Later commands go back into the sandbox. Deadline: 120 seconds. Interactive input is unavailable.";
}

std::string receipt(const std::string& subject) { return "Outside the sandbox · " + subject; }

std::string with_hint(const std::string& result) {
    json parsed = json::parse(result, nullptr, false);
    if (parsed.is_object()) {
        parsed["sandbox"] = kHint;
        return parsed.dump(-1, ' ', false, json::error_handler_t::replace);
    }
    return result + "\n" + kHint;
}

}  // namespace mason::step_out
