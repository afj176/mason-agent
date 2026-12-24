#pragma once
// Questions wait in line, one at a time, in the order they came (docs/design/review-fixes.md §16): a run's own, those of the
// helpers that work for it, and those its commands bring when they want to reach a site.
#include <chrono>
#include <condition_variable>
#include <cstddef>
#include <functional>
#include <mutex>
#include <set>

namespace mason {

class QuestionLine {
public:
    /// A place in the line. Taking one waits until everyone who came before has left, or until `over` says that nobody needs
    /// the answer any more. Leaving lets the next one come up; whoever gives up while waiting lets nobody pass.
    class Place {
    public:
        explicit Place(QuestionLine& line, const std::function<bool()>& over = nullptr) : line_(line) {
            std::unique_lock<std::mutex> hold(line_.lock_);
            mine_ = line_.taken_++;
            line_.waiting_.insert(mine_);
            while (!(up_ = *line_.waiting_.begin() == mine_) && !(over && over())) line_.moved_.wait_for(hold, std::chrono::milliseconds(50));
        }
        ~Place() {
            {
                const std::lock_guard<std::mutex> hold(line_.lock_);
                line_.waiting_.erase(mine_);
            }
            line_.moved_.notify_all();
        }
        Place(const Place&) = delete;
        Place& operator=(const Place&) = delete;

        /// Whether its turn has come. It has not when the wait was given up.
        bool up() const { return up_; }

    private:
        QuestionLine& line_;
        size_t mine_ = 0;
        bool up_ = false;
    };

private:
    std::mutex lock_;
    std::condition_variable moved_;
    size_t taken_ = 0;
    std::set<size_t> waiting_;
};

/// How long the user has been waited for. Waits at the same time count once: a site can be asked about while another
/// question is open.
class WaitClock {
    using Clock = std::chrono::steady_clock;

public:
    class Wait {
    public:
        explicit Wait(WaitClock& clock) : clock_(clock) {
            const std::lock_guard<std::mutex> hold(clock_.lock_);
            if (clock_.open_++ == 0) clock_.since_ = Clock::now();
        }
        ~Wait() {
            const std::lock_guard<std::mutex> hold(clock_.lock_);
            if (--clock_.open_ == 0) clock_.before_ += Clock::now() - clock_.since_;
        }
        Wait(const Wait&) = delete;
        Wait& operator=(const Wait&) = delete;

    private:
        WaitClock& clock_;
    };

    /// All of it so far, a wait that goes on now included.
    std::chrono::milliseconds waited() const {
        const std::lock_guard<std::mutex> hold(lock_);
        return std::chrono::duration_cast<std::chrono::milliseconds>(before_ + (open_ > 0 ? Clock::now() - since_ : Clock::duration::zero()));
    }
    void start_over() {
        const std::lock_guard<std::mutex> hold(lock_);
        before_ = Clock::duration::zero();
        since_ = Clock::now();
    }

private:
    mutable std::mutex lock_;
    int open_ = 0;
    Clock::time_point since_;
    Clock::duration before_{};
};

}  // namespace mason
