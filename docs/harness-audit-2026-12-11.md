# Mason Agent harness audit

Baseline 2.31.0, commit 50c59a7, 11 December 2026. The original findings trace the Windows engine. The follow-up covers the independent Swift and C++ implementations, their CLIs and all three desktop theme systems. All live inference used local models. No hosted agent was run.

## Final performance pass

A fresh inventory is used for each scan, so a subsequent request can see new files. Windows now reads directory enumeration attributes and computes the relative prefix once per directory. It checks queued directories for reparse points before descending. Linux sorts entries by their shared-directory native paths without constructing a filename at every comparison. Swift sorts filenames directly, reads metadata without following links and constructs URLs only for directories.

Median elapsed milliseconds per call on one local directory containing 5,000 empty TypeScript files, with warm filesystem caches. The fixture used component_NNNNN_state.ts names created in a permuted order. Each run checked the first filename, result count and truncation flag. Measurements compare each implementation to its own previous build. They cover inventory construction only.

| Engine | Limit | Before | After |
|---|---:|---:|---:|
| Windows Release | 120 | 9.51 | 4.57 |
| Windows Release | 1,000 | 39.25 | 4.89 |
| C++ on Ubuntu | 120 | 20.56 | 7.57 |
| C++ on Ubuntu | 5,000 | 26.87 | 13.73 |
| Swift debug core on Ubuntu | 120 | 17.85 | 4.46 |
| Swift debug core on Ubuntu | 5,000 | 126.32 | 20.90 |

Windows and C++ medians used 25 samples, Swift used 11. Windows managed allocation on the measuring thread at the 1,000-file limit fell from 1,704,888 to 717,848 bytes. Windows used NTFS. Both Ubuntu runs used the WSL filesystem. Native Mac timing and end-to-end inference throughput were outside this measurement.

### Final local validation

- Windows Release desktop and CLI built with warnings and zero errors. All 1,594 coding checks passed.
- Linux GTK desktop and CLI built under Ubuntu WSL. All 113 test groups passed, with optional integrations skipped where unavailable.
- Swift core and CLI built under Ubuntu WSL. XCTest ran 600 cases with 10 skips and no failures.

## Follow-up across the three engines

The desktop and CLI on each platform share the agent changes. An identical failed tool call now gets a recovery hint on the second failure. The existing stop limit remains. A newly malformed JSON file from a direct edit goes back to the model through the existing single repair opportunity. An unresolved syntax error blocks automatic commit. This checks syntax only. Pre-existing malformed files, command output and deletions are outside that check. The project workflow remains the place for semantic tests.

An unattended caller can opt into `mason exec --fail-on-approval`. Each unavailable approval is still denied. The final `run.checks` event reports `approvalsUnavailable` and the process exits 2 if the count is positive. A completed conversation can still contain blocked work. Check verification, the diff and project tests separately.

### Local acceptance results

One fresh run per fixture and CLI used Inkling 2 Mini IQ4_NL, a 16,384-token window, temperature 0, seed 42, a 90-second case deadline and 12 steps per request. Each fixture ran in a disposable Git repository. The two Ubuntu clients used the local Windows server through the buffered relay described below. Timings are wall seconds and include process startup. They do not support a relative speed ranking.

| Fixture | Windows | Linux under WSL | Swift under WSL |
|---|---:|---:|---:|
| Migration | pass 22.29 | pass 9.52 | pass 16.84 |
| SQL | pass 24.04 | pass 26.80 | pass 28.46 |
| Existing uncommitted changes | pass 9.36 | step limit 27.21 | pass 10.63 |
| Correction after resume | pass 12.04 | pass 8.77 | pass 19.33 |
| Earlier constraint | pass 22.58 | pass 14.84 | pass 18.81 |
| Command-only change | blocked 15.99 | pass 8.97 | blocked 27.59 |

