// docs/design/review-fixes.md §3: the commit after a run, and pictures that Git LFS keeps.

/// Git LFS keeps a pointer in the repository. When the file's time is not the one Git noted, Git lists the picture as changed
/// although it is the one the pointer names: Mason asks without running the filter.
static void test_commit_of_a_picture_nobody_changed() {
    Committed whole;
    FolderProject folder;
    for (Committed* p : std::vector<Committed*>{&whole, &folder}) {
        const std::string what = p == &whole ? "a repository" : "a folder in one", picture = "one picture\n";
        Sha256 hash;
        hash.update(picture.data(), picture.size());
        p->write(".gitattributes", "*.png filter=lfs -text\n");
        for (const std::string name : {"1", "2", "3"}) p->write(name + ".png", "version https://git-lfs.github.com/spec/v1\noid sha256:" + hash.hex() + "\nsize " + std::to_string(picture.size()) + "\n");
        p->commit("pictures");
        p->run("git config filter.lfs.clean cat");
        for (const std::string name : {"1", "2"}) p->write(name + ".png", picture);
        p->write("3.png", "mine\n");
        p->ask({line("for i in 1 2 3; do echo drawn > $i.png; done")});
        expect(finished_note(p->session) == "Committed 2 files. 3.png stays out: it had other uncommitted changes.", what + ": " + finished_note(p->session));
    }
}
