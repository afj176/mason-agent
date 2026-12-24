// The end of a session's row in the list (docs/design/review-fixes.md §5). A question shows only in the session that
// asked it, so the list says which one that is.
void test_session_list_marks() {
    Session works, other;
    works.id = "0a1b2c3d";
    other.id = "4e5f6a7b";
    const std::set<std::string> none;
    CHECK(row_mark(works, works.id, "", none, false) == RowMark::Working && row_mark(other, works.id, "", none, false) == RowMark::None);
    // The running request asks: its session needs the user, also while it has changes to look at, and no other one does.
    CHECK(row_mark(works, works.id, works.id, none, false) == RowMark::NeedsYou && row_mark(works, works.id, works.id, none, true) == RowMark::NeedsYou);
    CHECK(row_mark(other, works.id, works.id, none, false) == RowMark::None && row_mark(other, works.id, works.id, none, true) == RowMark::Review);
    // Answered, it works again.
    CHECK(row_mark(works, works.id, "", none, true) == RowMark::Working);
    // A background run that needs an OK.
    CHECK(row_mark(other, works.id, "", {other.id}, false) == RowMark::NeedsYou && row_mark(works, works.id, "", {other.id}, false) == RowMark::Working);
    // An answer that was a question waits until the user writes, and not while the next request runs there.
    works.ask = OpenAsk{};
    CHECK(row_mark(works, "", "", none, true) == RowMark::NeedsYou && row_mark(works, works.id, "", none, true) == RowMark::Working);
    CHECK(row_mark(other, "", "", none, true) == RowMark::Review && row_mark(other, "", "", none, false) == RowMark::None);
}
