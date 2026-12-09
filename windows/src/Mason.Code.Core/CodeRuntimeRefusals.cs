using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Mason.Code;

/// <summary>
/// Denial reports (docs/design/sandbox.md §2): the broker already stops at every file open the command makes. A write,
/// delete or create aimed outside the project, its sandbox home and its allowed folders is exactly what the sandbox's
/// token refuses, so the broker notes the path then. When the command fails, Mason asks about that folder instead of
/// guessing from the output. Writes inside the writable areas are noted too (a bounded few), so a project file that was
/// moved in with its own ACL can get the project's grant back. Apart from deletes outside (RefuseOutsideDelete), nothing
/// here allows or blocks anything: the token decides.
/// </summary>
internal sealed partial class CodeRuntimeBroker
{
    const uint WriteIntent = 0x2 | 0x4 | 0x10 | 0x100 | 0x10000 | 0x40000 | 0x80000 | 0x10000000 | 0x40000000;
    const int RefusalLimit = 64, InsideLimit = 256;
    readonly HashSet<string> refusedOutside = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Checks only: turns the broker's delete refusal off, so a check can prove the token's boundary alone.</summary>
    internal static bool KernelOnlyForChecks;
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

    // DELETE, FILE_DELETE_CHILD, MAXIMUM_ALLOWED and GENERIC_ALL can each yield a handle that deletes or renames away.
    const uint DeleteAccess = 0x10000 | 0x40 | 0x02000000 | 0x10000000;
    const uint DeleteOnClose = 0x1000;

    bool FileOpen(Target target, int function) => function == 2 || (sandbox.Handoff != null ? function == 3 : function == 0 && !target.SectionHook || function == 3 && target.DirectoryRetired);

    /// <summary>Whether a file open asks for a handle that can delete or rename (the access in RDX, or FILE_DELETE_ON_CLOSE).</summary>
    bool DeleteIntent(Target target, IntPtr context, int function, uint access)
    {
        if (!FileOpen(target, function)) return false;
        if ((access & DeleteAccess) != 0) return true;
        // NtCreateFile's CreateOptions is the ninth argument, NtOpenFile's OpenOptions the sixth. Unreadable counts as asking.
        var options = TryRead(target.Handle, Marshal.ReadIntPtr(context, 152) + (function == 2 ? 0x48 : 0x30), 4);
        return options == null || (BitConverter.ToUInt32(options) & DeleteOnClose) != 0;
    }

    /// <summary>
    /// docs/design/sandbox.md §1: a command never deletes or renames anything outside the project, its sandbox home and its
    /// allowed folders. The write-restricted token covers writes only: DELETE and the parent's FILE_DELETE_CHILD are not write
    /// rights, so this refusal is the boundary for deletes (Windows PowerShell 5.1's fully restricted token adds the kernel's). Every
    /// rename needs a DELETE handle on its source too, so refusing such opens outside the writable areas stops both. Names
    /// that cannot be resolved to a path (other than devices and pipes) are refused as outside.
    /// </summary>
    bool RefuseOutsideDelete(Target target, IntPtr context, int function, byte[] attributes, string name, uint access)
    {
        if (KernelOnlyForChecks || !DeleteIntent(target, context, function, access)) return false;
        var path = Resolve(target, attributes, name);
        if (path == null)
        {
            if ((IntPtr)BitConverter.ToInt64(attributes, 8) == IntPtr.Zero && !FileSystemName(name)) return false;
        }
        else
        {
            writableAreas ??= sandbox.Project.WritableAreas();
            if (writableAreas.Any(area => CodeSandboxProject.Within(area, path))) return false;
        }
        if (refusedOutside.Count < RefusalLimit) refusedOutside.Add(path ?? name);
        return true;
        static bool FileSystemName(string name) =>
            name.StartsWith(@"\??\", StringComparison.Ordinal) && name.Length >= 6 && char.IsAsciiLetter(name[4]) && name[5] == ':'
            || name.StartsWith(@"\??\UNC\", StringComparison.OrdinalIgnoreCase) || name.StartsWith(@"\??\Volume{", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(@"\??\GLOBALROOT\", StringComparison.OrdinalIgnoreCase) || name.StartsWith(@"\GLOBAL??\", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase) || name.StartsWith(@"\Device\Mup", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(@"\Device\LanmanRedirector", StringComparison.OrdinalIgnoreCase);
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
