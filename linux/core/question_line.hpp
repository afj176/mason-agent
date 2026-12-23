#pragma once
// Questions wait in line, one at a time, in the order they came (docs/design/review-fixes.md §16). Helpers that work side
// by side share the line of the request they work for.
#include <condition_variable>
#include <cstddef>
#include <mutex>

namespace mason {

class QuestionLine {
public:
    /// A place in the line. Taking one waits until everyone who came before has left; leaving lets the next one come up.
    class Place {
    public:
        explicit Place(QuestionLine& line) : line_(line) {
            std::unique_lock<std::mutex> hold(line_.lock_);
            const size_t mine = line_.taken_++;
            line_.moved_.wait(hold, [&] { return line_.up_ == mine; });
        }
        ~Place() {
            {
                const std::lock_guard<std::mutex> hold(line_.lock_);
                line_.up_++;
            }
            line_.moved_.notify_all();
        }
        Place(const Place&) = delete;
        Place& operator=(const Place&) = delete;

    private:
        QuestionLine& line_;
    };

private:
    std::mutex lock_;
    std::condition_variable moved_;
    size_t taken_ = 0, up_ = 0;
};

}  // namespace mason
