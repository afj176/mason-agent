// An independent read of what a session changed, by the model in use in a context of its own (/review changes).
#pragma once
#include "model.hpp"
#include "planning.hpp"

namespace mason {

/// What a review found in a change, kept only when it points at a real line.
struct ReviewFindings {
    std::vector<ReviewComment> comments;
    int dropped = 0;  ///< Findings whose quoted evidence was not on the line they named; they are not shown as fact.
    std::vector<std::string> files;
};

namespace review {
/// Asks the model to read the files a session changed and report defects. Each finding must quote text from the line
/// it names; one that does not is dropped rather than shown. The findings come back as comments on those lines.
ReviewFindings findings(const Session& session, const Workspace& workspace, ChatModel& model, const CancelToken& cancel = nullptr);
/// What to tell the user about a review.
std::string summary(const ReviewFindings& found);
}  // namespace review

}  // namespace mason
