using System.Runtime.InteropServices;
using Mason;

/// <summary>docs/design/review-fixes.md §25: a run starts and goes on without a taskbar, and Mason's button is right again
/// when Explorer is back.</summary>
static class TaskbarChecks
{
    sealed class Button : TaskbarStatus.ITaskbar
    {
        public readonly List<string> Said = []; public Exception? Gone;
        public void State(IntPtr window, int flags) { if (Gone != null) throw Gone; Said.Add("state " + flags); }
        public void Full(IntPtr window) { if (Gone != null) throw Gone; Said.Add("full"); }
    }

    public static void Run(Action<bool, string> check)
    {
        var real = TaskbarStatus.Connect; var window = new IntPtr(1); // no window has this handle: nothing flashes
        try
        {
            // What Windows answers when Explorer isn't running differs by what is missing, and isn't always a COM error.
            Exception[] failures = [new NotImplementedException(), new COMException("no taskbar"), new InvalidCastException(), new UnauthorizedAccessException(), new FileNotFoundException()];
            foreach (var failure in failures)
            {
                TaskbarStatus.Connect = () => throw failure;
                string? threw = null;
                try { TaskbarStatus.Show(window, TaskbarStatus.Kind.Working); TaskbarStatus.Show(window, TaskbarStatus.Kind.NeedsYou); TaskbarStatus.Show(window, TaskbarStatus.Kind.None); }
                catch (Exception e) { threw = e.GetType().Name; }
                check(threw == null, "a run goes on without a taskbar (" + failure.GetType().Name + ")" + (threw == null ? "" : ": threw " + threw));
            }
            TaskbarStatus.Connect = () => null; TaskbarStatus.Show(window, TaskbarStatus.Kind.Working); TaskbarStatus.Show(window, TaskbarStatus.Kind.None);

            var button = new Button(); TaskbarStatus.Connect = () => throw new NotImplementedException();
            TaskbarStatus.Show(window, TaskbarStatus.Kind.Working);
            TaskbarStatus.Connect = () => button; TaskbarStatus.Redraw(window);
            check(button.Said.SequenceEqual(["state 1"]), "Explorer started after the run did: the button shows the run");

            button.Gone = new COMException("the taskbar went away"); TaskbarStatus.Show(window, TaskbarStatus.Kind.NeedsYou);
            var second = new Button(); TaskbarStatus.Connect = () => second; TaskbarStatus.Redraw(window);
            check(second.Said.SequenceEqual(["state 8", "full"]), "Explorer closed while Mason waits for an answer: the new button says so again");
            TaskbarStatus.Show(window, TaskbarStatus.Kind.None); second.Said.Clear(); TaskbarStatus.Redraw(window);
            check(second.Said.Count == 0, "with nothing to show, a new taskbar button is left as it is");
        }
        finally { TaskbarStatus.Connect = real; }
    }
}
