using System.Runtime.InteropServices;

namespace Mason;

/// <summary>Listens to the messages Windows sends the main window that WinUI has no event for: Explorer made its taskbar
/// (it was closed, or started after Mason).</summary>
public sealed class WindowMessages
{
    delegate IntPtr Procedure(IntPtr window, uint message, IntPtr w, IntPtr l, UIntPtr id, UIntPtr data);
    readonly Procedure procedure; // kept here, because Windows calls it for as long as the window lives
    readonly uint taskbarCreated = RegisterWindowMessage("TaskbarCreated"), buttonCreated = RegisterWindowMessage("TaskbarButtonCreated");

    public WindowMessages(IntPtr window)
    {
        procedure = Read;
        SetWindowSubclass(window, procedure, 1, 0);
    }

    IntPtr Read(IntPtr window, uint message, IntPtr w, IntPtr l, UIntPtr id, UIntPtr data)
    {
        if (message != 0 && (message == taskbarCreated || message == buttonCreated)) TaskbarStatus.Redraw(window);
        return DefSubclassProc(window, message, w, l);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string name);
    [DllImport("comctl32.dll")] static extern bool SetWindowSubclass(IntPtr window, Procedure procedure, UIntPtr id, UIntPtr data);
    [DllImport("comctl32.dll")] static extern IntPtr DefSubclassProc(IntPtr window, uint message, IntPtr w, IntPtr l);
}
