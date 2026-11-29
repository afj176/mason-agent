# Before-and-after test proof

A test counts as proof that a change works when it **fails on the code before the change and passes after it**. This is
how SWE-bench and SWT-bench grade fixes. No agent harness does it in code today (Codex CLI, Gemini CLI, OpenHands,
SWE-agent, Aider, OpenCode, Cline, Goose, Claude Code hooks): they leave "did it work?" to the model or to one exit code.
Mason does it for the user's own change, on Windows, macOS, Linux and every CLI, with the same rules.

Principles:

- **No setup.** Mason finds the project's test framework from the project's own files. Nothing is required: a project
  with no tests is never blocked, the card just says no test covers the change.
- **No plugins added to the project.** A framework is read through output it can already write. When it has no
  structured output, the whole command's exit code is the proof.
- **The model is never asked to run the old code.** Mason does it.
- **Only real failures block.** A test that broke, or a new test that fails, sends the work back. A test that proves
  nothing, a flaky test or a suite that cannot run is shown, not enforced.

## When it runs

At the end of a Build run that changed files, after the failed-command checks and before the acceptance checks.

- **Auto:** automatically, inside the same sandbox as the agent's own commands (network as the session allows).
- **Edits / Review edits:** Mason asks once, showing the commands: "Run the project's tests before and after the
  change?" A no skips the proof for this run.
- **Read-only / Ask:** never (nothing changed).

## 1. Finding the suites

The framework catalog (`shared/test-proof/frameworks.json`) has one row per framework. Each platform carries the same
rows in code, and a test on each platform checks its rows match the JSON exactly.

A row matches a folder when:

1. any of its `markers` match: a file (glob, relative to the folder) exists, and, when `contains` is given, the file
   contains that text; and
2. its `program` can be found (see below).

