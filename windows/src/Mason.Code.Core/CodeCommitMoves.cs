using System.Text;

namespace Mason.Code;

public sealed partial record CodeCommitStart
{
    /// <summary>With the new names of files that the run moved (docs/design/review-fixes.md §3). A file the request made that has more than half
    /// of the lines of one it removed holds what was uncommitted in that one: it stays out as well, until a commit of the run's own takes
    /// it in. <paramref name="began"/> is the snapshot the request began with.</summary>
    internal CodeCommitStart Moved(string settingsRoot, CodeSession session, CodeTurn request, Guid? began, CodeUserSaves? saves,
        IReadOnlyDictionary<string, (string? From, string? To)> commands, IReadOnlySet<string> commandLast)
    {
        if (Others is not { Count: > 0 }) return this;
        var others = Copy(Others); var parts = Parts(session, request); var views = new Dictionary<Guid, SnapshotView?>();
        try
        {
            var files = Files(settingsRoot, session, request, commands, commandLast);
            // Each line of the versions that somebody else left, with the versions that have it.
            var versions = new List<(string Path, int Lines)>(); var had = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            foreach (var path in files.Where(f => f.Hash == null && others.ContainsKey(f.Path)).Select(f => f.Path))
                foreach (var lines in Versions(path).Select(Lines).Where(lines => lines.Count > 0))
                {
                    foreach (var line in lines) if (had.TryGetValue(line, out var known)) known.Add(versions.Count); else had[line] = [versions.Count];
                    versions.Add((path, lines.Count));
                }
            if (versions.Count == 0) return this;
            foreach (var file in files.Where(f => f.Hash != null && !others.ContainsKey(f.Path) && Made(f.Path)))
            {
                var same = new int[versions.Count];
                foreach (var line in Lines(Read(file.Content))) if (had.TryGetValue(line, out var known)) foreach (int version in known) same[version]++;
                int most = Enumerable.Range(0, same.Length).MaxBy(i => (double)same[i] / versions[i].Lines);
                if (same[most] * 2 > versions[most].Lines) others[file.Path] = others[versions[most].Path];
            }
            return this with { Others = others };
        }
        // Without what Mason kept of them the files can't be compared, and the list stays as it is.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return this; }

        // As the user saved it while the run worked, and as the request found it.
        IEnumerable<byte[]?> Versions(string path)
        {
            if (saves?.All.FirstOrDefault(s => Same(s.Path, path)) is { Bytes: { } saved }) yield return saved;
            foreach (var part in Enumerable.Reverse(parts))
            {
                var found = View(part == request ? began : part.SnapshotBefore)?.Find(path) is { Missing: false } file ? Read(() => CodeSnapshots.Content(settingsRoot, session.Workspace, file.Hash))
                    : part.Edits.Find(e => Same(e.Path, path)) is { Before: { } text } edit ? CodeWorkspace.TextBytes(text, edit.Bom) : null;
                if (found == null) continue;
                yield return found;
                yield break;
            }
        }
        // What a command did before a pause is only in the snapshots around that part.
        bool Made(string path) => commands.TryGetValue(path, out var by) && by.From == null || parts.Any(part => part.Edits.Any(e => e.Before == null && Same(e.Path, path)) ||
            part != request && View(part.SnapshotBefore) is { } before && before.Find(path) is not { Missing: false } && View(part.SnapshotAfter)?.Find(path) is { Missing: false, Base: null, BaseLost: false });
        SnapshotView? View(Guid? id) => id is not { } at ? null : views.TryGetValue(at, out var known) ? known
            : views[at] = CodeSnapshots.Read(settingsRoot, session.Workspace, at) is { } snapshot ? new(snapshot) : null;
        static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
        static byte[]? Read(Func<byte[]> content)
        {
            try { return content(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
        }
    }

    /// <summary>The lines of a file, each once, whatever its encoding and line endings. What is no text counts as one line.</summary>
    static HashSet<string> Lines(byte[]? content)
    {
        if (content == null) return [];
        var text = Encoding.Latin1.GetString(content.AsSpan(content is [0xEF, 0xBB, 0xBF, ..] ? 3 : 0));
        return text.Contains('\0') ? [text] : text.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length > 0).ToHashSet(StringComparer.Ordinal);
    }
}
