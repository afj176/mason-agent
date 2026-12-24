// Taking files from one recorded version to another (docs/design/review-fixes.md §2 and §3): Undo, Redo, Rewind and
// "Undo this file" all write through here. A file that changed since is left alone, and so is one whose version can't
// be read any more.
#pragma once
#include "harness.hpp"

namespace mason::put_back {

/// The two sides of a recorded change as bytes: the text, or Mason's copy of it; nothing when there was no file.
/// `readable` turns false when that copy is gone.
std::optional<std::string> before(const FileChange& change, const BlobStore& blobs, bool& readable);
std::optional<std::string> after(const FileChange& change, const BlobStore& blobs, bool& readable);
/// Where the change begins: at FileChange::since when it has one, else as `before`.
std::optional<std::string> begins(const FileChange& change, const BlobStore& blobs, bool& readable);

/// Why a change can't be taken back, in words; empty when it can. Its earlier version may be gone from Git. And a record
/// that does not say what else was in the folder (FileChange::noted) may call a file new that was there all along: the
/// file system knows when it was made.
std::string why_not(const Workspace& workspace, const Turn& turn, const FileChange& change);

/// One file, from the version it should still have to the one it gets.
struct Step {
    std::string path;
    std::optional<std::string> from, to;
    std::string why = "";  ///< Set for a file that stays as it is, in words.
    bool readable = true;  ///< False when Mason's own copy of one of the two is gone.
    bool runs = false;     ///< The file can be run when it comes back.
    bool saved = false;    ///< It goes back to a version the user saved while the request ran.
};
/// The steps that undo a request's changes, or make them again. Neither goes past a version the user saved meanwhile.
std::vector<Step> steps(const Workspace& workspace, const Turn& turn, const BlobStore& blobs, bool redo = false);
/// The files this request left that Mason could not read (Turn::unread), as steps that write nothing: one that is what it
/// was needs no word, and any other counts as changed since.
std::vector<Step> unread(const Turn& turn, const BlobStore& blobs);

/// Marks a request undone, as the last one so far, or made again. One that is undone already keeps its place.
void mark_undone(Session& session, Turn& turn, bool undone);
/// The request Redo makes again: the one undone last. Requests an older version undid have no order, so when only those
/// are left it is the earliest of the last ones undone in a row. Null when there is none.
Turn* undone_last(Session& session);

using Reasons = std::vector<std::pair<std::string, std::string>>;  ///< A path, and why in words.
struct Moved {
    std::vector<std::string> done;       ///< Files that were written or removed.
    std::vector<std::string> same;       ///< Files that already are as they should be.
    std::vector<std::string> conflicts;  ///< Files that changed since, left alone.
    Reasons kept;                        ///< Files that could not be put back.
    std::vector<std::string> ran;        ///< Of the files that were removed, those that could be run.
    std::vector<std::string> saved;      ///< Of `done`, those that went back to a version the user saved while the request ran.
};
/// Files that go come first, so a folder can take the place of a file and a file that of a folder. One file that can't
/// be written does not leave the others half way.
Moved move(const Workspace& workspace, const std::vector<Step>& steps);
/// The session's records of files that went and could be run say so, for when they are brought back.
void remember(Session& session, const Moved& moved);
/// The user's changes in the Design tab after Undo or Redo of a request, `moved` being what became of its files. Nothing is
/// left of the changes to a file that went along. A file that stayed because of one is the user's with all that is in it,
/// so `Undo file` goes back to before the request.
void follow_design(Session& session, const Workspace& workspace, const Turn& turn, const Moved& moved);
/// Tells the model with the next request what became of its files. What waits for that request already stays before it:
/// after /compact that is the summary of the whole conversation.
void tell(Session& session, const std::string& sentence);

/// "a.txt (its version can't be read from Git), b.txt (it could not be written) and 3 more"
std::string words(const Reasons& kept);
/// "a.txt went back to the version you saved during the run." Empty when no file did.
std::string saved_words(const std::vector<std::string>& paths);

}  // namespace mason::put_back
