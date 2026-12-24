// What a line typed in the terminal means: /export with a name and the word "sanitized".

void test_export_line() {
    struct Line {
        const char *typed, *file;
        bool sanitize;
    };
    const Line lines[] = {
        {"session.json", "session.json", false},
        {"session.json sanitized", "session.json", true},
        {"My chat of today.json sanitized", "My chat of today.json", true},  // a name with spaces
        {"  ~/My chat.json   Sanitized ", "~/My chat.json", true},
        {"sanitized My chat.json", "My chat.json", true},
        {"My chat of today.json", "My chat of today.json", false},
        {"my sanitized chat.json", "my sanitized chat.json", false},
        {"sanitized.json", "sanitized.json", false},
        {"sanitized", "", true},  // no name: never a file with everything in it
        {"", "", false},
    };
    for (const Line& line : lines) {
        const transfer::ExportLine read = transfer::export_line(line.typed);
        const bool right = read.file == line.file && read.sanitize == line.sanitize;
        CHECK(right);
        if (!right) std::cerr << "    /export " << line.typed << "\n";
    }
}
