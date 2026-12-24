# Fixes from the December review

Asked for on 2026-12-23: every problem found in the review of version 2.38.2, in one pull request. Windows, macOS and
Linux, in the app and in `mason`. The rules that hold on every platform come first (1–24, and 26 at the end);
fixes that belong to one platform are in 25. Where a section names words, use exactly those words.

The three platforms run the same cases: `shared/tests/command-rules.json` (section 1), `shared/tests/rich-blocks.json`
(section 10) and `shared/tests/sanitized-export.json` (section 12).

## 1. Saved rules

A saved rule skips the question ("Always allow") or refuses ("Always deny"). It must never answer for something it
does not name.

### Reading a command

A command is read the way the session's shell reads it. The result is its parts (each a list of words) and whether it
is **plain**. Only a plain command can be allowed by a rule. Anything not listed here makes it not plain.

**Every shell**

- Parts end at `;`, `|`, `||`, `|&`, `&&`, `&` and line breaks outside quotes.
- `#` at the start of a word begins a comment that ends with the line (not in Command Prompt).
- `2>&1` and other redirections to a stream, and redirections to nowhere (`/dev/null`, `NUL`, `$null`), are dropped.
  Any other `<` or `>` is not plain.
- An unfinished quote is not plain. Nor is a control character other than tab and line break.
- A part is not plain when its program word starts with `$` or `%`, holds `*`, `?` or `[`, or is an assignment
  (`NAME=value`).
- `cd DIR` is dropped only when DIR is written out and stays inside the project. Any other `cd` is a part like
  another, so it needs its own rule. (`pushd`, `popd`, `chdir`, `Set-Location` and `sl` are read the same way.)
- A shell given a command to run (`bash -c`, `sh -c`, `cmd /c`, `powershell -Command`, and any other option) is not
  plain. `bash build.sh` is.

**bash, zsh and sh (also Git Bash)**

- `'…'` is literal. In `"…"` a backslash escapes `$`, `` ` ``, `"`, `\` and a line break. Outside quotes it makes the
  next character an ordinary one, and joins lines.
- Not plain: `$(`, `${`, `$[`, `` ` ``, `$'`, `$"`, and `(`, `)`, `{`, `}` outside quotes. Git's own `@{…}` (letters,
  digits and `-:./` inside) is fine. `$NAME` in an argument is fine.
- Not plain: a part that starts with one of the shell's own words (`!`, `if`, `then`, `else`, `elif`, `while`,
  `until`, `for`, `do`, `case`, `select`, `function`, `coproc`, `[[`, `time`).

**PowerShell**

- `'…'` with `''` for a quote. `"…"` with `""`. Upper and lower case are the same.
- `&` at the start of a part calls the program that follows. Elsewhere it ends the part.
- Not plain: a backtick, `$(`, `(`, `)`, `{`, `}`, `@'`, `@"`, `--%`, and any curly quote (PowerShell reads those as
  quotes).

**Command Prompt**

- Only `"` quotes; `'`, `` ` ``, `$` and `#` are ordinary characters. A quote that meets a line break is not plain.
- Not plain: `^`, `(`, `)`, `%NAME%` when NAME is a variable that is set, `%NAME:…%`, and a program word that holds
  `,`, `;`, `=` or an unquoted `/`.

A session with no shell runs one program with its own word list. Those words are compared as they are.

### Which rule answers

- An **allow** rule matches a part when its words are the part's first words. All parts must be allowed.
- The program is compared as the file that would run. A bare name in a rule matches the bare name, or the full path of
  the program that name runs from PATH. `./git`, `/tmp/git` and a `git` inside the project are other programs. A rule
  can name such a program by the same path (`./gradlew test`).
- Command Prompt looks in the current folder first. When the project has a file by that name and PATH has one too, no
  rule answers.
- A **deny** rule matches when its words are the part's first words, whatever folder the program is in. After an
  assignment, one of the shell's own words, or a program that runs what follows it (`sudo`, `doas`, `env`, `nohup`,
  `nice`, `time`, `command`, `builtin`, `exec`, `eval`, `xargs`; `start`, `call`, `if`, `for`; `Start-Process`,
  `Invoke-Expression`; a shell with options), its words may come at any later place.
