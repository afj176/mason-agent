#include "run_answers.hpp"

#include "agent.hpp"

namespace mason {

namespace {
/// A question with its own answers, or about nothing in particular, is asked every time.
std::string key_of(const ApprovalRequest& request) {
    if (!request.choices.empty() || request.subject.empty()) return "";
    return request.tool + "\n" + (request.exact.empty() ? request.subject : request.exact);
}
}  // namespace

std::optional<bool> RunAnswers::given(const ApprovalRequest& request) const {
    std::lock_guard<std::mutex> guard(lock_);
    const auto known = answers_.find(key_of(request));
    return known == answers_.end() ? std::nullopt : std::optional<bool>(known->second);
}

void RunAnswers::keep(const ApprovalRequest& request, bool answer) {
    const std::string key = key_of(request);
    if (key.empty()) return;
    std::lock_guard<std::mutex> guard(lock_);
    answers_[key] = answer;
}

void RunAnswers::clear() {
    std::lock_guard<std::mutex> guard(lock_);
    answers_.clear();
}

}  // namespace mason
