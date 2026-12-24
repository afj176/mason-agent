using System.Runtime.InteropServices;

namespace Mason.Code;

/// <summary>The place for the one dialog that can be open (docs/design/review-fixes.md §25). WinUI refuses a second one, and
/// that refusal ends the program when it leaves a click. So every dialog is shown through here.</summary>
public sealed class CodeDialogPlace
{
    public bool Taken { get; private set; }

    /// <summary>Shows a dialog. Null when one is open already, also one that this place doesn't know of: nobody was asked.</summary>
    public async Task<T?> Show<T>(Func<Task<T>> show) where T : struct
    {
        if (Taken) return null;
        Taken = true;
        try { return await show(); }
        catch (Exception e) when (e is COMException or InvalidOperationException) { return null; }
        finally { Taken = false; }
    }
}
