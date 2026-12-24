using System.Text;

namespace Mason.Code;

/// <summary>The saved sessions of <c>mason</c> in a terminal. A session is open in one program at a time
/// (docs/design/review-fixes.md §14): a store has a single writer, so a second mason in the same project gets a store of
/// its own, and with it a session of its own.</summary>
public static class CodeTerminalStores
{
    /// <summary>What mason says when another program has the session that was named.</summary>
    public const string Elsewhere = "That session is open in another mason. Close it there, or start a new one with mason.";
    /// <summary>Beside --resume, when newer sessions than the one it opened are in use: their titles, newest first.</summary>
    public static string? Skipped(IReadOnlyList<string> titles) => titles.Count switch
    {
        0 => null,
        1 => "“" + titles[0] + "” is open in another mason. This is the newest session that is free.",
        _ => titles.Count + " newer sessions are open in another mason. This is the newest one that is free.",
    };

    const int Slots = 8;
    static string Root(string host, string workspace, int slot)
    {
        string name = CodeProtocol.Hash(Encoding.UTF8.GetBytes(workspace.ToLowerInvariant()))[..16];
        return Path.Combine(host, "cli", slot == 1 ? name : name + "." + slot);
    }
    /// <summary>Another program has the file open for itself.</summary>
    static bool InUse(IOException error) => (error.HResult & 0xFFFF) is 32 or 33;

    /// <summary>The project's first store that no other mason has open.</summary>
    public static CodeStore Open(string host, string workspace)
    {
        for (int slot = 1; ; slot++)
        {
            try { return new CodeStore(Root(host, workspace, slot), host, lazy: true); }
            catch (IOException error) when (slot < Slots && InUse(error)) { }
        }
    }

    public sealed record Resumed(CodeStore Store, CodeSession Session, string? Note);
    /// <summary>The session <c>mason --resume</c> goes on with, and the store it is in: the newest one with a request that
    /// no other mason has open, or the one whose id starts with <paramref name="wanted"/>.</summary>
    public static Resumed Resume(string host, string workspace, string wanted)
    {
        wanted = wanted.Replace("-", "");
        var rows = new List<(string Root, CodeSessionSummary Row)>(); var unreadable = new SortedDictionary<string, IReadOnlyList<string>>();
        for (int slot = 1; slot <= Slots; slot++)
        {
            var root = Root(host, workspace, slot);
            if (Directory.Exists(root))
                rows.AddRange(Rows(root, host, unreadable).Where(r => r.Workspace.Equals(workspace, StringComparison.OrdinalIgnoreCase) &&
                    (wanted.Length == 0 ? r.Talked : r.Id.ToString("N").StartsWith(wanted, StringComparison.OrdinalIgnoreCase))).Select(r => (root, r)));
        }
        var skipped = new List<string>();
        foreach (var (root, row) in rows.OrderByDescending(r => r.Row.Updated))
        {
            CodeStore store;
            try { store = new CodeStore(root, host, lazy: true); }
            catch (IOException error) when (InUse(error)) { skipped.Add(row.Title); continue; }
            if (store.Find(row.Id) is { } session) return new(store, session, wanted.Length == 0 ? Skipped(skipped) : null);
            unreadable[root] = store.Unreadable;
            store.Dispose();
        }
        throw new ArgumentException(skipped.Count > 0 ? Elsewhere : string.Join("\n", unreadable.Values.SelectMany(lines => lines).Prepend("No saved session to resume in this folder.")));
    }
    /// <summary>The sessions of a store, which may be open elsewhere: from its index, or from the store itself when the
    /// index can't be used.</summary>
    static IReadOnlyList<CodeSessionSummary> Rows(string root, string host, IDictionary<string, IReadOnlyList<string>> unreadable)
    {
        if (CodeStore.ReadIndex(root) is { } rows) return rows;
        try { using var store = new CodeStore(root, host, lazy: true); unreadable[root] = store.Unreadable; return store.Summaries; }
        catch (IOException error) when (InUse(error)) { return CodeStore.ReadIndex(root, whole: false) ?? []; }
    }

    /// <summary>A session as /resume lists it, and the store it is in. <paramref name="Open"/>: another mason has it open.</summary>
    public sealed record Listed(CodeSessionSummary Row, string Root, bool Open);

    /// <summary>What /resume lists and finds by its number, newest first: the sessions of <paramref name="own"/>, and those
    /// that other masons saved for the project. <paramref name="unreadable"/>: what to say about files that can't be read.</summary>
    public static IReadOnlyList<Listed> List(CodeStore own, string host, string workspace, Guid current, out IReadOnlyList<string> unreadable)
    {
        var rows = own.Numbered(workspace, current).Select(row => new Listed(row, own.Root, false)).ToList();
        var said = new SortedDictionary<string, IReadOnlyList<string>> { [own.Root] = own.Unreadable }; var tasks = new LocalTasks(host);
        for (int slot = 1; slot <= Slots; slot++)
        {
            var root = Path.GetFullPath(Root(host, workspace, slot));
            if (root.Equals(own.Root, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(root)) continue;
            bool open = IsOpen(root);
            // A background run's session is in every store, and deleting it in one is meant for all of them.
            rows.AddRange(Rows(root, host, said).Where(r => r.Talked && r.ListedUnder.Equals(workspace, StringComparison.OrdinalIgnoreCase) &&
                !(r.BackgroundTask is { } task && tasks.IsSessionDeleted(task)))
                // A run that was going when that mason was closed is not going any more.
                .Select(r => new Listed(!open && r.BackgroundTask == null && r.Running ? r with { State = "Interrupted" } : r, root, open)));
        }
        unreadable = said.Values.SelectMany(lines => lines).ToArray();
        // Of a run's session that went on in one of them, that is the newest.
        return rows.OrderByDescending(r => r.Row.Updated).DistinctBy(r => r.Row.Id).Take(20).ToArray();
    }
    static bool IsOpen(string root)
    {
        try { using var held = new FileStream(Path.Combine(root, "code-sessions", "writer.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None); return false; }
        catch (IOException error) { return InUse(error); }
        catch (UnauthorizedAccessException) { return false; }
    }
    /// <summary>Opens the store of a session that <see cref="List"/> named, for this mason alone.</summary>
    public static CodeStore Take(string root, string host)
    {
        try { return new CodeStore(root, host, lazy: true); }
        catch (IOException error) when (InUse(error)) { throw new ArgumentException(Elsewhere); }
    }

    /// <summary>The store of a journal folder named with --profile. <paramref name="resume"/>: to go on with one of its
    /// sessions.</summary>
    public static CodeStore Journal(string folder, string host, bool resume)
    {
        try { return new CodeStore(folder, host, lazy: true); }
        catch (IOException error) when (InUse(error)) { throw new InvalidOperationException(resume ? Elsewhere : "Another mason is using that journal folder. Give another one with --profile."); }
    }
}
