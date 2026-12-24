using System.Runtime.InteropServices;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §25: a clipboard that another program holds never ends the app.</summary>
static class CopyingChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        int tries = 0; var waited = TimeSpan.Zero; Task Wait(TimeSpan time) { waited += time; return Task.CompletedTask; }
        // What Windows answers while another program has the clipboard open.
        static Exception Taken() => new COMException("OpenClipboard failed", unchecked((int)0x800401D0));
        check(await CodeCopying.Put(() => { if (++tries < 3) throw Taken(); }, Wait) && tries == 3, "a clipboard that is busy for a moment is tried again: " + tries + " tries");
        tries = 0; waited = TimeSpan.Zero; bool copied = await CodeCopying.Put(() => { tries++; throw Taken(); }, Wait);
        check(!copied && tries > 1 && waited > TimeSpan.Zero && waited <= TimeSpan.FromSeconds(1), $"one that stays busy is given up within a second, and that is said: {tries} tries in {waited.TotalMilliseconds} ms");
        tries = 0; check(await CodeCopying.Put(() => tries++) && tries == 1, "a free one is used once");
        bool passed = false; try { await CodeCopying.Put(() => throw new InvalidDataException(), Wait); } catch (InvalidDataException) { passed = true; }
        check(passed, "another failure isn't taken for a busy clipboard");
    }
}
