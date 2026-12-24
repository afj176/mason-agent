// "Commit & pull request" in a project that is a folder inside a repository: it offers what is in the project, and names it from
// the top of the repository, as a pull request does.
static void test_delivery_in_a_folder() {
    FolderProject p;
    p.run("git switch -q -c work");
    p.write("b.txt", "b\ncommitted\n");
    p.beside("top.txt", "top\ncommitted\n");
    p.commit("work");
    p.write("a.txt", "a\nmore\n");
    p.write("new one.txt", "new\n");
    fs::remove(p.box.project / "c.txt");
    p.beside("beside.txt", "mine\n");
    const std::string open = p.run("git status --porcelain -uall");
    const DeliveryReview review = delivery::review(p.workspace, "main");
    std::vector<std::string> names;
    std::set<std::string> all;
    for (const ReviewedPatch& patch : review.patches) {
        names.push_back(patch.path);
        all.insert(patch.hunk.id);
    }
    const std::string folder = "apps/web shop/";
    expect(join(names, ", ") == folder + "a.txt, " + folder + "b.txt, " + folder + "c.txt, " + folder + "new one.txt", "what the project has that main does not: " + join(names, ", "));
    if (names.empty()) return;
    const DeliveryDraft draft = delivery::draft(p.workspace, "main", review.revision, "The shop", all, p.box.home);
    const std::string held = p.run("git show --name-status --no-renames --format=%s " + draft.commit);
    expect(held == "The shop\n\nM\t" + folder + "a.txt\nM\t" + folder + "b.txt\nD\t" + folder + "c.txt\nA\t" + folder + "new one.txt", "the commit holds only that: " + held);
    expect(contains_text(draft.body, "- " + folder + "new one.txt\n") && contains_text(draft.body, "This is a selection of the checkout's changes."), "the pull request says what it is: " + draft.body);
    const std::optional<DeliveryDraft> current = delivery::current(p.workspace, p.box.home);
    expect(current && current->id == draft.id && p.run("git status --porcelain -uall") == open, "the draft is the project's, and the folder stays as it was");
}
