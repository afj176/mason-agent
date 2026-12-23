using System.Text.Json;

namespace Mason.Code;

public sealed partial class CodeEngine
{
    /// <summary>apply_patch (docs/design/harness-parity.md §6): the Codex patch format, with the same staleness check, review
    /// and undo as edit_file. Every file is checked first; nothing is written unless all of it applies.</summary>
    async Task<CodeToolResult> ApplyPatch(CodeWorkspace scope, CodeSession session, JsonElement a, Func<CodeApproval, Task> review, Action<string> refuse, CancellationToken ct)
    {
        if (session.Mode == "ask" || session.Permission == CodePermission.ReadOnly) throw new UnauthorizedAccessException("Plan doesn't change files. If the request needs changes, call request_access with the reason.");
        CodeProtocol.Allowed(a, [], "input", "patch");
        var input = (a.TryGetProperty("input", out var given) || a.TryGetProperty("patch", out given)) && given.ValueKind == JsonValueKind.String ? given.GetString() : null;
        if (string.IsNullOrWhiteSpace(input)) throw new ArgumentException("apply_patch needs input: the patch from *** Begin Patch to *** End Patch.");
        var ops = CodePatch.Parse(input);
        // Each section works on what the ones before it left (docs/design/review-fixes.md §24), so a file may have several.
        var files = new List<PatchedFile>();
        PatchedFile Open(string requested)
        {
            var full = scope.Resolve(requested);
            if (files.FirstOrDefault(f => f.Full.Equals(full, StringComparison.OrdinalIgnoreCase)) is { } open) return open;
            bool exists = File.Exists(full);
            var path = scope.Relative(exists ? full : scope.ResolveAgentCreate(requested, directory: false));
            if (session.EditScope is { } allowedFiles && !allowedFiles.Contains(path.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException(CodeHelpers.Refusal(allowedFiles));
            refuse(path);
            files.Add(new(full, path, exists ? scope.Read(path) : null));
            return files[^1];
        }
        foreach (var op in ops)
        {
            var file = Open(op.Path); var path = file.Path;
            if (op.Kind == CodePatch.Kind.Add)
            {
                if (file.Now != null) throw new InvalidDataException(path + " already exists. Use *** Update File to change it.");
                if (CodeProtocol.EscapedTwice(path, op.Content)) throw new InvalidDataException(CodeProtocol.EscapedTwiceMessage);
                file.Now = op.Content;
                continue;
            }
            if (file.Now is not { } text) throw new FileNotFoundException(path + " does not exist.");
            // Refused only when the file changed on disk since the model last saw it; the current text comes back.
            if (file.Before is { } before && session.Seen.TryGetValue(before.Path, out var seen) && seen != before.Content)
            {
                session.Seen[before.Path] = before.Content;
                throw new CodeStaleEditException(CodeEdits.Stale(before.Path, seen, before.Content));
            }
            if (op.Kind == CodePatch.Kind.Delete) { file.Now = null; continue; }
            var after = op.Hunks.Count == 0 ? text : CodePatch.Apply(text, op.Hunks, path);
            if (CodeProtocol.EscapedTwice(path, string.Join("\n", op.Hunks.SelectMany(h => h.After)))) throw new InvalidDataException(CodeProtocol.EscapedTwiceMessage);
            if (op.MoveTo.Length == 0)
            {
                if (after == text) throw new InvalidDataException("The patch makes no change to " + path + ". Read the file and make the patch against its current text.");
                file.Now = after; continue;
            }
            var moved = Open(op.MoveTo);
            if (moved.Now != null) throw new InvalidDataException(op.MoveTo + " already exists, so " + path + " was not moved there.");
            file.Now = null; moved.Now = after;
        }
        var planned = files.Where(f => f.Now != f.Before?.Content).Select(f => (f.Path, f.Before, After: f.Now)).ToList();
        if (planned.Count == 0) throw new InvalidDataException("The patch changes nothing.");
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
            await review(new("apply_patch", "Apply a patch to " + planned.Count + (planned.Count == 1 ? " file" : " files"), rows.ToString().TrimEnd('\n')) { Subject = planned[0].Path, Files = planned.Select(p => p.Path).ToArray(), Exact = CodeContext.Hash(input.Trim()) });
            CodeEdits.StillAsShown(scope, session, planned.Select(p => (p.Path, p.Before)));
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
                    if (CodeProtocol.Hash(bytes) != before!.Sha256) throw new CodeStaleEditException(CodeEdits.ChangedWhileWaiting(path, null, null));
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
            if (CodeDesign.InDesign(edited.Path)) { DesignWritten(session, scope, edited.Path, edited.Content); CodeDesign.Raise(scope.Root, [CodeDesign.Normalize(edited.Path)]); }
            session.Seen[edited.Path] = edited.Content;
            firstWritten ??= edited.Path; if (firstWritten == edited.Path) firstCreated = before == null;
            report.Add(CodeEdits.Result(edited.Path, before?.Content, edited.Content, false));
        }
        return new(string.Join("\n", report), "changes", "") { ChangedFile = firstWritten, Created = firstCreated, HelperChanged = planned.Select(p => p.Path).ToArray() };
    }

    /// <summary>A file a patch touches: as it is on disk, and as the sections so far leave it (null: no such file).</summary>
    sealed class PatchedFile(string full, string path, CodeFile? before)
    {
        public string Full => full;
        public string Path => path;
        public CodeFile? Before => before;
        public string? Now { get; set; } = before?.Content;
    }
}
