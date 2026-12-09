using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Mason.Code;

/// <summary>
/// Denial reports (docs/design/sandbox.md §2): the broker already stops at every file open the command makes. A write,
/// delete or create aimed outside the project, its sandbox home and its allowed folders is exactly what the sandbox's
/// token refuses, so the broker notes the path then. When the command fails, Mason asks about that folder instead of
/// guessing from the output. Writes inside the writable areas are noted too (a bounded few), so a project file that was
/// moved in with its own ACL can get the project's grant back. Nothing here allows or blocks anything: the token decides.
/// </summary>
internal sealed partial class CodeRuntimeBroker
{
    const uint WriteIntent = 0x2 | 0x4 | 0x10 | 0x100 | 0x10000 | 0x40000 | 0x80000 | 0x10000000 | 0x40000000;
    const int RefusalLimit = 64, InsideLimit = 256;
    readonly HashSet<string> refusedOutside = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> writesInside = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<(uint, long), string?> rootPaths = [];
    IReadOnlyList<string>? writableAreas;

    /// <summary>Paths outside the writable areas the command tried to write, create or delete.</summary>
    internal IReadOnlyCollection<string> RefusedOutside => refusedOutside;
    /// <summary>Paths inside the writable areas the command wrote (bounded).</summary>
    internal IReadOnlyCollection<string> WritesInside => writesInside;

    void ObserveWrite(Target target, IntPtr context, int function, byte[] attributes, string name, uint access)
    {
        bool create = function == 2;
        bool open = sandbox.Handoff != null ? function == 3 : function == 0 && !target.SectionHook || function == 3 && target.DirectoryRetired;
        if (!create && !open) return;
        bool intent = (access & WriteIntent) != 0;
        if (!intent && create)
        {
            // NtCreateFile's CreateDisposition, the eighth argument: FILE_CREATE, FILE_SUPERSEDE, FILE_OVERWRITE(_IF) make
            // or replace a file even when the access asked for does not say so (CreateDirectory asks only to list).
            var disposition = TryRead(target.Handle, Marshal.ReadIntPtr(context, 152) + 0x40, 4);
            if (disposition != null && BitConverter.ToUInt32(disposition) is 0 or 2 or 4 or 5) intent = true;
        }
        if (!intent) return;
        var path = Resolve(target, attributes, name);
        if (path == null) return;
        writableAreas ??= sandbox.Project.WritableAreas();
        if (writableAreas.Any(area => CodeSandboxProject.Within(area, path))) { if (writesInside.Count < InsideLimit) writesInside.Add(path); }
        else if (refusedOutside.Count < RefusalLimit) refusedOutside.Add(path);
    }

    /// <summary>The DOS path a native open names, or null for devices, pipes and names that cannot be resolved.</summary>
    string? Resolve(Target target, byte[] attributes, string name)
    {
        var root = (IntPtr)BitConverter.ToInt64(attributes, 8);
        string? folder;
        if (root == IntPtr.Zero)
        {
            if (!name.StartsWith(@"\??\", StringComparison.Ordinal)) return null;
            name = name[4..];
            return name.Length >= 3 && char.IsAsciiLetter(name[0]) && name[1] == ':' && name[2] == '\\' ? Normal(name) : null;
        }
        if (!rootPaths.TryGetValue((target.Id, (long)root), out folder))
        {
            folder = null;
            if (DuplicateHandle(target.Handle, root, GetCurrentProcess(), out var duplicate, 0, false, 0))
            {
                using var owned = new SafeFileHandle(duplicate, true);
                var buffer = new StringBuilder(32768);
                uint length = GetFinalPathNameByHandleW(owned, buffer, (uint)buffer.Capacity, 0);
                if (length > 0 && length < buffer.Capacity)
                {
                    var text = buffer.ToString();
                    if (text.StartsWith(@"\\?\", StringComparison.Ordinal) && !text.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) folder = text[4..];
                }
            }
            if (rootPaths.Count < 4096) rootPaths[(target.Id, (long)root)] = folder;
        }
        return folder == null ? null : Normal(Path.Combine(folder, name));
        static string? Normal(string path)
        {
            try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
}
