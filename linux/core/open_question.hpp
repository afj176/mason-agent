#pragma once
// A question on its way from the thread that asks it to the one that shows it, and the answer on its way back
// (docs/design/review-fixes.md §16).
#include "agent.hpp"

#include <chrono>
#include <condition_variable>
#include <functional>
#include <memory>
#include <mutex>
#include <optional>

namespace mason {

/// What a run asks now. An agent asks one question at a time, but the one a program still shows may be gone already, so an
/// answer names its question and reaches no other.
template <typename Answer>
class OpenQuestion {
public:
    /// Asks, and waits for the answer. Nothing when nobody needs it any more (ApprovalRequest::over). `changed` is called,
    /// on this thread, when there is a question to show and when it has gone.
    std::optional<Answer> ask(ApprovalRequest request, const std::function<void()>& changed = nullptr) {
        std::shared_ptr<const ApprovalRequest> mine;
        {
            const std::lock_guard<std::mutex> hold(lock_);
            request.number = ++asked_;
            mine = now_ = std::make_shared<const ApprovalRequest>(std::move(request));
            answer_.reset();
        }
        if (changed) changed();
        std::optional<Answer> given;
        {
            std::unique_lock<std::mutex> hold(lock_);
            while (!answer_ && !(mine->over && mine->over())) answered_.wait_for(hold, std::chrono::milliseconds(50));
            given = std::move(answer_);
            now_.reset();
        }
        if (changed) changed();
        return given;
    }

    /// The question to show, until it is answered or taken back.
    std::shared_ptr<const ApprovalRequest> now() const {
        const std::lock_guard<std::mutex> hold(lock_);
        return answer_ ? nullptr : now_;
    }

    /// Answers the question with this number. False when that one is not asked any more; then nothing happens.
    bool answer(size_t number, Answer given) {
        {
            const std::lock_guard<std::mutex> hold(lock_);
            if (!now_ || now_->number != number || answer_) return false;
            answer_ = std::move(given);
        }
        answered_.notify_all();
        return true;
    }

private:
    mutable std::mutex lock_;
    std::condition_variable answered_;
    std::shared_ptr<const ApprovalRequest> now_;
    std::optional<Answer> answer_;
    size_t asked_ = 0;
};

}  // namespace mason