- When a command is not plain, deny rules are looked for in the raw text: quotes and the shell's escape character are
  dropped, the text is cut at `; | & ( ) { } < >`, `$(`, backticks and line breaks, and the rule's words may come
  anywhere in a piece. A match refuses. Otherwise Mason asks; at Full access, where nothing is asked, it runs.
- Deny rules for commands hold for every tool that runs a command line: commands, background jobs and terminals.
- Every line typed into a terminal is checked too, whatever runs there: read as each shell of the platform would read it,
  and as plain text, where a command may also follow `!` or `=`. One match refuses it. Allow rules never answer for a
  typed line.

### Always allow…

The ask offers the first part's program and its first argument when that is not an option, as before, with the program's
path when the bare name would not run it (`./gradlew build`), and quotes around a word with spaces. When the command is
not plain, no rule could answer for it, so **Always allow…** is not offered. In `mason` the numbers of the other
choices stay the same.

### Edits

- An edit's subject is the file's path in the project, with `/`, without `./` or `..`. A rule matches the file itself
  or a folder that holds it, never part of a name: `src` matches `src/a.cs`, not `srcx/a.cs`. Upper and lower case are
  the same on Windows and macOS.
- Every file an edit touches is looked up: each file of a patch, both names of a move. One denied file refuses the whole
  edit; without a question only when all are allowed.
- "Always allow" suggests the file's folder, or the file itself when it is in the project folder. Never an empty rule.
- Deny rules hold at every access level, for every tool that writes a file. What a command writes is not an edit.

### Workflows, sites, pages and tools of MCP servers

- A rule that allows is for exactly what it names, upper and lower case included. With `/` at the end it is for everything
  below, but not for a name that leads out again (`site/../private.html`).
- A rule that refuses also holds for longer names. The list shows it as "Starts with …".

### Refused by a rule

The model is told `A saved rule for this project says never to run "git push". Don't try it another way. If the request
needs it, ask the user.`, or for an edit `A saved rule for this project says never to change secrets/. …` with the same
ending. The step shows `Denied by project rule · git push`.

### Making a rule

- Settings, in the list of saved rules: a row to add one. `Always allow` or `Always deny`, `Commands` or `Edits`, a text
  box (`git push`, or `secrets/` for edits) and **Add rule**.
- `mason`: `/rules allow COMMAND`, `/rules deny COMMAND`, `/rules allow edits PATH`, `/rules deny edits PATH`. `/rules`
  lists them and `/rules revoke NUMBER` removes one.

When the file with a project's rules can't be read, no rule allows anything, Mason names the file where it lists the rules
and when a run starts, and never writes over it.

## 2. Undo never touches what the run did not change

- A snapshot also notes what is on disk but left out: files and folders the ignore rules hide (the folder's name is
  enough) and files over the size limits.
- A path that one side noted, or that lies in a folder it noted, is unknown on that side. It counts as unchanged:
  Undo, Redo and Rewind never delete, create or rewrite it, and it is not listed as a change.
- What only the later snapshot leaves out was known before, so the folder itself is asked while that snapshot is
  compared: a file that is gone counts as deleted, one with other content as changed. One that Mason can't read any more
  (too large now, a link, no access) can't be put back safely: Undo leaves it and names it. Ignore rules never apply to
  files Git keeps.
- When a snapshot stopped at its file limit, a path only the later one has counts as created only if the file system
  says the file was made after the earlier snapshot began.
- Redo brings back the request that was undone last, so going back several requests and forward again ends where it
  began. A rewind undoes several at once, and the earliest of them comes back first. In a session that an older version
  undid, which has no order, it is the earliest of the requests undone in a row.
- Rewind, and a fork that also returns the files, go back request by request, newest first, each with Undo's own rule:
  what you did between two requests stays, and is named.
- In the list of changed files a file's change begins at the version you last edited yourself. `Undo file` goes back to
  that version, never past it.

## 3. When the run makes its own commits

- A snapshot of a Git project records the commit it was taken at. When two snapshots have different commits, a file one
  side does not list is read from that side's own commit, and files that differ between the two commits are compared
  too. So a run's committed changes show on its card, and Undo, Redo and Rewind work past a commit. The commit itself
  stays.
