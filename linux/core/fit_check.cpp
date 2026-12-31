#include "fit_check.hpp"

#include <fcntl.h>
#include <sys/stat.h>
#include <unistd.h>

#include <algorithm>
#include <cerrno>
#include <map>
#include <mutex>
#include <numeric>

namespace mason {

namespace {

/// Writes a file of `length` bytes that begins with `first`. Whether the rest of it takes no room on the disk.
bool sparse(const fs::path& path, const std::string& first, int64_t length) {
    const int file = ::open(path.c_str(), O_CREAT | O_EXCL | O_WRONLY | O_CLOEXEC, 0600);
    if (file < 0) return false;
    size_t written = 0;
    bool whole = true;
    while (whole && written < first.size()) {
        const ssize_t part = ::write(file, first.data() + written, first.size() - written);
        if (part > 0) written += static_cast<size_t>(part);
        else whole = part < 0 && errno == EINTR;
    }
    struct stat now {};
    // A disk may set the blocks aside a little later, or keep a few more for its own lists.
    whole = whole && ::ftruncate(file, static_cast<off_t>(length)) == 0 && ::fstat(file, &now) == 0 && static_cast<int64_t>(now.st_size) == length &&
            static_cast<int64_t>(now.st_blocks) * 512 <= static_cast<int64_t>(first.size()) + (1 << 20);
    ::close(file);
    return whole;
}

/// Whether this folder's disk leaves out the empty part of a file: tried once, with a small one.
bool leaves_out(const fs::path& folder) {
    const fs::path tried = folder / "tried";
    const bool good = sparse(tried, "GGUF", 64LL << 20);
    std::error_code failure;
    fs::remove(tried, failure);
    return good;
}

std::mutex homes_lock;
/// The data folders that were cleaned, and whether their disk can do it.
std::map<std::string, bool> homes;

}  // namespace

std::unique_ptr<FitCheck> FitCheck::open(const fs::path& home) {
    const fs::path all = home / kFolder;
    std::error_code failure;
    {
        std::lock_guard<std::mutex> guard(homes_lock);
        const auto known = homes.find(home.string());
        if (known != homes.end() && !known->second) return nullptr;
        if (known == homes.end()) {
            // Another Mason may be asking right now, so only what is older than any question goes.
            std::vector<fs::path> old;
            for (auto item = fs::directory_iterator(all, failure); !failure && item != fs::directory_iterator(); item.increment(failure)) {
                std::error_code unread;
                const auto changed = item->last_write_time(unread);
                if (!unread && item->is_directory(unread) && !item->is_symlink(unread) && fs::file_time_type::clock::now() - changed > std::chrono::hours(1)) old.push_back(item->path());
            }
            for (const fs::path& folder : old) fs::remove_all(folder, failure);
        }
    }
    const fs::path mine = all / new_id();
    failure.clear();
    fs::create_directories(mine, failure);
    if (failure) return nullptr;
    std::unique_ptr<FitCheck> made(new FitCheck(mine));
    std::lock_guard<std::mutex> guard(homes_lock);
    const auto [known, fresh] = homes.try_emplace(home.string(), false);
    if (fresh) known->second = leaves_out(mine);
    return known->second ? std::move(made) : nullptr;
}

FitCheck::~FitCheck() {
    std::error_code failure;
    fs::remove_all(folder_, failure);
}

bool FitCheck::add(const std::string& file, const std::string& first, int64_t length) {
    if (static_cast<int64_t>(first.size()) > length) return false;
    const fs::path path = folder_ / fs::path(file).filename();
    if (!sparse(path, first, length)) return false;
    std::lock_guard<std::mutex> guard(lock_);
    parts_.push_back(path.string());
    return true;
}

std::string FitCheck::model() const {
    std::lock_guard<std::mutex> guard(lock_);
    return parts_.empty() ? "" : *std::min_element(parts_.begin(), parts_.end());
}

// ---- weights --------------------------------------------------------------------------------------------------------

std::optional<BuildWeights> BuildWeights::of(const std::optional<gguf::Tensors>& tensors, const MemoryProfile& profile) {
    if (!tensors || tensors->chip() <= 0) return std::nullopt;
    const int ahead = profile.prediction ? profile.prediction->layers : 0;
    if (tensors->predicts != (ahead > 0) || (ahead > 0 && tensors->layers.size() != static_cast<size_t>(profile.blocks))) return std::nullopt;
    BuildWeights weights;
    if (ahead > 0) weights.ahead = std::accumulate(tensors->layers.end() - std::min<std::ptrdiff_t>(ahead, std::ssize(tensors->layers)), tensors->layers.end(), 0.0);
    weights.chip = tensors->chip() - weights.ahead;
    weights.host = tensors->host;
    weights.tied = tensors->has_output ? 0 : tensors->embedding;
    weights.layer_bits = tensors->layer_bits();
    return weights;
}

MemoryProfile BuildWeights::on(MemoryProfile profile) const {
    if (layer_bits > 0) profile.layer_bits = layer_bits;
    if (profile.prediction) profile.prediction->weight_bytes = ahead;
    if (!profile.tensors) return profile;
    gguf::Tensors& own = *profile.tensors;
    const double before = own.chip() - (own.has_output ? 0 : own.embedding), part = before > 0 ? std::max(0.0, chip - tied) / before : 1;
    own.rest *= part;
    for (double& layer : own.layers) layer *= part;
    for (double& layer : own.experts) layer *= part;
    own.host = host;
    // The word table that is on the chip only when there is no output table.
    if (!own.has_output) own.embedding = tied;
    return profile;
}

}  // namespace mason