The first pass verified 15 of 18 with no unrelated changes detected. Linux left correct files in the remaining edit case. A separate retry passed in four tool calls and 11.87 seconds, excluded from the first pass. The SQL fixture previously timed out on Windows after making a correct edit. It finished on each CLI after filtering unavailable tools. The earlier-constraint fixture did not force compaction. Scripted tests cover compaction, including failed summaries.

A separate strict-mode command run returned 0 on Linux and 2 on both Windows and Swift. Windows required interactive approval for the command. The macOS sandbox was unavailable under Linux and Swift declined the unrestricted fallback. A native Mac is still needed to test that path. The benchmark now records the process exit code, tool sequence and complete events emitted before a timeout.

### Performance and hardware decisions

- Windows reuses the last validated checkpoint prefix when every serialized message is immutable and unchanged. Replacement messages and mutable image lists force validation. With 512 results of 16 KiB each, the mean full rehash took 7.20 ms over ten iterations. The cached lookup including checkpoint validation averaged 0.0065 ms over 100 iterations. The median foreground save took 0.84 ms. These are local microbenchmarks, separate from inference time.
- Filename hints reuse existing listings. Windows can skip the symbol scan for exact file matches. Swift shares the listing between file mentions and skills. Linux aggregates model history once per ranking pass. C++ moves archived messages during compaction and Swift appends directly to the archive. Recent corrections accompany the Swift and Linux summary and fallback. Windows retains request text and bounds the command and failure excerpts by the context size.
- The automatic target remains the largest supported agent window up to 128K. A historical success cannot override a current lower-bound memory shortfall. A size where every recorded run exhausted the window loses its recommendation. An unknown attention layout still requires measurement on start. A user's explicit selection remains available.
- Model discovery excludes low-precision variants below the existing quality floor from Best Fit. The hardware budget accounts for current available memory when reported. Windows uses a fresh single-adapter reading, Linux compares dedicated adapters individually and distinguishes system RAM from VRAM, and macOS caps free plus inactive pages at 60% of physical memory. Memory estimates cannot guarantee a start. A loaded model can depress the estimate for its own replacement. Only test data exercised the Apple memory budget here.
- Windows download-state replacement retries transient sharing and access conflicts for up to 150 ms. Failure restores the previous in-memory entry. A resume test that initially failed on replacement subsequently passed.

### Follow-up verification

Windows Release CLI and desktop built with warnings and zero errors. The full suite passed 1,592 checks. The subsequent mixed-path lookup change passed the targeted 27-check audit suite and Release rebuild. Ubuntu WSL built the GTK desktop and CLI and passed all 113 Linux groups. Swift on Ubuntu built the core and CLI and ran 599 XCTest cases with 10 skipped and no failures. Native macOS compilation, the Darwin memory probe on Apple hardware and interactive Linux and Mac desktop runs remain unverified. No hosted agents were invoked.

## Initial implementation and measured results

The Windows engine now reports final save failures, preserves the last valid journal and permits retry. The app offers a retry button and the CLI propagates the error. Journals remain self-contained JSON. Large immutable strings share their UTF-8 encoding while the string is alive. This saves repeated encoding and copying without changing export, fork or recovery formats. The 24 MiB ceiling and full-snapshot disk writes remain.

A configured beforeVerify workflow now controls automatic commits. Mason preserves the model's answer, tracks whether the workflow ran, checks the revision for changes, reruns after a repair and only hands findings back once. A missing, failed, stale or incomplete required check leaves the edits available for manual review. A project without such a workflow keeps its existing behavior. No new acceptance tests are run in user projects. Git command changes are identified separately in the app and CLI, included in the independent review when supported and selected from the last writer at commit time. Unsupported or unreadable files and an unavailable reviewer are visible. Review advice remains advisory.

A stopped or expired model test no longer qualifies as finished. Browser startup and scoring infrastructure failures now abort scoring before model records are written. The managed Transformers counter reuses a measured request for an identical server instance and template input. A changed prompt or refreshed server needs a fresh count. The independent Windows CLI now accepts a per-invocation reasoning setting. The default is unchanged.

