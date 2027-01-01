// One model at a time (docs/design/models-page.md): the card's states, words and memory, the folders and files, the
// loaded models, thinking on the message box, and the ask when a model can't read a picture.

static void test_model_card() {
    using namespace model_card;
    MemoryProfile profile;
    profile.weight_bytes = 10 * kGiB;
    profile.kv_bytes_per_token = 4 * kGiB / 65536;
    profile.workspace_bytes = 0.5 * kGiB;
    profile.max_context = 262144;
    profile.context_declared = true;
    profile.blocks = 48;
    const auto at = [&](const Settings& settings) { return configured(profile, settings.cpu ? CachePlan{} : settings.cache); };
    const sizes::Under under = [&](const CachePlan& plan) { return configured(profile, plan); };
    const auto texts = [](const Card& card) {
        std::vector<std::string> list;
        for (const Button& button : card.buttons) list.push_back(button.text + (button.accent ? "*" : ""));
        return list;
    };
    const auto labels = [](const std::vector<Chip>& chips) {
        std::string list;
        for (const Chip& chip : chips) list += chip.label + (chip.chosen ? "* " : " ");
        return list;
    };
    using Texts = std::vector<std::string>;
    Room room{{"NVIDIA GeForce RTX 5090 Laptop GPU", 22 * kGiB, 24 * kGiB, true}, {}, ""};
    const Settings chosen{65536, false, {}};
    // These checks need a coding floor of 64K or less, which holds while Mason's instructions stay under 16K tokens.
    CHECK(sizes::coding_floor() <= 65536);

    // Nothing loaded: the best fit in view with its three lines, a slim bar, and four chips.
    Card card = model_card::card("Coder", "/m/coder.gguf", chosen, at, std::nullopt, false, room);
    CHECK(card.state == State::NotLoaded && card.state_line == "Not loaded" && texts(card) == (Texts{"Load model*"}));
    CHECK(card.best && card.label == "Best fit for this computer" && card.headline == "64K context" && card.lines.size() == 3);
    CHECK(card.lines[0].text == "Enough for coding sessions" && card.lines[1].text == "All on your RTX 5090 Laptop, full speed" && card.lines[2].text == "16.5 of 24.0 GB graphics memory");
    CHECK(card.lines[0].tone == Tone::Good && card.lines[1].tone == Tone::Good && card.lines[2].tone == Tone::Good);
    CHECK(card.sentence == "Other apps are using 2.0 GB of graphics memory." && !card.question);
    CHECK(card.segments.size() == 3 && card.segments[0].kind == Segment::Kind::OtherApps && card.segments[1].text == "Coder" && card.segments[2].text == "64K context");
    double filled = 0;
    for (const Segment& segment : card.segments) filled += segment.share;
    CHECK(filled > 0.5 && filled < 1);
    CHECK(labels(card.chips) == "32K 64K* 128K 256K " && card.chips[1].line == "Best fit" && card.chips[1].tone == Tone::Good);
    CHECK(card.chips[0].line == (sizes::enough_for_coding(32768, nullptr) ? "Fits" : "Short chats only"));
    CHECK(card.chips[2].line == "Just fits" && card.chips[2].tone == Tone::Tight && card.chips[3].line == "Most this model holds");
    CHECK(card.sizes.size() == 8 && card.all_sizes == "All 8 context sizes" && card.sizes.front().label == "2K" && card.sizes.front().line == "Short chats only" && card.sizes[5].need == "14.5 GB");
    CHECK(card.floor_note == "Coding sessions need " + context_label(sizes::coding_floor()) + " or more" && card.remembers == "Mason places the model for you and remembers your choice for Coder.");
    // With nothing else on the card there is nothing to say under the bar, and never zero of anything.
    card = model_card::card("Coder", "/m/coder.gguf", chosen, at, std::nullopt, false, {{"NVIDIA GeForce RTX 5090 Laptop GPU", 24 * kGiB, 24 * kGiB, true}, {}, ""});
    CHECK(card.sentence.empty() && card.segments.size() == 2 && card.segments[0].kind == Segment::Kind::Model && card.sentence.find("0.0") == std::string::npos);

    // A size that is too big: Mason asks how it should fit, and the answer changes the lines at once.
    const Room tight{{"NVIDIA GeForce RTX 5090 Laptop GPU", 18.2 * kGiB, 24 * kGiB, true}, {}, ""};
    Settings big = placed(131072, sizes::Answer::SystemMemory, under, tight.free_for("/m/coder.gguf"), nullptr, true);
    CHECK(big.context == 131072 && !big.cpu && big.cache.layers > 0 && big.cache.layers < 48 && big.cache.kv == "f16");
    card = model_card::card("Coder", "/m/coder.gguf", big, at, std::nullopt, false, tight);
    CHECK(card.chips[2].chosen && starts_with(card.chips[2].line, "Slower: ") && ends_with(card.chips[2].line, " GB too big") && card.chips[2].tone == Tone::Tight);
    CHECK(!card.best && card.label == "Your choice" && card.headline == "128K context" && card.question && card.question->options.size() == 2);
    // One number: the question, its first answer, the chip, the placement line and the sentence all give it.
    const std::string put = card.question ? card.question->options[0].title : "", amount = put.size() > 21 ? put.substr(4, put.size() - 21) : "";
    CHECK(put == "Put " + amount + " in system memory" && ends_with(amount, " GB") && card.question->title == "128K is " + amount + " too big for this card. How should it fit?");
    CHECK(card.chips[2].line == "Slower: " + amount + " too big");
    CHECK( card.question->options[0].hint == "Full accuracy. Replies are slower." && card.question->options[0].chosen);
    CHECK(card.question->options[1].title == "Pack the conversation tighter" && !card.question->options[1].chosen &&
          card.question->options[1].hint == "Stays on the graphics card at full speed. Very long sessions can lose a little accuracy.");
    CHECK(card.lines[1].text == amount + " in system memory, slower replies" && card.lines[1].tone == Tone::Tight && card.sentence.find(amount + " of Coder goes to system memory.") != std::string::npos);
    CHECK(labels(card.chips) == "32K 64K 128K* 256K " && card.chips[1].line == "Best fit" && texts(card) == (Texts{"Load model*"}));
    big = placed(131072, sizes::Answer::Pack, under, tight.free_for("/m/coder.gguf"), nullptr, true);
    CHECK(big.cache.kv == "q8_0" && big.cache.layers == -1 && answer_of(big) == sizes::Answer::Pack);
    card = model_card::card("Coder", "/m/coder.gguf", big, at, std::nullopt, false, tight);
    CHECK(card.question && card.question->options[1].chosen && !card.question->options[0].chosen && card.lines[1].text == "All on your RTX 5090 Laptop, conversation packed tighter");
    // A file that can't be split or packed (weights run through Python) goes to the processor: one answer, so nothing is asked.
    card = model_card::card("Coder", "/m/coder", placed(131072, sizes::Answer::SystemMemory, under, tight.free_for("/m/coder"), nullptr, false), at, std::nullopt, false, tight, nullptr, false);
    CHECK(!card.question && card.lines[1].text == "Runs on the processor, slowest");

    // System memory is checked too. With no room there for what leaves the card, only packing is left, and the line says it; when
    // that can't be done either, the size is too big for the computer and nothing is asked. The button stays.
    Room cramped = tight;
    cramped.memory.system_free_bytes = 0.2 * kGiB;
    Settings squeezed = placed(131072, sizes::Answer::SystemMemory, under, cramped.free_for("/m/coder.gguf"), nullptr, true);
    card = model_card::card("Coder", "/m/coder.gguf", squeezed, at, std::nullopt, false, cramped);
    CHECK(squeezed.cache.kv == "q8_0" && !card.question && card.lines[1].text == "All on your RTX 5090 Laptop, conversation packed tighter");
    cramped.memory.system_free_bytes = 8 * kGiB;
    squeezed = placed(131072, sizes::Answer::SystemMemory, under, cramped.free_for("/m/coder"), nullptr, false);
    card = model_card::card("Coder", "/m/coder", squeezed, at, std::nullopt, false, cramped, nullptr, false);
    CHECK(!card.question && card.label == "Too big for this computer" && card.label_tone == Tone::Over && starts_with(card.headline, "Needs ") && card.lines.size() == 2 && texts(card) == (Texts{"Load anyway"}));
    CHECK(card.chips[2].chosen && card.chips[2].line == "Too big for this computer" && card.chips[3].line == "Too big for this computer" && card.sizes.back().line == "Too big for this computer" && card.chips[1].line == "Best fit");
    // Just fits: on the card whole, with no question.
    const Settings snug = placed(131072, sizes::Answer::SystemMemory, under, room.free_for("/m/coder.gguf"), nullptr, true);
    card = model_card::card("Coder", "/m/coder.gguf", snug, at, std::nullopt, false, room);
    CHECK(snug == (Settings{131072, false, {}}) && !card.question && card.chips[2].chosen && card.chips[2].line == "Just fits" && card.chips[2].tone == Tone::Tight && card.lines[1].text == "All on your RTX 5090 Laptop, full speed" && card.chips[1].line == "Best fit");

    // A size from All sizes or Custom size takes the place of the chip nearest to it.
    card = model_card::card("Coder", "/m/coder.gguf", placed(98304, sizes::Answer::SystemMemory, under, room.free_for("/m/coder.gguf"), nullptr, true), at, std::nullopt, false, room);
    CHECK(labels(card.chips) == "32K 64K 96K* 256K " && card.sizes.size() == 9 && card.all_sizes == "All 8 context sizes" && card.label == "Your choice");

    // Placed by hand in the terminal: the placement line says so.
    card = model_card::card("Coder", "/m/coder.gguf", {65536, true, {}}, at, std::nullopt, false, room);
    CHECK(card.lines[1].text == "Runs on the processor, placed by hand in the terminal" && card.lines[2].text == "About 14.5 GB of system memory" && !card.best);
    card = model_card::card("Coder", "/m/coder.gguf", {65536, false, {"f16", 31}}, at, std::nullopt, false, room);
    CHECK(card.lines[1].text == "31 of 48 layers on your RTX 5090 Laptop, placed by hand in the terminal");
    card = model_card::card("Coder", "/m/coder.gguf", {65536, false, {"q4_0", -1}}, at, std::nullopt, false, room);
    CHECK(card.lines[1].text == "Conversation packed tighter, placed by hand in the terminal");
    card = model_card::card("Coder", "/m/coder.gguf", {131072, false, {}}, at, std::nullopt, false, tight);
    CHECK(card.lines[1].text == "All on your RTX 5090 Laptop, placed by hand in the terminal" && card.question && !card.question->options[0].chosen);

    // In use: test and unload; another size asks for a reload.
    room.loaded = {{"Coder", "/m/coder.gguf", 15 * kGiB, true}};
    room.memory.free_bytes = 7 * kGiB;
    card = model_card::card("Coder", "/m/coder.gguf", chosen, at, chosen, false, room);
    CHECK(card.state == State::InUse && card.state_line == "Ready" && texts(card) == (Texts{"Test speed", "Unload"}));
    card = model_card::card("Coder", "/m/coder.gguf", {32768, false, {}}, at, chosen, false, room);
    CHECK(texts(card) == (Texts{"Reload at 32K*", "Test speed", "Unload"}));
    CHECK(model_card::card("Coder", "/m/coder.gguf", chosen, at, std::nullopt, true, Room{room.memory, {}, ""}).state_line == "Loading");

    // Another model in use: the switch is the main button, and both together are added up.
    card = model_card::card("Other", "/m/other.gguf", chosen, at, std::nullopt, false, room);
    CHECK(card.state == State::OtherInUse && card.state_line == "Not loaded · Coder is running" && texts(card) == (Texts{"Load alongside", "Switch to this model*"}));
    CHECK(card.sentence == "Other apps are using 2.0 GB of graphics memory. Both together: 29.5 GB, which doesn't fit.");
    // Both loaded: use it or unload it. Its memory is in the bar beside the other.
    room.loaded.push_back({"Other", "/m/other.gguf", 5 * kGiB, false});
    room.memory.free_bytes = 2 * kGiB;
    card = model_card::card("Other", "/m/other.gguf", {16384, false, {}}, at, Settings{16384, false, {}}, false, room);
    CHECK(card.state == State::Loaded && card.state_line == "Loaded · Coder is in use" && texts(card) == (Texts{"Unload", "Use this model*"}));
    CHECK(card.segments.back().kind == Segment::Kind::Loaded && card.segments.back().text == "Coder" && card.sentence.find("Both together: 26.5 GB, which doesn't fit.") != std::string::npos);
    CHECK(room.other_apps() == 2 * kGiB && room.beside("/m/other.gguf").size() == 1 && room.beside("/m/third.gguf").size() == 1);
    // A connected server's model has no server to load alongside.
    card = model_card::card("Coder", "/m/coder.gguf", chosen, at, std::nullopt, false, {{"NVIDIA GeForce RTX 5090 Laptop GPU", 22 * kGiB, 24 * kGiB, true}, {}, "Remote"});
    CHECK(card.state_line == "Not loaded · Remote is running" && texts(card) == (Texts{"Switch to this model*"}));
    // Nothing to read: no bar and no made-up numbers.
    card = model_card::card("Coder", "/m/coder.gguf", chosen, at, std::nullopt, false, {});
    CHECK(card.segments.empty() && card.sentence == "Mason can't read how much memory is free here." && card.lines.size() == 2 && card.lines[1].text == "Checked when it loads" && !card.question);
    CHECK(card.chips.back().line == "Checked when it loads" && card.chips.back().need.empty());
    // Without a graphics card it runs on the processor, in system memory, and nothing is asked.
    const Room plain{{"System memory", 30 * kGiB, 32 * kGiB, false}, {}, ""};
    const Settings on_processor = placed(65536, sizes::Answer::SystemMemory, under, plain.free_for("/m/coder.gguf"), nullptr, true);
    card = model_card::card("Coder", "/m/coder.gguf", on_processor, at, std::nullopt, false, plain);
    CHECK(on_processor.cpu && card.lines[1].text == "Runs on the processor" && card.lines[2].text == "16.5 of 32.0 GB system memory" && !card.question && card.sentence == "Other apps are using 2.0 GB of system memory.");

    // What a model opens with: the best fit; the size and answer of its last load, placed again; or what was set by hand.
    const LocalModel coder{"Coder-Q4_K_M", "/m/coder.gguf", 10'000'000'000, "Test"};
    const MemoryReading free = tight.free_for(coder.path);
    Preferences preferences;
    CHECK(remembered(coder, under, free, preferences, nullptr) == chosen);
    preferences.setups[coder.path] = {131072, true, {}};
    const Settings again = remembered(coder, under, free, preferences, nullptr);
    CHECK(again.context == 131072 && !again.cpu && again.cache.kv == "f16" && again.cache.layers > 0 && again.cache.layers < 48);
    preferences.setups[coder.path] = {131072, false, {"q4_0", -1}};
    CHECK(remembered(coder, under, free, preferences, nullptr) == (Settings{131072, false, {"q8_0", -1}}));
    preferences.setups[coder.path] = {131072, true, {}, true};
    CHECK(remembered(coder, under, free, preferences, nullptr) == (Settings{131072, true, {}}));
    preferences.setups[coder.path] = {1048576, false, {}};
    CHECK(remembered(coder, under, free, preferences, nullptr).context == 262144);
}

// Sizes, best fit and the coding floor (docs/design/models-page.md): one function for each rule.
static void test_model_sizes() {
    using namespace sizes;
    // The coding floor is measured: Mason's instructions and tool descriptions, times four, up to the next size.
    CHECK(instructions_tokens() > 500 && coding_floor() == coding_floor(instructions_tokens()));
    std::cerr << "  (the coding floor here is " << context_label(coding_floor()) << ", from about " << instructions_tokens() << " tokens of instructions and tool descriptions)\n";
    CHECK(coding_floor(0) == 2048 && coding_floor(512) == 2048 && coding_floor(513) == 4096 && coding_floor(8000) == 32768 && coding_floor(8192) == 32768 && coding_floor(8193) == 65536 &&
          coding_floor(16000) == 65536 && coding_floor(300000) == 2097152);
    const std::vector<int> every = ladder_steps(INT32_MAX);
    CHECK(std::find(every.begin(), every.end(), coding_floor()) != every.end());
    // The record decides where it has coding runs: enough when most finished with room, too small when they mostly ran out.
    const int floor = coding_floor();
    ModelRecord record;
    record.contexts[floor / 2].runs = 3;
    record.contexts[floor * 2].runs = 3;
    record.contexts[floor * 2].ran_out_of_room = 2;
    record.contexts[floor * 4].runs = 2;
    record.contexts[floor * 4].ran_out_of_room = 1;
    CHECK(enough_for_coding(floor, nullptr) && !enough_for_coding(floor - 1, nullptr) && enough_for_coding(floor / 2, &record) && !enough_for_coding(floor * 2, &record) &&
          enough_for_coding(floor * 4, &record) && !enough_for_coding(floor / 4, &record));

    // The chips: the best fit, the size below, the size above and the most the model holds.
    using Sizes = std::vector<int>;
    const Sizes to128 = ladder_steps(131072), to1m = ladder_steps(1048576);
    CHECK(chips(to128, 65536) == (Sizes{16384, 32768, 65536, 131072}) && chips(to1m, 65536) == (Sizes{32768, 65536, 131072, 1048576}));
    // Duplicates drop out and the nearest remaining sizes fill in.
    CHECK(chips(to128, 131072) == (Sizes{16384, 32768, 65536, 131072}) && chips(to128, 2048) == (Sizes{2048, 4096, 8192, 131072}) && chips(to1m, 1048576) == (Sizes{131072, 262144, 524288, 1048576}));
    CHECK(chips({2048, 4096}, 4096) == (Sizes{2048, 4096}) && chips({1000}, 1000) == Sizes{1000} && chips({}, 0).empty());
    // A size chosen elsewhere takes the place of the neighbour nearest to it; the best fit and the most stay.
    CHECK(chips(to128, 65536, 49152) == (Sizes{16384, 49152, 65536, 131072}) && chips(to1m, 65536, 524288) == (Sizes{32768, 65536, 524288, 1048576}) &&
          chips(to1m, 65536, 4096) == (Sizes{4096, 65536, 131072, 1048576}) && chips(to1m, 65536, 131072) == (Sizes{32768, 65536, 131072, 1048576}));
    CHECK(chips({2048, 4096}, 4096, 3000) == (Sizes{2048, 3000, 4096}));

    // A custom size: 48k, 200000 or 1m, refused above what the model declares.
    MemoryProfile million;
    million.weight_bytes = 4 * kGiB;
    million.kv_bytes_per_token = 8192;
    million.workspace_bytes = 0.5 * kGiB;
    million.max_context = 1048576;
    million.context_declared = true;
    million.blocks = 32;
    CHECK(custom_size("48k", million, "Example").tokens == 49152 && custom_size("200000", million, "Example").tokens == 200000 && custom_size(" 1M ", million, "Example").tokens == 1048576);
    CustomSize refused = custom_size("2m", million, "Example");
    CHECK(!refused.tokens && refused.problem == "Example holds up to 1M.");
    refused = custom_size("lots", million, "Example");
    CHECK(!refused.tokens && refused.problem == "Type a size such as 48k, 200000 or 1m.");
    MemoryProfile decimal = million;
    decimal.max_context = 1000000;
    CHECK(custom_size("1m", decimal, "Example").tokens == 1000000 && custom_size("1100000", decimal, "Example").problem == "Example holds up to 1M.");
    MemoryProfile silent = million;
    silent.context_declared = false;
    CHECK(custom_size("64k", silent, "Example").tokens == 65536);  // a model that declares nothing still takes more

    // The best fit has no ceiling of its own: a model that holds a million gets it when the memory allows.
    const MemoryReading large{"NVIDIA GeForce RTX 5090", 24 * kGiB, 24 * kGiB, true}, medium{"NVIDIA GeForce RTX 4070", 11 * kGiB, 12 * kGiB, true};
    BestFit best = best_fit(million, large, nullptr);
    CHECK(best.whole && best.context == 1048576 && best.why == "largest that fits the graphics card");
    best = best_fit(million, medium, nullptr);
    CHECK(best.whole && best.context == 524288 && sits_wholly(million, medium, 524288, nullptr) && !sits_wholly(million, medium, 1048576, nullptr));
    MemoryProfile four = million;
    four.max_context = 4194304;
    four.kv_bytes_per_token = 1024;
    CHECK(best_fit(four, large, nullptr).context == 4194304 && best_fit(four, {"System memory", 60 * kGiB, 64 * kGiB, false}, nullptr).processor);
    // Enough for coding comes first, with the reserve or else just fitting; with no such size, the largest that sits wholly;
    // with none, the coding floor.
    MemoryProfile heavy = million;
    heavy.weight_bytes = 8 * kGiB;
    heavy.kv_bytes_per_token = 4 * kGiB / 65536;
    const BestFit little = best_fit(heavy, medium, nullptr);
    CHECK(judge(heavy, medium, floor, nullptr) == Verdict::JustFits && sits_wholly(heavy, medium, floor / 2, nullptr) && little.context == floor && !little.whole && !little.partly);
    heavy.weight_bytes = 20 * kGiB;
    const BestFit none = best_fit(heavy, medium, nullptr);
    CHECK(!none.whole && none.context == floor && place(floor, Answer::SystemMemory, [&](const CachePlan& plan) { return configured(heavy, plan); }, medium, nullptr, true).over_gib > 9);
    // The record makes a size known: it ran here, so it is the best fit though the estimate is cautious; a size
    // that only failed to start is passed over.
    ModelRecord ran;
    ran.contexts[1048576].starts = 1;
    CHECK(assess(million, medium, 1048576).fit == Fit::TooLarge && best_fit(million, medium, &ran).context == 524288);
    MemoryProfile close = million;
    close.kv_bytes_per_token = 5600;
    CHECK(assess(close, medium, 1048576).fit == Fit::Tight && best_fit(close, medium, nullptr).context == 524288);
    const BestFit known = best_fit(close, medium, &ran);
    CHECK(known.whole && known.context == 1048576 && known.why == "ran here before" && started_here(close, 1048576, &ran));
    ModelRecord failed;
    failed.contexts[524288].start_failures = 1;
    CHECK(best_fit(close, medium, &failed).context == 262144);

    // Placement: wholly on the card when it fits; else the most layers that fit, or the conversation packed.
    const Under under = [&](const CachePlan& plan) { return configured(million, plan); };
    Placement placed = place(524288, Answer::SystemMemory, under, medium, nullptr, true);
    CHECK(placed.whole && !placed.cpu && placed.cache.layers == -1 && placed.cache.kv == "f16" && placed.over_gib == 0 && placed.moved_gib == 0);
    placed = place(1048576, Answer::SystemMemory, under, medium, nullptr, true);
    CHECK(!placed.whole && !placed.cpu && placed.part && placed.cache == *placed.part && placed.part->layers > 0 && placed.part->layers < 32 && placed.over_gib > 3 && placed.moved_gib > 3);
    // The layers kept are the most that fit: one more would not.
    CHECK(sits_wholly(under({"f16", placed.part->layers}), medium, 1048576, nullptr) && !sits_wholly(under({"f16", placed.part->layers + 1}), medium, 1048576, nullptr));
    CHECK(placed.pack_kv == "q8_0" && !placed.packed);
    placed = place(1048576, Answer::Pack, under, medium, nullptr, true);
    CHECK(placed.packed && placed.cache.kv == "q8_0" && placed.cache.layers == -1 && placed.moved_gib == 0 && !placed.whole);
    // q4_0 only when q8_0 is not enough, and no packing when neither is.
    const MemoryReading small{"NVIDIA GeForce RTX 4060", 8.5 * kGiB, 8.5 * kGiB, true}, tiny{"NVIDIA GeForce GTX 1650", 4 * kGiB, 4 * kGiB, true};
    CHECK(place(1048576, Answer::Pack, under, small, nullptr, true).cache.kv == "q4_0");
    placed = place(1048576, Answer::Pack, under, tiny, nullptr, true);
    CHECK(placed.pack_kv.empty() && !placed.packed && (placed.cache.layers > 0 || placed.cpu));
    // A file that can't be split runs on the processor; without a card everything does; an unread memory is left alone.
    placed = place(1048576, Answer::SystemMemory, under, medium, nullptr, false);
    CHECK(placed.cpu && placed.processor && placed.pack_kv.empty() && !placed.part);
    placed = place(65536, Answer::SystemMemory, under, {"System memory", 30 * kGiB, 32 * kGiB, false}, nullptr, true);
    CHECK(placed.cpu && placed.processor && placed.whole);
    placed = place(65536, Answer::SystemMemory, under, {}, nullptr, true);
    CHECK(placed.unread && !placed.cpu && placed.cache.layers == -1);

    // One number: what the question says is too big is what really goes to system memory.
    placed = place(1048576, Answer::SystemMemory, under, medium, nullptr, true);
    CHECK(placed.over_gib == placed.split_gib && placed.over_gib == placed.moved_gib && !placed.too_big && !placed.no_room);

    // Just fits: the lower estimate fits with no reserve left. It loads wholly with no question and isn't the best fit where a smaller size is enough for coding.
    const Under close_under = [&](const CachePlan& plan) { return configured(close, plan); };
    CHECK(judge(close, medium, 1048576, nullptr) == Verdict::JustFits && judge(close, medium, 524288, nullptr) == Verdict::Fits && judge(million, medium, 1048576, nullptr) == Verdict::TooBig);
    placed = place(1048576, Answer::SystemMemory, close_under, medium, nullptr, true);
    CHECK(placed.whole && placed.just && !placed.cpu && placed.cache.layers == -1 && placed.cache.kv == "f16" && placed.over_gib == 0);
    CHECK(best_fit(close, medium, nullptr).context == 524288 && judge(close, {}, 65536, nullptr) == Verdict::Unread);

    // Fit never goes backwards: a size is never tighter than a larger one, whatever the record says of it.
    ModelRecord odd;
    odd.contexts[262144].start_failures = 2;
    CHECK(judge(million, medium, 524288, &odd) == Verdict::Fits && judge(million, medium, 262144, &odd) == Verdict::Fits);
    odd.contexts[1048576].starts = 1;
    CHECK(judge(close, medium, 1048576, &odd) == Verdict::Fits && judge(close, medium, 262144, &odd) == Verdict::Fits);
    ModelRecord below;
    below.contexts[524288].start_failures = 1;
    CHECK(judge(close, medium, 524288, &below) == Verdict::JustFits);  // 1M just fits, so 512K is no tighter
    for (const MemoryReading& reading : {large, medium, small, tiny}) {
        for (const ModelRecord* record : {static_cast<const ModelRecord*>(nullptr), static_cast<const ModelRecord*>(&odd), static_cast<const ModelRecord*>(&below)}) {
            Verdict last = Verdict::Fits;
            for (int size : ladder_steps(close)) {
                const Verdict now = judge(close, reading, size, record);
                CHECK(static_cast<int>(now) >= static_cast<int>(last));
                last = now;
            }
        }
    }

    // System memory is checked too: the part that leaves the card has to fit in what is free there.
    MemoryReading cramped = tiny;
    cramped.system_free_bytes = 1 * kGiB;
    placed = place(1048576, Answer::SystemMemory, under, cramped, nullptr, true);
    CHECK(placed.too_big && placed.no_room && !placed.whole && placed.over_gib > 1);
    cramped.system_free_bytes = 64 * kGiB;
    CHECK(!place(1048576, Answer::SystemMemory, under, cramped, nullptr, true).too_big);
    // When packing would fit, that is what is left to do.
    cramped = medium;
    cramped.system_free_bytes = 1 * kGiB;
    placed = place(1048576, Answer::SystemMemory, under, cramped, nullptr, true);
    CHECK(placed.no_room && !placed.too_big && placed.packed && placed.cache.kv == "q8_0" && placed.cache.layers == -1);
    // Without a graphics card, a size that does not fit in system memory is too big for the computer.
    placed = place(1048576, Answer::SystemMemory, under, {"System memory", 6 * kGiB, 8 * kGiB, false}, nullptr, true);
    CHECK(placed.too_big && placed.cpu && !placed.whole);

    // A model Mason can't estimate: a rough estimate from its size, and the record.
    MemoryProfile unknown;
    unknown.weight_bytes = 8 * kGiB;
    unknown.unknown = "an architecture Mason has no estimate for";
    const MemoryReading roomy{"NVIDIA GeForce RTX 4070", 11.5 * kGiB, 12 * kGiB, true};
    CHECK(!unknown.estimated() && judge(unknown, roomy, 16384, nullptr) == Verdict::Fits && judge(unknown, roomy, 32768, nullptr) == Verdict::JustFits);
    ModelRecord seen;
    seen.contexts[32768].starts = 1;
    seen.contexts[16384].start_failures = 1;
    CHECK(judge(unknown, roomy, 32768, &seen) == Verdict::Fits && judge(unknown, roomy, 16384, &seen) == Verdict::Fits && best_fit(unknown, roomy, &seen).context == 32768);
    seen.contexts[32768] = {};
    seen.contexts[32768].start_failures = 1;
    CHECK(judge(unknown, roomy, 32768, &seen) == Verdict::TooBig && judge(unknown, roomy, 16384, &seen) == Verdict::TooBig);
    const BestFit blind = best_fit(unknown, {}, nullptr);
    CHECK(!blind.whole && blind.context == floor);

    // Labels and typed sizes.
    CHECK(context_label(262144) == "256K" && context_label(128000) == "128K" && context_label(131072) == "128K" && context_label(1000000) == "1M" && context_label(1048576) == "1M" &&
          context_label(1500000) == "1.5M" && context_label(1310720) == "1.3M" && context_label(200000) == "200K" && context_label(16384) == "16K" && context_label(2097152) == "2M");
    CHECK(parse_context_size("1k") == std::optional<int>(1024) && parse_context_size("1m") == std::optional<int>(1048576) && parse_context_size("256K") == std::optional<int>(262144));
    MemoryProfile binary = million;
    binary.max_context = 131072;
    CHECK(custom_size("128000", binary, "Example").tokens == 131072 && custom_size("128k", binary, "Example").tokens == 131072 && custom_size("127000", binary, "Example").tokens == 127000);
    binary.max_context = 128000;
    CHECK(custom_size("128k", binary, "Example").tokens == 128000 && custom_size("129k", binary, "Example").problem == "Example holds up to 128K.");
}

static void test_model_words() {
    using namespace model_card;
    const LocalModel coder{"Qwen3-Coder-30B-UD-Q4_K_M", "/m/Qwen3-Coder-30B-UD-Q4_K_M.gguf", 18'000'000'000, "Test"};
    CHECK(display_name(coder) == "Qwen3-Coder-30B" && quant(coder, nullptr) == "Q4_K_M");
    CHECK(display_name({"Big-Q8_0-00001-of-00003", "/m/Big-Q8_0-00001-of-00003.gguf", 1, "Test"}) == "Big" && display_name({"plain", "/m/plain.gguf", 1, "Test"}) == "plain");

    DeclaredAbilities tools, seer, silent;
    tools.tool_calls = true;
    tools.reasons = true;
    tools.vision = false;
    seer.tool_calls = true;
    seer.vision = true;
    const auto words = [](const DeclaredAbilities& declared) {
        std::string text;
        for (const Can& can : can_do(declared)) text += (can.yes ? "+" : "-") + can.text + (can.images ? "!" : "") + " ";
        return text;
    };
    CHECK(words(tools) == "+Calls tools +Thinks -Can't read images! " && words(seer) == "+Calls tools +Reads images " && words(silent) == "-Doesn't say it writes code ");
    // A server that says no to everything leaves the same words as a file that says nothing.
    DeclaredAbilities refuses;
    refuses.tool_calls = false;
    refuses.vision = false;
    CHECK(words(refuses) == words(silent) && reads_images(refuses) == "No");
    CHECK(reads_images(seer) == "Yes" && reads_images(tools) == "No" && reads_images(silent) == "Doesn't say");

    // The lists' fit, in the memory it would have.
    MemoryProfile profile;
    profile.weight_bytes = 10 * kGiB;
    profile.kv_bytes_per_token = 4 * kGiB / 65536;
    profile.max_context = 131072;
    profile.context_declared = true;
    CHECK(fits(profile, {}).text == "Checked when it loads" && fits(profile, {"Card", 24 * kGiB, 24 * kGiB, true}).text == "Up to 128K");
    const std::string least = context_label(sizes::coding_floor());
    CHECK(fits(profile, {"Card", 6 * kGiB, 24 * kGiB, true}).text == "Spills at " + least && fits(profile, {"System memory", 6 * kGiB, 24 * kGiB, false}).text == "Too big for this computer");
    // The lists have no ceiling either: a model that holds a million says so when the memory allows.
    MemoryProfile million = profile;
    million.max_context = 1048576;
    million.kv_bytes_per_token = 8192;
    CHECK(fits(million, {"Card", 24 * kGiB, 24 * kGiB, true}).text == "Up to 1M" && fits(million, {"Card", 24 * kGiB, 24 * kGiB, true}).context == 1048576);

    // A model that reads images: loaded first, then the one with the most room; none when none fits.
    Sandbox box;
    const LocalModel sees{"Seer-Q4_K_M", (box.base / "Seer-Q4_K_M.gguf").string(), 4'000'000'000, "Test"}, wide{"Wide-Q4_K_M", (box.base / "Wide-Q4_K_M.gguf").string(), 5'000'000'000, "Test"};
    for (const LocalModel& model : {sees, wide}) {
        std::ofstream(model.path) << "x";
        abilities::remember(abilities::key_of_file(model.path), seer, box.home);
    }
    MemoryProfile narrow = profile;
    narrow.max_context = 32768;
    const std::map<std::string, MemoryProfile> profiles = {{sees.path, narrow}, {wide.path, profile}};
    Room room{{"Card", 24 * kGiB, 24 * kGiB, true}, {}, ""};
    std::optional<ImageModel> found = image_model({coder, sees, wide}, profiles, room, box.home);
    CHECK(found && found->model.path == wide.path && !found->loaded);
    CHECK(image_ask("the page", found) == "So it can't look at the page. Wide can, and it fits at 128K.");
    room.loaded = {{"Seer", sees.path, 12 * kGiB, false}};
    found = image_model({coder, sees, wide}, profiles, room, box.home);
    CHECK(found && found->model.path == sees.path && image_ask("the window", found) == "So it can't look at the window. Seer can, and it is already loaded.");
    room = {{"Card", 2 * kGiB, 24 * kGiB, true}, {}, ""};
    CHECK(!image_model({coder, sees, wide}, profiles, room, box.home) && image_ask("the page", std::nullopt) == "So it can't look at the page. No model on this computer that reads images fits here.");

    // A model found online always has a row, with the size that fits best here.
    HubRepository repository;
    repository.id = "maker/Coder-7B-GGUF";
    repository.builds = {{"Coder-7B-Q4_K_M.gguf", 4'700'000'000, ""}, {"Coder-7B-Q8_0.gguf", 8'100'000'000, ""}};
    const auto online = models_view::found_on_hub(repository, 20 * kGiB, true);
    CHECK(online && online->name == "Coder-7B" && starts_with(online->fit, "Up to ") && online->why == "Doesn't say it writes code");
    const auto tight = models_view::found_on_hub(repository, 1 * kGiB, true);
    CHECK(tight && tight->build.file == "Coder-7B-Q4_K_M.gguf" && tight->fit == "Spills out of graphics memory");
}

static void test_model_folders() {
    Sandbox box;
    setenv("MASON_DATA_HOME", box.home.c_str(), 1);
    const char* home_before = std::getenv("HOME");
    const std::string kept = home_before ? home_before : "";
    setenv("HOME", (box.base / "user").c_str(), 1);
    const fs::path mine = box.base / "user" / "AI";
    GgufHeader().text("general.architecture", "llama").write(mine / "Good-Q4_K_M.gguf", 5'000'000);
    GgufHeader().text("general.architecture", "llama").write(mine / "Short-Q4_K_M.gguf", 100);
    const auto has = [](const fs::path& path) {
        const std::vector<ModelFolder> folders = model_folders();
        return std::count_if(folders.begin(), folders.end(), [&](const ModelFolder& folder) { return fs::weakly_canonical(folder.path) == fs::weakly_canonical(path); });
    };
    change_model_folder("add", mine.string() + "/");
    change_model_folder("add", "~/AI");
    CHECK(Preferences::load().model_folders.size() == 1 && has(mine) == 1 && model_folders().front().kind == ModelFolder::Kind::Mason);
    // Every file is listed; one Mason can't run says why.
    const std::vector<LocalModel> files = scan_models();
    CHECK(files.size() == 2 && files[0].name == "Good-Q4_K_M" && files[0].startable() && !files[1].startable() && !files[1].problem.empty());
    // The list is kept with what each model takes on the disk.
    {
        const fs::path beside = mine / "mmproj-F16.gguf", home = box.base / "reader-home";
        std::ofstream(beside, std::ios::binary) << std::string(1'100'000, 'x');
        fs::create_directories(home);
        const std::vector<LocalModel> now = look_for_models(home);
        const std::optional<ModelList> kept = last_models(home);
        const auto one = [&](const std::vector<LocalModel>& all) { return *std::find_if(all.begin(), all.end(), [&](const LocalModel& model) { return model.path == files[0].path; }); };
        CHECK(kept && one(now).on_disk() == files[0].bytes + 1'100'000 && one(kept->models).on_disk() == one(now).on_disk() && files[0].on_disk() == files[0].bytes);
        fs::remove(beside);
        CHECK(one(scan_models()).on_disk() == files[0].bytes);
    }
    // The list is kept: it comes back whole, and an unchanged file isn't opened again.
    {
        const fs::path list = data_home() / kModelListFile, other = box.base / "other-home";
        CHECK(!last_models());
        CHECK(look_for_models().size() == 2);
        const auto same = [&](const std::vector<LocalModel>& now) { return now.size() == 2 && now[0].path == files[0].path && now[0].name == files[0].name && now[0].bytes == files[0].bytes && now[1].problem == files[1].problem; };
        CHECK(last_models() && same(last_models()->models) && last_models(data_home(), {})->models.empty());
        // What the kept header says is taken for a file seen for the first time in this run.
        const fs::path late = mine / "Late-Q4_K_M.gguf";
        GgufHeader().text("general.architecture", "llama").write(late, 5'000'000);
        json saved = json::parse(read_file(list));
        const std::string version = std::to_string(fs::file_size(late)) + "|" + std::to_string(fs::last_write_time(late).time_since_epoch().count());
        saved["headers"][late.string()] = {{"version", version}, {"cutOff", true}, {"values", json::object()}};
        fs::create_directories(other);
        write_file_atomic(other / kModelListFile, saved.dump());
        const auto cut = [&] {
            for (const LocalModel& model : look_for_models(other)) {
                if (model.path == late.string()) return !model.problem.empty();
            }
            return false;
        };
        CHECK(cut());
        fs::last_write_time(late, fs::last_write_time(late) + std::chrono::minutes(1));
        CHECK(!cut());  // A changed file is read.
        fs::remove(late);
        CHECK(look_for_models(other).size() == 2 && last_models(other)->models.size() == 2);
        write_file_atomic(list, "{ broken");
        CHECK(!last_models());
    }
    // The usual places can be left out, and looked in again.
    const fs::path usual = box.base / "user" / "models";
    GgufHeader().text("general.architecture", "llama").write(usual / "Usual-Q4_K_M.gguf", 5'000'000);
    CHECK(has(usual) == 1 && scan_models().size() == 3);
    change_model_folder("common", "off");
    CHECK(has(usual) == 0 && scan_models().size() == 2);
    change_model_folder("common", "on");
    CHECK(scan_models().size() == 3);
    // Downloads go to an empty folder; the one before stays in the list, so nothing disappears.
    const fs::path first = download_folder(), next = box.base / "user" / "New";
    fs::create_directories(first);
    fs::create_directories(next);
    CHECK_THROWS(change_model_folder("downloads", mine.string()));
    change_model_folder("downloads", next.string());
    CHECK(fs::weakly_canonical(download_folder()) == fs::weakly_canonical(next) && has(first) == 1);
    change_model_folder("remove", mine.string());
    CHECK(has(mine) == 0 && fs::exists(mine / "Good-Q4_K_M.gguf"));
    CHECK_THROWS(change_model_folder("remove", mine.string()));
    CHECK_THROWS(change_model_folder("add", (box.base / "missing").string()));
    setenv("HOME", kept.c_str(), 1);
    unsetenv("MASON_DATA_HOME");
}

static void test_loaded_models() {
    Sandbox box;
    if (program_output({"python3", "-c", "print(1)"}).empty()) {
        std::cerr << "  (python3 is missing: the loaded models checks were skipped)\n";
        return;
    }
    setenv("MASON_DATA_HOME", (box.base / "data").c_str(), 1);
    setenv("MASON_FAKE_SERVER", "ok", 1);
    const fs::path runtime = fake_llama_server(box.base);
    const auto load = [&](const std::string& name) -> LoadedModels::Server {
        const fs::path file = box.base / "models" / (name + ".gguf");
        GgufHeader().text("general.architecture", "qwen3moe").write(file, 4096);
        return ModelServer::start({name, file.string(), 4096, "Test"}, runtime.string(), 4096, true, nullptr, nullptr);
    };
    const auto path = [&](const std::string& name) { return (box.base / "models" / (name + ".gguf")).string(); };
    std::vector<ModelEndpoint> started;
    // Whether the model still answers: a later one may have taken its port.
    const auto answers = [](const ModelEndpoint& endpoint) {
        const auto names = OpenAIClient::models(endpoint.url, "", 0.5);
        return names && std::find(names->begin(), names->end(), endpoint.model) != names->end();
    };
    {
        LoadedModels models;
        const auto start = [&](const std::string& name, bool alongside) {
            models.make_room(path(name), alongside);
            models.add(load(name), alongside);
            started.push_back(models.find(path(name))->endpoint);
        };
        CHECK(models.empty() && !models.in_use());
        // Loading another replaces the one in use.
        start("One", false);
        start("Two", false);
        CHECK(models.all().size() == 1 && models.in_use() && models.in_use()->endpoint.model == started[1].model && !answers(started[0]));
        // Alongside keeps it, and it stays the one in use until the other is picked.
        start("Three", true);
        CHECK(models.all().size() == 2 && models.in_use() == models.find(path("Two")) && models.find(started[2]) == models.find(path("Three")));
        CHECK(models.use(path("Three")) && models.in_use() == models.find(path("Three")) && !models.use(path("One")));
        CHECK(answers(started[1]) && answers(started[2]));
        // Another replaces only the one in use.
        start("Four", false);
        CHECK(models.all().size() == 2 && models.find(path("Two")) && !models.find(path("Three")) && models.in_use() == models.find(path("Four")));
        // Unloading the one in use goes back to the one used before it.
        models.unload(path("Four"));
        CHECK(models.all().size() == 1 && models.in_use() == models.find(path("Two")));
        // A connected server's model in use leaves the loaded ones loaded.
        models.use_none();
        CHECK(models.all().size() == 1 && !models.in_use());
        models.use(path("Two"));
        start("Five", true);
        CHECK(models.all().size() == 2);
    }
    // All of them end with Mason.
    for (const ModelEndpoint& endpoint : started) {
        bool gone = false;
        for (int i = 0; i < 40 && !gone; i++) {
            gone = !answers(endpoint);
            if (!gone) usleep(100 * 1000);
        }
        CHECK(gone);
    }
    unsetenv("MASON_FAKE_SERVER");
    unsetenv("MASON_DATA_HOME");
}

static void test_thinking_choice() {
    CHECK(thinking::choices().size() == 5 && thinking::label("") == "Auto");
    CHECK(thinking::level_of("default").empty() && thinking::level_of("auto").empty() && thinking::level_of("max") == "high" && thinking::level_of("medium") == "medium" && thinking::level_of("off") == "off" && thinking::level_of("nonsense").empty());
    CHECK(thinking::parse("auto") == std::optional<std::string>("") && thinking::parse("HIGH") == std::optional<std::string>("high") && !thinking::parse("loud"));
    // Sessions saved before this, with a reviewer's report and the old levels, open; what is gone is ignored.
    Sandbox box;
    json old = {{"id", "a"}, {"workspace", box.project.string()}, {"reasoning", "max"}, {"reviewStatus", "passed"}, {"reviewReport", "Looks right."}, {"roleTraces", {{{"role", "review"}}}}, {"messages", {{{"role", "user"}, {"content", "Hi"}}}}};
    Session session = session_from_json(old);
    CHECK(session.reasoning == "high" && session.messages.size() == 1 && !session.asked_for_images);
    old["reasoning"] = "default";
    CHECK(session_from_json(old).reasoning.empty());
    session.asked_for_images = true;
    CHECK(session_from_json(to_json(session)).asked_for_images && to_json(session)["reasoning"] == "high");
    // So do preferences that still name role models.
    setenv("MASON_DATA_HOME", box.home.c_str(), 1);
    fs::create_directories(box.home);
    std::ofstream(box.home / "preferences.json") << R"({"lastModelPath": "/m/coder.gguf", "lastContext": 65536, "roles": {"review": {"model": "x"}}, "thinking": {"coder.gguf": "planning"}, "modelSetups": {"/m/coder.gguf": {"context": 32768, "cpu": false, "kv": "q8_0", "layers": 20, "thinking": "off", "byHand": true}, "/m/other.gguf": {"context": 32768, "cpu": false, "kv": "f16", "layers": 20}}})";
    const Preferences prefs = Preferences::load();
    CHECK(prefs.last_model_path == "/m/coder.gguf" && prefs.setups.at("/m/coder.gguf").cache.layers == 20 && prefs.setups.at("/m/coder.gguf").by_hand && !prefs.setups.at("/m/other.gguf").by_hand);
    // The card opens with what loaded last. A split set by hand in the terminal is kept; any other is placed again by Mason.
    MemoryProfile profile;
    profile.context_declared = true;
    profile.max_context = 131072;
    profile.blocks = 48;
    const sizes::Under under = [&](const CachePlan& plan) { return configured(profile, plan); };
    const model_card::Settings settings = model_card::remembered({"coder", "/m/coder.gguf", 1, "Test"}, under, {}, prefs, nullptr);
    CHECK(settings.context == 32768 && settings.cache.kv == "q8_0" && settings.cache.layers == 20);
    const model_card::Settings again = model_card::remembered({"other", "/m/other.gguf", 1, "Test"}, under, {}, prefs, nullptr);
    CHECK(again.context == 32768 && again.cache.kv == "f16" && again.cache.layers == -1 && !again.cpu);
    Preferences kept = prefs;
    kept.save();
    CHECK(Preferences::load().setups.at("/m/coder.gguf").by_hand && !Preferences::load().setups.at("/m/other.gguf").by_hand);
    unsetenv("MASON_DATA_HOME");
}

/// A model that says it can't read images meets a picture: the user is asked once, and the request carries on with the
/// model they switched to.
static void test_read_images_ask() {
    Sandbox box;
    setenv("MASON_DATA_HOME", box.home.c_str(), 1);
    box.write("shot.png", std::string("\x89PNG\r\n\x1a\n", 8) + std::string(200, 'x'));
    std::mutex lock;
    struct Side {
        std::vector<std::string> bodies;
        int reads = 0;
    } blind, sighted;
    const auto serve = [&](Side& side, bool sees) {
        return [&, sees](const std::string& request) {
            std::string body, type = "application/json";
            if (starts_with(request, "GET /props")) {
                body = json({{"modalities", {{"vision", sees}, {"audio", false}}}, {"chat_template_caps", {{"supports_tools", true}, {"supports_tool_calls", true}}}, {"default_generation_settings", {{"n_ctx", 32768}}}}).dump();
            } else if (starts_with(request, "POST ") && request.find("/chat/completions") != std::string::npos) {
                std::lock_guard<std::mutex> hold(lock);
                side.bodies.push_back(request.substr(request.find("\r\n\r\n") + 4));
                json delta;
                if (side.reads > 0) {
                    side.reads--;
                    delta = {{"tool_calls", {{{"index", 0}, {"id", "c" + std::to_string(side.reads)}, {"function", {{"name", "read_file"}, {"arguments", side.reads % 2 ? R"({"path":"shot.png"})" : R"({"path":"./shot.png"})"}}}}}}};
                } else {
                    delta = {{"content", "It is a picture."}};
                }
                body = "data: " + json({{"choices", {{{"delta", delta}, {"finish_reason", delta.contains("content") ? "stop" : "tool_calls"}}}}}).dump() + "\n\ndata: [DONE]\n\n";
                type = "text/event-stream";
            } else {
                body = json({{"data", {{{"id", "m"}}}}}).dump();
            }
            return RawHttp::Reply{"HTTP/1.1 200 OK\r\nContent-Type: " + type + "\r\nContent-Length: " + std::to_string(body.size()) + "\r\nConnection: close\r\n\r\n" + body};
        };
    };
    RawHttp without(serve(blind, false)), with(serve(sighted, true));
    const Workspace workspace(box.project.string());
    SessionStore store(box.home);
    std::vector<std::string> asked;
    const auto run = [&](Session& session, const std::string& request, bool change) {
        OpenAIClient client({without.url(), "m", ""});
        Agent agent(store, client, [&](const ApprovalRequest& ask) {
            if (ask.tool != ApprovalRequest::kReadImages) return true;
            asked.push_back(ask.title + " | " + ask.detail + " | " + join(ask.choices, ", "));
            *ask.chosen = change ? 1 : 0;
            if (change) *ask.switched = ModelEndpoint{with.url(), "m", ""};
            return change;
        }, [](const AgentEvent&) {});
        agent.offers_model_switch = true;
        agent.run(session, request);
    };
    // Keep going without: the model is told, and it is not asked again in this session.
    blind.reads = 2;
    Session session = store.create(workspace.root(), Permission::FullAccess);
    run(session, "Look at shot.png", false);
    CHECK(asked.size() == 1 && asked[0] == "This model can't read images | the picture | Keep going without, Switch model" && session.asked_for_images && session.state == "Completed");
    CHECK(sighted.bodies.empty() && blind.bodies.size() == 3 && blind.bodies.back().find("image_url") == std::string::npos);
    // Switch model: the same request carries on there, with the picture.
    asked.clear();
    blind.bodies.clear();
    blind.reads = 1;
    Session next = store.create(workspace.root(), Permission::FullAccess);
    run(next, "Look at shot.png", true);
    CHECK(asked.size() == 1 && blind.bodies.size() == 1 && sighted.bodies.size() == 1 && next.state == "Completed" && next.turns.back().answer == "It is a picture.");
    CHECK(!sighted.bodies.empty() && sighted.bodies.back().find("image_url") != std::string::npos && sighted.bodies.back().find("Look at shot.png") != std::string::npos);
    unsetenv("MASON_DATA_HOME");
}

/// Files and Engine up front: the shared examples (shared/models/panels.json), then what they leave open.
static void test_model_panels() {
    using namespace model_panels;
    const auto same = [](const std::string& got, const std::string& want, const std::string& what) {
        if (got != want) std::cerr << "Panels " << what << ": '" << got << "' (wants '" << want << "')\n";
        CHECK(got == want);
    };
    // The examples name a Windows disk; here it is "this disk".
    const auto here = [](std::string text) {
        if (const size_t at = text.find("on C:"); at != std::string::npos) text.replace(at, 5, "on this disk");
        return text;
    };
    const json shared = json::parse(read_file(fs::path(MASON_SHARED_SOURCE) / "models" / "panels.json"));
    const std::map<std::string, Job::State> states{{"downloading", Job::State::Downloading}, {"waiting", Job::State::Waiting}, {"paused", Job::State::Paused}, {"stopped", Job::State::Stopped}};
    for (const json& c : shared["filesTab"]) {
        std::vector<Job> jobs;
        for (const json& job : c["jobs"]) jobs.push_back({states.at(job["state"]), job["received"].get<double>() * kGiB, job["total"].get<double>() * kGiB});
        const News news = files_news(jobs);
        same(news.text, c["text"], c["why"]);
        CHECK(news.warn == c["warn"].get<bool>());
    }
    for (const json& c : shared["engineTab"]) {
        const News news = engine_news({c["installed"], c["problem"], c["working"], c["update"]});
        same(news.text, c["text"], "engine tab");
        CHECK(news.warn == c["warn"].get<bool>() && news.dot == (news.text == "Update"));
    }
    for (const json& c : shared["disk"]) {
        std::vector<double> sizes;
        for (const json& size : c["models"]) sizes.push_back(size.get<double>() * kGiB);
        std::vector<Job> jobs;
        if (const double coming = c["coming"]; coming > 0) jobs.push_back({Job::State::Downloading, 0, coming * kGiB});
        const Disk said = disk(c["free"].get<double>() * kGiB, jobs, sizes);
        same(said.foot, here(c["foot"]), c["why"]);
        same(said.title, here(c["title"]), c["why"]);
        same(said.text, c["text"], c["why"]);
    }
    // A paused download takes nothing more until it is resumed, and a disk that can't be read says nothing.
    CHECK(disk(5 * kGiB, {{Job::State::Paused, 0, 8 * kGiB}}, {}).foot == "5.0 GB free on this disk" && disk(-1, {}, {kGiB}).foot.empty() && disk(-1, {}, {kGiB}).title.empty());

    // The engine's notice and what stands beside its name.
    CHECK(engine_notice({true, false, false, false}) == Notice::None && engine_notice({true, false, false, true}) == Notice::Update && engine_notice({false, false, false, false}) == Notice::SetUp &&
          engine_notice({true, false, true, true}) == Notice::Working && engine_notice({true, true, true, true}) == Notice::Graphics);
    CHECK(engine_beside({true, false, false, true}) == Beside::Working && engine_beside({true, true, false, false}) == Beside::Slow && engine_beside({false, false, false, false}) == Beside::None &&
          engine_beside({false, false, true, false}) == Beside::Cancel);

    // The graphics problem in few words; the button does what the card's does, and is left out when there is nothing to press.
    MemoryReading processor{"System memory", 30 * kGiB, 32 * kGiB, false};
    processor.chip = std::make_shared<const MemoryReading>(MemoryReading{"NVIDIA GeForce RTX 5090 Laptop GPU", 24 * kGiB, 24 * kGiB, true});
    CHECK(!graphics_notice(processor));
    processor.engine = MemoryReading::Engine::NoBackend;
    const auto problem = graphics_notice(processor);
    CHECK(problem && problem->heading == "Not using your RTX 5090 Laptop" && problem->text == "Models run on the processor." && problem->button == "Fix it" && problem->fix == model_card::Notice::Fix::GetVulkan);
    processor.engine = MemoryReading::Engine::NoDevice;
    CHECK(graphics_notice(processor)->button == "Check again" && graphics_notice(processor)->fix == model_card::Notice::Fix::CheckAgain);
    processor.engine = MemoryReading::Engine::NoDriver;
    CHECK(graphics_notice(processor)->button.empty());

    // Two models: the most context first, then the larger file, never the one on the card.
    const std::vector<Choice> two = to_choose({{"/a", 16384, 9}, {"/b", 131072, 5}, {"/c", 131072, 7}, {"/card", 262144, 9}, {"/d", 0, 20}}, "/card");
    CHECK(two.size() == 2 && two[0].path == "/c" && two[1].path == "/b" && to_choose({{"/card", 1, 1}}, "/card").empty());

    // What the folders hold: a vision file that loads with a model is part of it.
    const std::vector<LocalModel> models{{"A", "/m/a.gguf", static_cast<int64_t>(2 * kGiB), ""}, {"B", "/n/b.gguf", static_cast<int64_t>(3 * kGiB), ""}, {"mmproj-a", "/m/mmproj-a.gguf", static_cast<int64_t>(kGiB), ""}};
    const std::set<std::string> beside{"/m/mmproj-a.gguf"};
    CHECK(held(models, beside).text() == "2 models · 5.0 GB" && held(models, beside, "/m").text() == "1 model · 2.0 GB" && held({}, {}).text() == "0 models" && runnable_sizes(models, beside).size() == 2);
    CHECK(files_line({}, true) == "Looking for models…" && files_line({}, false) == "No models yet" && files_line(held(models, beside), true) == "2 models · 5.0 GB");

    // The engine in use, and the terminal's two lines.
    Sandbox box;
    setenv("MASON_DATA_HOME", box.home.c_str(), 1);
    const fs::path folder = llama::managed_folder() / "b13034";
    fs::create_directories(folder);
    std::ofstream(folder / "llama-server") << "#!/bin/sh\n";
    std::ofstream(folder / "libggml-vulkan.so") << "";
    const std::string managed = (folder / "llama-server").string(), own = (box.project / "llama-server").string();
    box.write("llama-server", "#!/bin/sh\n");
    llama::Release newer;
    newer.tag = "b13368";
    CHECK(engine_facts(managed, std::nullopt, 1) == "b13034 · Vulkan · up to date" && engine_facts(managed, newer, 1) == "b13034 · Vulkan · b13368 is out" && engine_facts(managed, std::nullopt, 0) == "b13034 · Vulkan" &&
          engine_facts(own, std::nullopt, 1) == "CPU · your own" && engine_facts("", std::nullopt, 1).empty());
    const std::time_t now = *discover::parse_time("2026-12-22T12:00:00Z");
    CHECK(checked_text(managed, now - 60, now) == "Checked today" && checked_text(managed, now - 24 * 3600, now) == "Checked yesterday" && checked_text(managed, now - 72 * 3600, now) == "Checked 3 days ago" &&
          checked_text(own, now, now).empty() && checked_text(managed, 0, now).empty());
    const auto words = [](const Line& line) { return line.start + " · " + line.end + (line.warn ? " !" : ""); };
    CHECK(words(files_summary(held(models, beside), disk(18.7 * kGiB, {}, {2 * kGiB}))) == "Files · 2 models · 5.0 GB · 18.7 GB free on this disk");
    CHECK(words(files_summary(held(models, beside), disk(1.5 * kGiB, {}, {2 * kGiB}))) == "Files · 2 models · 5.0 GB · 1.5 GB left on this disk !");
    CHECK(words(engine_summary(managed, newer, 1, std::nullopt)) == "Engine · llama.cpp b13034 · Vulkan · b13368 is out" && words(engine_summary(managed, std::nullopt, 1, std::nullopt)) == "Engine · llama.cpp b13034 · Vulkan · up to date");
    CHECK(words(engine_summary(managed, newer, 1, model_card::Notice{"Your engine can't use your Radeon 8065S", "", ""})) == "Engine · llama.cpp b13034 · Vulkan · Your engine can't use your Radeon 8065S !");
    CHECK(words(engine_summary("", std::nullopt, 0, std::nullopt)) == "Engine · llama.cpp isn't set up" && engine_summary(managed, std::nullopt, 0, std::nullopt).end.empty());
    unsetenv("MASON_DATA_HOME");
}
