#pragma once
#include <map>
#include <mutex>
#include <optional>
#include <string>

namespace mason {

struct ApprovalRequest;

/// What the user answered during one run (docs/design/review-fixes.md §8). A "no" holds for that host, for exactly that
/// command and for exactly that edit: a model that asks again hears it, and the user is not asked twice. Any message from
/// the user, or an answer to a question, clears it.
class RunAnswers {
public:
    /// The answer this exact question already has, or nothing when the user has to be asked.
    std::optional<bool> given(const ApprovalRequest& request) const;
    bool declined(const ApprovalRequest& request) const { return given(request) == std::optional<bool>(false); }
    void keep(const ApprovalRequest& request, bool answer);
    void clear();

private:
    mutable std::mutex lock_;
    std::map<std::string, bool> answers_;
};

}  // namespace mason