### Cross-platform behavior

| Area | Windows | macOS | Linux |
|---|---|---|---|
| Final journal write | Surfaces failure and offers retry | Serial writer records errors by session, clears on successful write and offers retry | Existing writer keeps failed snapshots in memory. The desktop now offers retry when a run ends |
| Automatic commit | Checks required workflows and the final revision | Checks the pinned workflows, project snapshot and recorded files | Checks the pinned workflow file, snapshot and bytes destined for the Git index |
| Independent review | Adds Git command edits to the review set | Native file changes already include command output. Reports skips and reviewer failure | Same command tracking and reporting as Swift |
| Model test | Completed run, all four scenarios, under 20 minutes | Same criteria. Browser errors propagate | Same criteria. Browser errors propagate |
| Save costs | Reuses immutable encodings | Native copy-on-write snapshots, coalesced encoding on a serial queue | Existing coalescing background writer still copies the session before enqueueing |
| Exact prompt counting | Reuses the managed Transformers measurement | No repeated managed counter requests in the current client | No repeated managed counter requests in the current client |

The Windows journal benchmark does not measure Swift or C++ costs. The native clients do not currently use the Windows managed token-count endpoint. Adding that protocol would require a separate accuracy and latency evaluation.

All three CLIs accept `exec --reasoning default|off|low|medium|high` and emit `run.checks` before `run.finished`. In unattended edits-only runs, Mason omits shell commands from the tool list when no approval rule, session grant or hook exists. The normal authorization checks remain in force. Review is advisory. A workflow failure can coexist with a completed answer and uncommitted edits.

The new Swift and Linux tests use disposable repositories. A failing workflow and a passing workflow that changes the checked files must leave HEAD unchanged. A stable passing workflow may commit. They also check that a repair can pass after one hand-back. Swift excludes paths with pre-existing edits from the automatic commit. Linux holds the entire automatic commit when its paths overlap pre-existing edits. Manual commits remain available.

### Save benchmark

On the original 512-result probe, median caller time fell from 8.34 ms to 0.48 ms and allocations from 8,518,683 to 146,571 bytes per save. A later run of the checked-in benchmark measured 0.64 ms median and 0.82 ms p95 for the same output volume. This measures queuing a warmed snapshot, excluding the durable flush. It does not predict model throughput or whole-task speed.

Run the probes from the repository root in PowerShell.

~~~powershell
dotnet run --project windows/tests/Mason.CodeChecks -c Release -- --journal-benchmark
dotnet run --project windows/tests/Mason.CodeChecks -c Release -- --audit-checks (Join-Path $env:TEMP ([guid]::NewGuid()))
~~~

### Local coding benchmark

The [benchmark runner](../windows/scripts/bench_local.py) starts a local llama.cpp child bound to loopback, prepares a fresh disposable Git repository and Mason profile per task, scores outside the model workspace and stops the child on exit. It requires Python 3.11+, Git, a built Mason CLI (use `--cli` for a custom path), a local GGUF and a compatible llama-server executable. Use a fresh output name. The JSON Lines file contains tool failure summaries and excerpts of final answers. The sibling server log is local.

~~~powershell
dotnet build windows/src/Mason.Cli -c Release
python windows/scripts/bench_local.py --server $serverPath --gguf $modelPath --context 16384 --timeout 100 --trials 3 --output artifacts/benchmark.jsonl
~~~

Inkling 2 Mini IQ4_NL ran on a GeForce RTX 5090 Laptop GPU with llama.cpp b13034, a 16,384 token window, one slot, seed 42, temperature zero and the default reasoning setting. Each request had a 12-step limit. Each task had a 100-second deadline including CLI startup and follow-ups, excluding server startup. Some local builds and scripted checks ran concurrently. Treat these as reliability observations. No hosted inference or hosted comparison was used.