Mason looks for markers in the project root and in folders up to three levels down (never inside `node_modules`,
`.git`, `vendor`, `.venv`, `venv`, `target`, `build`, `dist`, `bin`, `obj` or Mason's own folders). Each match is a
**suite**: a framework in a folder. Only suites whose folder contains a changed file run. At most 4 suites run; the
deepest folder wins when suites nest.

Within one folder, rows that share a `group` exclude each other, and the first in catalog order wins (pytest before
nose2 before unittest; a named JavaScript framework before `npm test`; Pest before PHPUnit; nextest before cargo test;
CTest or Meson before `make test`).

### Finding the program

`program` lists alternatives in order; the first one found is used.

- A relative path (`node_modules/.bin/jest`, `.venv/bin/python`, `vendor/bin/phpunit`, `./gradlew`) is looked up in the
  suite folder. On Windows, `…/bin/name` also tries `…/Scripts/name.exe`, and every name also tries `.exe`, `.cmd` and
  `.bat`.
- A bare name (`go`, `cargo`, `python3`) is looked up on the PATH.
- A program with spaces (`bundle exec rspec`) is found by its first word.

### The command

`command` is one command line, run through the session's shell from the suite folder. Placeholders:

| Placeholder | Meaning |
|---|---|
| `{program}` | the program that was found, quoted when needed |
| `{report}` | a fresh file path for this run, inside Mason's scratch folder in the project |
| `{reportDir}` | a fresh empty folder for this run, inside the same scratch folder |
| `{buildDir}` | the first of the row's `buildDirs` that exists in the suite folder |

The time limit is 10 minutes per run. Output beyond the platform's command limit is cut, as for any command.

### Reading results

`report` is `stdout` (the command's output), `{report}`, or a glob (relative to the suite folder or `{reportDir}`).
Report files must be written during this run (modified after it started); stale files are ignored.

| Reader | Reads |
|---|---|
| `junit` | `<testcase>` elements in one or more XML files. Id: `classname.name` (or `name`). `<failure>`/`<error>` fail, `<skipped>` skips. `file` attribute when present. |
| `trx` | `UnitTestResult` (`testName`, `outcome`) in one or more `.trx` files. |
| `tap` | `ok N - name` / `not ok N - name`, `# SKIP` / `# TODO` skip. |
| `go-json` | `go test -json` events with `Test` and `Action` pass/fail/skip. Id: `package/Test`. File: the package folder. |
| `dart-json` | `dart test --reporter json` / `flutter test --machine`: `testStart` + `testDone` (hidden ones ignored). File from `test.url`/`root_url`. |
| `jest-json` | `--json` output: `testResults[].assertionResults[]`. Id: `fullName`. File: `testResults[].name`. |
| `rspec-json` | `--format json`: `examples[]`. Id: `full_description`. File: `file_path`. |
| `cargo-text` | `test NAME ... ok|FAILED|ignored` lines. |
| `nextest-text` | `PASS [t] binary test` / `FAIL …` / `SKIP …` lines. |
| `unittest-text` | `name (module.Class) ... ok|FAIL|ERROR|skipped` lines (Python 3.11+ also `module.Class.name`). |
| `minitest-text` | `Class#test_name = 0.00 s = .|F|E|S` lines (`TESTOPTS=-v`). |
| `exit` | No per-test results: the whole suite is one result named after the framework, passed when the exit code is 0. |

Each result is `{id, outcome: passed|failed|skipped, message, file}`. A test reported twice keeps its worst outcome.

A run is **unusable** when it produced no results and exited non-zero with no failed test, when a report file was not
written, or when it timed out. An unusable run never proves or blocks anything; the card says the tests couldn't run
and why ("No module named pytest", "timed out after 10 minutes").

## 2. The runs

`changed` is every file that differs between the snapshot taken at the start of the request and now. A changed file is
a **test file** when it matches the suite's `tests` globs; otherwise it is a **source file**.

1. **After:** run the suite on the current files.
2. **Before:** only when source files changed. Mason puts back the original version of every changed *source* file
   (deleting source files the change added, restoring ones it deleted), keeps the current *test* files, runs the suite,
   and restores the change. This is SWE-bench's "test diff on the base commit", done in place so dependencies, virtual
   environments and build caches work as they are.
3. **Confirm:** only when a test that passed before fails after. The after run is repeated once.

### Putting the change back safely

1. Capture a snapshot `after` of the project.
2. Write the original contents (from the request's start snapshot) and capture snapshot `swapped`.
3. Write a journal `{after, swapped}` to the Mason profile (`test-proof/<project key>.json`).
4. Run the suite.
5. Restore from `swapped` to `after` with the snapshot restore, which only touches a file still exactly as Mason left
   it. A file someone edited during the run is left alone and reported.
6. Delete the journal.

If Mason stops between 3 and 6, the next run in that project (and Mason's start-up recovery) restores from the journal
first. The user's change is never left half put back.

## 3. Verdicts

For each test in the after run (`A`), with its before result (`B`, when the before run happened):

| A | B | Verdict | Blocks? |
|---|---|---|---|
| passed | failed | **Proven** · "failed before your change, passes now" | — |
| passed | missing, its file is one of the changed test files, and the before run was usable | **Proven** · "couldn't run before your change, passes now" (a new test that needs the new code, as SWE-bench counts it) | — |
| passed | missing, and its file is not one of the changed test files (or is unknown) | **New** · "added with the change" | — |
| passed | passed, in a changed test file | **Doesn't prove** · "passes with or without your change" | — (the model is told once) |
| passed | passed | **Still passing** (counted, not listed) | — |
| failed | passed | **Broke** · after the confirm run, if it now passes it is **Flaky** instead | yes |
| failed | failed | **Already failing** · "failed before your change too" | — |
| failed | missing / no before run | **Fails** | yes |
| skipped | any | ignored | — |

When there was no before run (only tests changed), every passing test is **Still passing** and every failing test is
**Fails**.

When the before run was unusable because the suite doesn't build on the old code (common in compiled languages when a
test uses something the change adds), passing tests are **Couldn't compare** and the card notes "The tests don't build on
the code before your change, usually because they use something the change adds."

### Flaky tests

Mason keeps a record of results per project (`test-records/<project key>.json` in the data home): for each
`suite::test`, the last 20 results as `{fingerprint, outcome, at}`. The fingerprint is a hash of the suite folder's file
contents in the snapshot the run used. A test that has both passed and failed on the same fingerprint is **Flaky**:

- its pass is never counted as proof (Proven becomes Flaky);
- its failure never blocks (Broke and Fails become Flaky).

This uses runs Mason makes anyway; no suite is ever rerun just to look for flakiness. The only extra run is the
confirm run above.

## 4. What the model is told

- **Broke / Fails:** the work goes back, like a failed acceptance check, with the test, its message and "it passed
  before your change" where it did. Counts toward the same three repair attempts.
- **Doesn't prove:** once per request: "`test_x` passes on the code before your change too, so it doesn't show the change
  works. If it is meant to prove the change, make it check the new behaviour." The model may change the test or finish;
  finishing again is accepted.
- Nothing is sent for Proven, Still passing, Already failing, Flaky or unusable runs.

## 5. The card and the CLI

The checks card gets a **Tests** group (label: "Tests · pytest", or "Tests" with several frameworks):

| Verdict | Mark | What | How |
|---|---|---|---|
| Proven | ✓ | `` `name` proves the change `` | Failed before your change, passes now |
| New | ✓ | `` `name` passes `` | Added with the change |
| Doesn't prove | · | `` `name` passes with or without your change `` | So it doesn't show the change works |
| Still passing | ✓ | `N other tests still pass` | Ran before and after your change (or: after your change) |
| Broke | ✗ | `` `name` broke `` | Passed before your change · Expected: Passes, as before · Saw: the failure's first line |
| Fails | ✗ | `` `name` fails `` | Expected: Passes · Saw: the failure's first line |
| Already failing | · | `` `name` was already failing `` | It failed before your change too |
| Flaky | · | `` `name` is flaky `` | It has passed and failed on the same code |
| Couldn't run | · | The tests couldn't run | the reason, in plain words |
| Couldn't compare | · | The tests don't run on the old code | Usually because they use something the change adds |

Test names are shown short: the last segment of the id, in backticks. The full id, framework, folder and command are in
the row's details. An `exit` suite's row reads "The project's tests" instead of a test name.

The status line on completion adds the proof: "Completed · 3 files changed · proven by 2 tests". The CLI prints the
same card text.

## 6. Out of scope

- Rerunning whole suites to hunt for flakiness.
- Asking the model to run old code, or to set a test command.
- Installing reporters or plugins in the project.
- Blocking when no test exists or nothing proves the change.
- Coverage of changed lines (SWT-bench's ΔC). A later step may add it for frameworks that report coverage.
