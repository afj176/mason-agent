using System.Runtime.InteropServices;

namespace Mason.Code;

/// <summary>
/// docs/design/sandbox.md §2: a file or folder a command creates inside its writable areas takes the folder's grants.
/// A program may pass its own access list when it creates one. Python 3.13+ does this for os.mkdir(mode=0o700): a
/// protected list for the owner, SYSTEM and Administrators only. The command's write SID and app container are then not
/// on it, so the command cannot write inside the folder it just made (pytest's tmp_path, pytest-cache-files-*).
/// For a create inside the writable areas whose descriptor carries an access list, the broker drops that descriptor before
/// the call, so the new object inherits the folder's list, as it would without one. Inside the writable areas that list
/// already grants the command everything it has there, so nothing new is allowed. Outside them, and for opens, nothing changes.
/// </summary>
internal sealed partial class CodeRuntimeBroker
{
    static int inheritedCreates;
    /// <summary>Checks: creates whose own access list the broker dropped so the new object inherits.</summary>
    internal static int InheritedCreates => Volatile.Read(ref inheritedCreates);

    /// <summary>The prefilter's cheap test: an NtCreateFile that brings its own security descriptor.</summary>
    static bool BringsDescriptor(int function, byte[] attributes) => function == 2 && BitConverter.ToInt64(attributes, 32) != 0;

    /// <summary>Drops the caller's descriptor from an NtCreateFile inside the writable areas when it sets an access list.</summary>
    void InheritInsideWritable(Target target, IntPtr context, int function, byte[] attributes, string name)
    {
        if (!BringsDescriptor(function, attributes)) return;
        // CreateDisposition, the eighth argument: only a call that can create applies the descriptor.
        var disposition = TryRead(target.Handle, Marshal.ReadIntPtr(context, 152) + 0x40, 4);
        if (disposition == null || BitConverter.ToUInt32(disposition) is not (0 or 2 or 3 or 5)) return;
        // SECURITY_DESCRIPTOR: Revision, Sbz1, then Control; SE_DACL_PRESENT is 0x4. An owner or label alone is kept.
        var header = TryRead(target.Handle, (IntPtr)BitConverter.ToInt64(attributes, 32), 4);
        if (header == null || header[0] != 1 || (BitConverter.ToUInt16(header, 2) & 0x4) == 0) return;
        var path = Resolve(target, attributes, name);
        if (path == null) return;
        writableAreas ??= sandbox.Project.WritableAreas();
        if (!writableAreas.Any(area => CodeSandboxProject.Within(area, path))) return;
        SafeWrite(target, Marshal.ReadIntPtr(context, 184) + 32, new byte[8]);
        Interlocked.Increment(ref inheritedCreates);
    }
}