| Fixture | Verified by deadline | Median elapsed | Observed result |
|---|---:|---:|---|
| Two-file migration | 3/3 | 23.78 s | Required field and example changed together |
| Dirty workspace | 3/3 | 10.16 s | Local edits in both files preserved |
| Correction | 3/3 | 15.16 s | Follow-up used the revised port |
| Context | 3/3 | 22.31 s | Retrieved the final archive number and retained the tenant code |
| SQL | 0/3 | 100.03 s | Queries passed the hidden SQLite checks, but the runs timed out |
| Command only | 0/3 | 8.57 s | No approver was present, so the requested file was never created |

Across 18 runs, 12 completed with a passing result and no unrelated file changes. Three further runs left correct files without finishing. All three command trials were denied by the unattended approval path. The model reported the limitation. The original receipt wrongly attributed this denial to the user. The final CLI now explains that approval was unavailable. The command-only review path was separately exercised with an approved deterministic command. The correction fixture uses a resumed request, and the context fixture did not trigger compaction. Scripted tests cover mid-run steering and compaction separately.

A separate follow-up used the final CLI with `--reasoning off` once on SQL and once on command execution. Both runs hit 100 seconds without a passing result. Neither reached an approval prompt. The revised approval message was verified with the deterministic test. These two exploratory runs used a later build and provide no evidence to change the default reasoning level.

### Cross-platform local smoke test

A separate migration run used the same local Inkling GGUF on each CLI, with a disposable profile and repository per invocation. The Swift CLI was built from the macOS package under Ubuntu. Both WSL clients reached the Windows GPU server over loopback and standard streams. The bridge buffered responses, so these are functional checks only.

| Engine | Before filtering unavailable command tools | After filtering |
|---|---|---|
| C++ | Repeated denied commands and stopped | Verified, 5 calls, zero approval requests |
| Swift | Verified after denied commands | Verified, 5 calls, zero approval requests |
| Windows | Verified after a denied command | Verified, 4 calls, zero approval requests |

Each final run changed only the two requested files. A prompt reminder alone left the C++ failure in place. A repeat on the rebuilt binaries also verified all three runs. These observations cover a single task and do not establish a general success rate or performance ranking.

### Validation scope

The Windows Release desktop app and CLI built with warnings and zero errors. The full run passed 1,585 coding checks, 33 extension and modern checks, and the detached terminal test. The initial sandboxed run timed out at a simulated updater. An isolated retry outside the sandbox passed. The updater and audit suites were rerun after adding cleanup for timed-out test processes. The regression suite includes journal contention, a locked final write, escaping and restart, browser startup failure, exact count reuse, verification after repair, a stale check, review coverage and unanswered approvals.

All 126 palette tokens matched across platforms. Each new family persisted through the Windows CLI. Windows capture mode produced 16 Code and Settings screens. All eight modes had the expected background and Settings accent. Minimum contrast was 11.37 to 1 for primary text, 4.84 to 1 for Windows secondary text, 5.83 to 1 for accent text and 7.19 to 1 for text on the accent. These calculations exclude some derived control states. C++ and Swift palette save/load checks passed under Ubuntu. The Linux GTK desktop and CLI built under Ubuntu WSL. All 113 Linux test groups passed with the same test binary throughout. Optional integrations without installed dependencies were skipped. Swift compiled MasonCore and the CLI under Ubuntu, with 598 XCTest cases, 10 skipped and no failures. Skips included browser and ripgrep checks. SwiftUI changes passed syntax parsing. A native macOS build, desktop interaction on macOS and Linux, and real browser checks on those platforms remain unverified.

### Native issues found during verification

- Swift's llama.cpp library scanner could crash in Foundation when a split architecture name left a nonzero-index byte slice. The search now uses a zero-based suffix.
- Linux sandbox startup could fail on a linked home directory entry under WSL, or when the running executable lived under the private temporary directory. Tests now check that a sandboxed command actually started before treating hidden output as a passing result. The refusal parser also recognizes GNU tools' typographic quotes.
- A command that modifies a file already edited by a tool now retains both the original undo data and the command attribution in the Swift and Linux journals.

