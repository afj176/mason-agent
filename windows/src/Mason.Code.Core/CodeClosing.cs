using System.Diagnostics;

namespace Mason.Code;

/// <summary>Closing Mason (docs/design/review-fixes.md §25). Work that is going on is asked about first. Then all of it is
/// stopped, gets the time to save what it has, and the window goes, also when something did not stop in that time. Windows
/// shutting down, or Setup closing Mason, doesn't wait for an answer.</summary>
/// <param name="working">Whether a run or an answer is going on.</param>
/// <param name="ask">Asks whether to stop it and close.</param>
/// <param name="stop">Tells everything to stop.</param>
/// <param name="stopped">Whether it has stopped and saved.</param>
/// <param name="release">Lets go of the rest: downloads, model servers, other windows.</param>
/// <param name="close">Closes the window.</param>
public sealed class CodeClosing(Func<bool> working, Func<Task<bool>> ask, Action stop, Func<bool> stopped, Func<Task> release, Action close)
{
    /// <summary>How long stopping may take; a command that is ended or a file that is written needs a moment.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    bool asking;
    Task? ending;

    /// <summary>Mason is closing, so nothing new starts.</summary>
    public bool Begun { get; private set; }

    public async Task Request(bool quiet = false, TimeSpan? patience = null)
    {
        // Windows ends the program as soon as a quiet request returns, so that one waits for a closing that goes on already.
        if (Begun) { if (quiet && ending != null) await ending; return; }
        if (asking && !quiet) return;
        if (!quiet && working())
        {
            asking = true;
            try { if (!await ask()) return; }
            finally { asking = false; }
            if (Begun) return; // Windows shut down while the question was there
        }
        Begun = true;
        await (ending = End(patience ?? Patience));
    }

    async Task End(TimeSpan most)
    {
        var clock = Stopwatch.StartNew();
        // Whatever fails here fails for a window that is going anyway; it must not keep it open.
        try { stop(); } catch (Exception) { }
        while (!stopped() && clock.Elapsed < most) await Task.Delay(20);
        try { var rest = release(); if (await Task.WhenAny(rest, Task.Delay(most)) == rest) await rest; } catch (Exception) { }
        close();
    }
}
