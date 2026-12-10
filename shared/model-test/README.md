# Mason's model coding test

One small, fixed task that every platform runs the same way (Models › Picks for this PC, `/models test`). Mason copies
this folder (without this README) to a temp folder, sends `request.txt` as a normal Build request in Auto, and lets the
agent work. When the agent stops, Mason runs the four browser scenarios in `mason.acceptance.json` itself, so the score is
Mason's own measurement, not the model's opinion. The file belongs to this test only; projects have no such file.

Recorded per model in `model-records.json` at `models[<key>].jobs.test`: finished (all 4 pass before the run ends) and time, tool calls
right / wrong / fixed, scenarios passing, tokens per second. The starting page has three bugs on purpose: the count
includes finished chores, there is no Clear done button, and there is no empty message.