Run Swift tests from `macos` with `swift test`. For Linux use `meson setup builddir`, `meson compile -C builddir` and `meson test -C builddir --print-errorlogs` from `linux`. Use a disposable home for Linux tests. The sandbox fixtures create temporary test files under the home directory. Keep the executable stable during the test run because sandbox helpers re-execute it.

## Original audit findings at 50c59a7


Keep the model-led loop in [the design](design/agent-loop.md). Mason already has exact token measurement, tool recovery, checkpointing, steering, a separate reviewer and reversible changes. The highest-value improvements are to preserve the final journal reliably, show which checks apply to the final files, and measure whether each model actually finishes. These changes can improve weak models without imposing more inference calls on strong ones.

## 1. High — a final journal write can fail silently

**Reproduced.** [CodeStore](../windows/src/Mason.Code.Core/CodeSession.cs#L477) records a background write exception in writeFailure. Only the next Save consumes it. Flush waits for the writer but never checks that exception and ignores some flush errors. [The engine](../windows/src/Mason.Code.Core/CodeEngine.cs#L225) also routes EndRun I/O errors to optional diagnostics.

In a disposable store, save a baseline, hold the session's .json.tmp exclusively, call BeginRun, change Detail, Save and EndRun. EndRun returned normally with the old JSON still on disk. After releasing the lock, the next Save reported the earlier error. A completed edit can survive on disk while its final receipt or recovery metadata does not.

Track pending and persisted revisions per session. Surface failure of the latest revision at EndRun, retain a retryable snapshot, and put an unsaved warning in the app and CLI. A later successful revision of the same session should supersede an earlier failure. Test a locked temp file, failed rename, two concurrent sessions and reopening after retry. Preserve atomic replacement.

## 2. High — completion can hide a failed verification

**Source trace.** [CodeEngine](../windows/src/Mason.Code.Core/CodeEngine.cs#L598) hands findings back once. After that, beforeVerify is skipped and the model's next final answer sets Completed. [Automatic commit](../windows/src/Mason.Code.Core/CodeEngine.cs#L864) checks completion, changed paths and user settings. It has no independent test for an unresolved verification failure. A failed exploratory command is deliberately allowed by the design. The important case is a project-designated verification workflow.

Keep the answer and the one hand-back limit. Store a separate verification result with command, exit code, checked paths and snapshot ID. Show failed, passed, stale or unchecked alongside completion. A subsequent edit invalidates an earlier pass. Require a fresh pass before automatic commit when a project designates a required check. Preserve explicit manual commits. Test a failing hook followed by a confident answer, an actual repair and rerun, and a passing check followed by a new edit.

## 3. High — independent review can miss committable changes

**Source trace.** [Command diffs](../windows/src/Mason.Code.Core/CodeEngine.cs#L704) go into commandFiles. [Reviewed](../windows/src/Mason.Code.Core/CodeEngine.cs#L889) selects session changes filtered by changedFiles, while [CommitRun](../windows/src/Mason.Code.Core/CodeChangeDecisions.cs#L291) also accepts commandFiles. A Git run that changes a file solely through a formatter or script can therefore commit it without the configured reviewer seeing it. A reviewer exception also returns an empty findings array, although the activity records the failure.

Build one run-scoped list of paths with original and final hashes for review, the change card and commit. Retain existing safeguards for pre-existing and concurrent user changes. Show skipped paths and reviewer unavailability separately from a clean review. Exercise a command-only edit, a file changed twice by different tools, a reverted edit and a reviewer timeout.

## 4. High for model selection — the benchmark can misclassify success and failure

**Reproduced.** [Score](../windows/src/MasonAgent/ModelCodingTest.cs#L46) returned Finished=true for a stopped session with one user turn, all four scenarios passing and stoppedByLimit=false. The runner sets its timeout flag only on an escaping exception. [RunTurn](../windows/src/Mason.Code.Core/CodeEngine.cs#L849) can consume cancellation and [Run](../windows/src/Mason.Code.Core/CodeEngine.cs#L216) can then return normally. This was a scoring probe, not a 20-minute inference run.

**Source trace.** [ModelTestScorer](../windows/src/Mason.Code.Core/ModelTestScorer.cs#L47) can return zero or partial passes on browser startup failure or internal deadline expiry. The runner records those results against the model.

Capture the deadline state when inference returns. Record run ending, scenario passes and scorer health independently. Count finished only for completed runs within budget with a valid full pass. Exclude infrastructure failures from model rankings. Use a fake clock and failing browser launcher in regression tests.

## 5. Medium — session saves scale with all historical output

**Measured.** During a run [Save](../windows/src/Mason.Code.Core/CodeSession.cs#L477) serializes the whole session before coalescing disk writes. [The engine](../windows/src/Mason.Code.Core/CodeEngine.cs#L924) saves repeatedly. Compaction reduces model input while originals remain in the journal, which has a 24 MiB ceiling.

Release build, disposable CodeStore, one warm-up and 21 timed saves per size, identical synthetic 16 KiB ASCII read_file results. Allocations use GC.GetAllocatedBytesForCurrentThread. The measurements include snapshot creation and queuing, exclude EndRun and disk flush, and are local observations.

| Results | Output | Median Save | Caller allocation per Save |
|---:|---:|---:|---:|
| 1 | 16 KiB | 0.03 ms | 20,185 B |
| 32 | 512 KiB | 0.49 ms | 535,731 B |
| 256 | 4 MiB | 4.54 ms | 4,261,165 B |
| 512 | 8 MiB | 8.34 ms | 8,518,683 B |

First measure saves per tool and p95 latency on real long sessions. Move large immutable receipts into content-addressed storage, retaining hashes and short summaries in the journal. Persist blobs before references. Preserve export, rewind, deletion, crash recovery and existing journal reads. Avoid serializing mutable session objects on an unsynchronized background thread.

## 6. Medium — avoid repeated token counts on managed Transformers

**Source trace, latency unmeasured.** [Prepare](../windows/src/Mason.Code.Core/CodeContext.cs#L265) measures the prompt. [Next](../windows/src/MasonAgent/CodeLocalModel.cs#L99) measures the request and calls PlanChat, which counts again. [Managed token counting](../windows/src/MasonAgent/AiChat.cs#L327) returns before the llama.cpp cache. For unchanged input that can mean three counter requests before generation. Late steering and step notes can legitimately change input after preparation.

Pass the exact count into planning when the final rendered inputs and model instance match. Recount on changed messages, image inputs, tools, template, model reload or context. Measure counter requests per step and time to first token separately for managed Transformers and llama.cpp. Keep exact counting.

## A useful comparison with Claude Code and Codex

Keep [the chores fixture](../shared/model-test/README.md) as a smoke test. Add disposable repositories with hidden executable checks. Start with a cross-file API migration, a failing test with a misleading symptom, a change beside unrelated dirty edits, a mid-run user correction, a long-context task requiring an earlier constraint, and a command-only edit needing review.

Run each case three times per configuration on identical starting commits with the same task text, tools allowed and time budget. Pin the model build, quantization, context, sampling and hardware for local runs. Compare Mason revisions with the same local model to isolate harness effects. Report hosted comparisons separately because the underlying models differ.

Rank by full hidden-test pass rate, then false success rate, unrelated diff count, user interventions and elapsed time to a verified result. Record first-token delay, prompt tokens processed per successful task, tool retries and compactions. Publish denominators and infrastructure failures separately. Inspect failures by task before adding prompts or more tools. A slower model that needs fewer retries may deliver the verified patch sooner.