- **Also commit after each run** builds on the commit that is current when it runs and holds the files as the run left
  them. Changes the model already committed are not committed again. When nothing is left, there is no commit and no
  error. It holds every file the run changed, made, moved or deleted, whichever tool did it, under the names Git knows.
- A file whose version can't be read any more (the commit is gone) is left alone and named.

## 4. Trust this folder

As in Codex and Claude Code, a folder is trusted once before Mason works in it. A project's own files can run programs
and steer the model, so this question comes first.

- **When.** The first time a folder is opened: added as a project, picked for a new session, or `mason` started in it.
  A session whose folder is not trusted yet asks when you send. A folder inside a trusted one is trusted.
- **Words.** Title `Trust this folder?`, the folder's path, then `Mason can edit files and run commands here, and
  follows the project's own instructions, workflows and hooks. Continue only if you made this project or trust where it
  came from.` Buttons `Cancel` and `Trust this folder`. In `mason`: `1 Trust this folder   2 Leave`.
- **Cancel** opens nothing and changes nothing. A message that was being sent stays in the box.
- **Kept** in `trusted-folders.json` in Mason's data folder. Projects Mason already knows when it first starts with this
  version are trusted. Removing a project from Mason forgets its trust.
- **Nobody to ask** (`mason exec`, a pipe, a schedule for a folder never opened): the run goes on without the parts of
  the project that act by themselves: workflows that run before a check, hooks, MCP servers from the project's files and
  `@` imports. When something was left out it says so: `This folder isn't trusted yet, so its workflows, hooks and
  imports were left out. Open it in mason once, or add --trust.` `mason --trust` and `mason exec --trust` trust the
  folder.
- Folders Mason makes itself in its data folder (a background run's copy) are trusted with their project.

These hold in trusted folders too:

- A workflow that runs before a check is a command like any other. It asks when the access level asks for commands, and
  saved rules answer for it.
- `@path` in a project's `AGENTS.md` or `CLAUDE.md` reads only files inside the project, after links are followed, and
  never a protected file (`.env`, private keys, Git's own files). The line stays as written, with a note why it was not
  read. A personal instructions file may name files in the user's own folders, but no protected ones.
- Every Git call Mason makes for itself runs with the repository's hooks, file monitor and filter programs off, and does
  not enter submodules. Filter names are passed in a way that survives any character in them.
- Starting the project's server for Compare or a preview shows the command and follows the access level, as a command
  does.
- In the macOS and Linux sandbox a command can't write the files that tell Git where to look or what to run:
  `.git/config`, `.git/config.worktree`, `.git/commondir`, `.git/hooks`, and `.git` itself when it is a file.

## 5. An approval belongs to its session

- Only the session that asked shows the question. Return, Escape and the shortcuts answer only a question that is on
  screen in the open session.
- "Always allow" is saved for the project of the session that asked.
- Another session shows no question of its own and says nothing is waiting there. The session list marks the one that
  asks.

## 6. A reply cut off at its length limit

- When the model's server says the reply stopped at its length limit, a tool call that was not complete is not run.
  Complete calls before it are.
- Mason may add missing closing brackets to a call. It never closes an unfinished piece of text, whatever the server
  says: that is half a file.
- The model gets this as the call's result: `The reply reached its length limit in the middle of this call, so nothing
  was run. Send it again in smaller parts: for a long file, write the first part with write_file, then add the rest with
  edit_file.`

## 7. A failure goes back to the model

- A command or workflow over its time limit, a server that is down or answers with an error, a page that moves on while
  it is read, a slow `git`: each is that tool's result, with the output so far, and the run goes on. Only Stop, a limit
  or a problem in Mason itself ends a run.
- The time a question waits for you never counts toward a tool's own limit.
- An empty reply, or one with only thinking, is asked again up to two times: `Your reply was empty. Continue the request
  with a tool call, or answer in plain text.` After that the run pauses with **Continue** and says `The model sent an
  empty reply three times.` It never ends as completed without an answer.
- An error the model's server sends is shown with the server's own words.

## 8. After you say no

- Within a run, a "no" is remembered for that host, for exactly that command, and for exactly that edit (the same tool,
  file and text). A different edit of the same file is a new question.
- Any message from you clears it. So does an answer to a question.

## 9. Shortening a conversation

The size of the model's context decides, on every platform: old tool results are cleared, then the conversation is
summarized, when the prompt reaches 75% of the loaded context. No count of messages or characters does it earlier.

## 10. Blocks that can't be drawn

A chart, diagram, table or other block that can't be read or drawn is shown as its source in a code box, with the muted
line `This block could not be drawn.` under it. The rest of the reply is as usual. Nothing in a reply, saved or
arriving, can close Mason or blank a conversation. Numbers that are not finite, or beyond ±1e15, can't be drawn.

## 11. Calls written as text

- What stands between quotes in a call is never changed. A repair may only touch the space between values.
- The words that mark a call (`<tool_call>` and the like) are a call only when a call follows them: a `{`, or the name
  of a tool Mason offered. An answer that only mentions them is an answer.

## 12. Sanitized export

- The value of a key that names a secret is hidden in every way it can be written: quoted or not, with `:` or `=`, in
  JSON, in JSON inside JSON, as a header, in a connection address, on the line after its name. The key and the rest stay.
- Whole file contents from changes are left out; the paths and line counts stay.

## 13. A file you save while its card is open

Right before an approved edit is written, the file is compared with the one the card was made from. When it differs,
nothing is written, your version stays, and the model gets the current text with `PATH changed while the edit was waiting
for approval, so nothing was written.` Undo never brings back the older text.

## 14. One session, one program

A session is open in one program at a time. `mason` holds a lock on its session; a second `mason` in the same folder
starts a new one instead of sharing an unused session. Naming a session that is open elsewhere says `That session is
open in another mason. Close it there, or start a new one with mason.`

## 15. Rewind and fork cut where the message is

Each request keeps the place where its messages begin. Rewind and fork use it, so mentions, pictures and messages sent
during a run don't move the cut. When a saved session has no such place and it can't be found, the conversation stays as
it is and Mason says so.

## 16. Several helpers asking at once

Questions wait in line, one card at a time, in the order they came. Answering one shows the next. Stop answers all of
them with no.

## 17. Schedules

- A schedule whose project folder is gone shows `Project folder not found` and waits for its next time. It holds up no
  other schedule.
- Each run's time is saved before the run starts, so nothing runs twice.
- Turning off and removing always work.

## 18. A message held while a model loads

It belongs to the session it was sent in, with the text it had. When the model is ready it is sent there, whatever is
open. When loading fails or is cancelled, the text goes back to that session's box.

## 19. What you do while a run works

- Names, comments, marks and notes made during a run are kept when it ends.
- A running session can't be deleted from anywhere: `Stop the run before deleting this session.` Deleting always asks
  first.

## 20. MCP servers

- `.mcp.json` import takes `command`, `args` and `env`. `${NAME}` stays a reference. Other values are kept the way that
  platform keeps headers for MCP servers, and the import says which names it took. Nothing is dropped without a word.
- Commands such as `npx` start on Windows too.
- Mason offers the newest protocol version it knows and goes on with any version it knows that the server answers with.
- A tool that reports an error keeps its server running. The error is the tool's result.
- A server may send any number of replies; only a single reply has a size limit.

## 21. Model servers and downloads

- A server's key goes with every request to it, also the one for its context size.
- A download never deletes what it has. "Too many requests" waits as long as the server says; a dropped connection is
  tried again after 1, 2, 4, 8 and 16 seconds, from where it stopped, and the count starts over when bytes arrive. Then
  it pauses with **Retry**. A full disk pauses it with `The disk is full. Free some space, then retry.`
- After a new llama.cpp build has served a reply, the other builds Mason installed are removed, except one that is
  running or that the user picked in settings. Failing to remove one is not an error.
- llama-server's saved prompts get a limit: an eighth of the computer's memory, at most 8 GB, in steps of 256 MB
  (`--cache-ram`), when the build knows the option and the user's own arguments don't name it. For a model that uses
  system or shared memory, the size Mason suggests leaves that much free when it can. The model comes first: whether a
  size fits is judged without the saved prompts, and the server gets what is left beside the model, at least 256 MB.

## 22. What a terminal shows

- Text from the model or a project is printed with its control characters made visible (`␛[2K`, a lone carriage return as
  `␍`; line breaks and tabs stay), and so are
  the marks that turn text around (U+202A–202E, U+2066–2069). Colours come only from Mason. The apps show the same in
  the question for a command.
- The question for a command shows all of it. If something can't be shown, it says how much is missing. The question for
  an edit does the same: `… 240 more changed lines`.

## 23. Questions about the computer

- When another session is using the computer, dismissing the question (Escape, closing it) leaves that session alone.
- Before each click or key press Mason checks that the app in front is still the one that was allowed.

## 24. Applying a background run

A file is written only when every change in it applies. When one does not, the file stays as it was and is named, with
the true reason: that it changed in the project only when it did. A file the project still has as the run found it, or
doesn't have, is taken over byte for byte, whatever its encoding. Your own Git settings for diffs change nothing.
`apply_patch`: a hunk with no context adds at the end of the file, line endings stay as they are, and two sections for
one file are applied in order. When a later file of a patch can't be written, the model hears which ones were.

## 25. One platform at a time

**Windows**

- Files: one damaged session or project file is left out and named (`1 session could not be read: NAME.json`); every
  other one shows. A session that got too large drops its oldest pictures from the saved file; New session, switching
  and adding a project never depend on saving the old one.
- Commands: output of any size is read, and the first and last 32 KiB are kept. Command Prompt's letters arrive as they
  are.
- Replies: the time limit counts silence, not the whole reply. A badly asked question goes back to the model. Missing
  folders are ordinary failures.
- Chat: a message keeps its line breaks. Long chats are shortened and go on. A chat that can't be read is left out and
  named. At most 8 stop sequences, checked where they are typed.
- Window: closing during a run asks `Stop the run and close Mason?` with `Keep working` and `Stop and close`, and
  closing ends the program. A run starts without a taskbar. Typed text survives a refused name, a retry and a file
  picked for a note. A step of the run does not move the session list or the comment being typed.
- Models: a folder on the network works for downloads. One slow model leaves the rest of Discover in place.
- Terminal: `/bg allow 1 2` answers both.
- Updates: they install for any user name, are offered as a ZIP to a ZIP copy, and are looked for once a day while Mason
  stays open.
- `crash.txt` keeps the last ten crashes with date and version.

**macOS**

- Commands find what the user's own terminal finds: Mason reads PATH from the login shell once.
- A command that leaves a server running ends when the command does, and Stop always works.
- Pictures in a reply load only when the session may use the internet; otherwise the address shows as a link.
- Design export never overwrites: `Name 2.png`.
- Writing to a program that has gone is an ordinary error.
- Another chat never shows the running chat's answer, Stop or question.
- Stopping keeps a helper's edits in the card and in Undo. Esc stops computer use every time.
- Cancelling a load ends "Warming up" at once.

**Linux**

- A message goes to the session it was typed in.
- Background and scheduled runs see their own copy of the project in the sandbox.
- Long lines, long code blocks and rows of dashes are read in steps, never by a pattern that recurses.
- A command that runs again after the sandbox question keeps its folder and time limit.
- "Restart now" comes back. Removing the connected server in Settings is safe. Knobs write numbers with a point,
  whatever the language.

**Releases**

- A release is a draft until every file is in it. No job runs without a time limit. A closed pull request that releases
  nothing never replaces a waiting release. A job that never got a machine is started again by itself, up to five times.
- Windows builds beside macOS and Linux. On a pull request, packaging runs beside the checks.
- The licence notices cover everything a package holds, and every package holds them.

## 26. A saved file that can't be read

This holds on every platform, for everything Mason keeps in its data folder and in a project's `.mason` folder.

- What you entered is never written over when it can't be read: connections and model servers on other computers, MCP
  servers, saved rules, the sites and tools Chat may use, the apps computer use may use, web search, generation settings,
  notes and Settings. The change is refused and the file is named and stays as it is:
  `The saved connections could not be read, so nothing was changed. Repair or remove this file first: PATH`.
- Where such a list is shown, it says so instead of looking empty: `The saved connections could not be read: NAME.json.`
- An "Always" that can't be saved still counts for the message or the session it was given in.
- What Mason only remembers for itself, such as its records of the models, the versions of a design or how Mason looks, is
  put aside as `NAME.damaged.json`, and a new file begins.
- An empty file, or one of only zero bytes as a power cut can leave it, counts as no file. A file that another program has
  open is tried again for a moment.
- Once the file is right again, everything goes on without a restart.
