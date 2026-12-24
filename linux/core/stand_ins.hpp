// What stands in for the protected files and folders a project does not have, while a sandboxed command runs
// (docs/design/sandbox.md §3). They are made just before the command and are read-only in it, so it can't make them itself.
#pragma once
#include "util.hpp"

namespace mason::sandbox {

/// One of them: an empty folder, or a file that holds `content`.
struct StandIn {
    std::string path;
    bool folder = true;
    std::string content = "";
};

/// The ones a command needs. Those that are missing are made, and the last command that uses them removes them, also when
/// the others belong to another Mason: a list in Mason's data says which ones are Mason's, and each command holds a shared
/// lock on those it uses. So nothing goes from under a command that still runs, what a killed Mason left goes after the
/// next command, and an empty folder of the user's own stays.
class StandIns {
public:
    explicit StandIns(const std::vector<StandIn>& wanted);
    ~StandIns();
    StandIns(const StandIns&) = delete;
    StandIns& operator=(const StandIns&) = delete;
    /// The empty folders among them that lie in this one, by name.
    std::vector<std::string> folders(const std::string& folder) const;

private:
    std::vector<StandIn> used_;
    int file_ = -1;  ///< the list, which the locks are on
};

}  // namespace mason::sandbox
