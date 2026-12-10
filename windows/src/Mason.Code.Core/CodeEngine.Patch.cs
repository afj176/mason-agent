using System.Text.Json;

namespace Mason.Code;

public sealed partial class CodeEngine
{
    /// <summary>apply_patch (docs/design/harness-parity.md §6): the Codex patch format, with the same staleness check, review
    /// and undo as edit_file. Every file is checked first; nothing is written unless all of it applies.</summary>
    async Task<CodeToolResult> ApplyPatch(CodeWorkspace scope, CodeSession session, JsonElement a, Func<CodeApproval, Task> review, CancellationToken ct)
    {
        if (session.Mode == "ask" || session.Permission == CodePermission.ReadOnly) throw new UnauthorizedAccessException("Plan doesn't change files. If the request needs changes, call request_access with the reason.");
        CodeProtocol.Allowed(a, [], "input", "patch");
        var input = (a.TryGetProperty("input", out var given) || a.TryGetProperty("patch", out given)) && given.ValueKind == JsonValueKind.String ? given.GetString() : null;
        if (string.IsNullOrWhiteSpace(input)) throw new ArgumentException("apply_patch needs input: the patch from *** Begin Patch to *** End Patch.");
        var ops = CodePatch.Parse(input);
        var planned = new List<(string Path, CodeFile? Before, string? After)>();
        var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var projectTests = session.Turns.LastOrDefault(t => t.Role == "user")?.Acceptance?.ProjectTests.Values;
        string Target(string requested, bool create)
        {
            var path = scope.Relative(create ? scope.ResolveAgentCreate(requested, directory: false) : scope.Resolve(requested));
            if (session.EditScope is { } allowedFiles && !allowedFiles.Contains(path.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException(CodeHelpers.Refusal(allowedFiles));
            if (projectTests is { Count: > 0 } && (path.Equals("mason.workflows.json", StringComparison.OrdinalIgnoreCase) ||
                projectTests.Any(test => test.TestHashes.Keys.Any(p => scope.Relative(scope.Resolve(p)).Equals(path, StringComparison.OrdinalIgnoreCase)))))
                throw new InvalidDataException("This file defines the pinned acceptance check. Apply the fix to its source inputs.");
            return path;
        }
        foreach (var op in ops)
        {
            bool exists = File.Exists(scope.Resolve(op.Path));
            var path = Target(op.Path, !exists);
            if (!touched.Add(path)) throw new InvalidDataException(path + " appears twice in the patch; put all its changes in one *** Update File.");
            var before = exists ? scope.Read(path) : null;
            if (op.Kind == CodePatch.Kind.Add)
            {
                if (before != null) throw new InvalidDataException(path + " already exists. Use *** Update File to change it.");
                if (CodeProtocol.EscapedTwice(path, op.Content)) throw new InvalidDataException(CodeProtocol.EscapedTwiceMessage);
                planned.Add((path, null, op.Content));
                continue;
            }
            if (before == null) throw new FileNotFoundException(path + " does not exist.");
            // Refused only when the file changed on disk since the model last saw it; the current text comes back.
            if (session.Seen.TryGetValue(before.Path, out var seen) && seen != before.Content)
            {
                session.Seen[before.Path] = before.Content;
                throw new CodeStaleEditException(CodeEdits.Stale(before.Path, seen, before.Content));
            }
            if (op.Kind == CodePatch.Kind.Delete) { planned.Add((path, before, null)); continue; }
            var after = op.Hunks.Count == 0 ? before.Content : CodePatch.Apply(before.Content, op.Hunks, path);
            if (CodeProtocol.EscapedTwice(path, string.Join("\n", op.Hunks.SelectMany(h => h.After)))) throw new InvalidDataException(CodeProtocol.EscapedTwiceMessage);
            if (op.MoveTo.Length == 0)
            {
                if (after == before.Content) throw new InvalidDataException("The patch makes no change to " + path + ". Read the file and make the patch against its current text.");
                planned.Add((path, before, after)); continue;
            }
            if (File.Exists(scope.Resolve(op.MoveTo))) throw new InvalidDataException(op.MoveTo + " already exists, so " + path + " was not moved there.");
            var moved = Target(op.MoveTo, true);
            if (!touched.Add(moved)) throw new InvalidDataException(moved + " appears twice in the patch.");
            planned.Add((path, before, null));
            planned.Add((moved, null, after));
        }
        // Sizes and text are checked before the first file is written.
        foreach (var item in planned) if (item.After != null) _ = CodeWorkspace.Bytes(item.After, item.Before?.Bom == true);
        if (session.Permission == CodePermission.ReviewEdits)
        {
            var rows = new System.Text.StringBuilder();
            int shown = 0;
            foreach (var item in planned)
            {
                rows.Append(item.After != null ? item.Before != null ? "Edit " : "Create " : "Delete ").Append(item.Path).Append('\n');
                foreach (var row in CodeProtocol.Diff(item.Before?.Content ?? "", item.After ?? ""))
                {
                    if (row.Kind == ' ' || shown >= 60) continue;
                    rows.Append(row.Kind).Append(' ').Append(row.Text).Append('\n');
                    shown++;
                }
            }
            await review(new("apply_patch", "Apply a patch to " + planned.Count + (planned.Count == 1 ? " file" : " files"), rows.ToString().TrimEnd('\n')) { Subject = planned[0].Path });
        }
        ct.ThrowIfCancellationRequested();
        var turn = session.Turns.Last(t => t.Role == "user");
        var report = new List<string>();
        string? firstWritten = null; bool firstCreated = false;
        foreach (var (path, before, after) in planned)
        {
            var change = session.Changes.FirstOrDefault(c => c.Path.Equals(path, StringComparison.OrdinalIgnoreCase) && !c.Restored);
            if (change == null) { change = new() { Path = path, Before = before?.Content, BeforeBom = before?.Bom == true }; session.Changes.Add(change); }
            else change.Decision = null; // a kept file Mason changes again is undecided again
            if (after == null)
            {
                // Deleted: only the bytes the model saw are removed. The request's snapshots and this change bring it back.
                var full = scope.Resolve(path);
                using (var held = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var bytes = new byte[held.Length]; held.ReadExactly(bytes);
                    if (CodeProtocol.Hash(bytes) != before!.Sha256) throw new CodeStaleEditException(path + " changed while this patch was being reviewed. Nothing more was written.");
                }
                File.Delete(full);
                change.After = ""; change.AfterHash = ""; change.AfterMissing = true;
                session.Seen.Remove(path);
                store.Save(session);
                report.Add("Deleted " + path);
                continue;
            }
            void Journal(CodeFile? original, string written) { CodeRewind.Record(turn, path, original, written); change.After = written; store.Save(session); }
            var edited = before != null ? scope.ApplyEdits(path, before.Sha256, [new CodeReplacement(before.Content, after)], (_, _) => { }, Journal)
                : scope.Create(path, after, () => Journal(null, after));
            change.After = edited.Content; change.AfterHash = edited.Sha256; change.AfterMissing = false;
            session.Seen[edited.Path] = edited.Content;
            firstWritten ??= edited.Path; if (firstWritten == edited.Path) firstCreated = before == null;
            report.Add(CodeEdits.Result(edited.Path, before?.Content, edited.Content, false));
        }
        return new(string.Join("\n", report), "changes", "") { ChangedFile = firstWritten, Created = firstCreated, HelperChanged = planned.Select(p => p.Path).ToArray() };
    }
}
