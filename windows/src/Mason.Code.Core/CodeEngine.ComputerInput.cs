using System.Diagnostics;

namespace Mason.Code;

/// <summary>Keys, text and clicks reach whatever is in front at that moment, and the checks before them can take a while:
/// asking Windows which control has the focus may need seconds. So input goes out in small pieces, and right before each
/// one Mason looks whether it is still its turn and the app in front is still the one the action was checked for
/// (docs/design/review-fixes.md §23).</summary>
public sealed partial class CodeEngine
{
    /// <summary>Input of one action to the app it was checked for. <paramref name="settings"/> is the folder of the computer's lock.</summary>
    sealed class ComputerInput(ICodeComputerHost host, string settings, Guid session, CodeComputer.State state, CodeComputerTarget app, CancellationToken ct)
    {
        /// <summary>Right before a piece of input: <paramref name="now"/> is the app it would reach.</summary>
        void Still(CodeComputerTarget wanted, CodeComputerTarget? now, string soFar = "")
        {
            ct.ThrowIfCancellationRequested();
            if (!CodeComputerLock.Holds(settings, session)) { state.Locked = false; throw new StepFailure(CodeComputerText.Busy); }
            if (now?.Id != wanted.Id) throw new StepFailure(CodeComputerText.InFrontInstead(wanted.Name, now?.Name) + soFar);
        }

        void Send(IReadOnlyList<CodeComputerInput.Segment> input)
        {
            if (!host.Send(input, ct)) throw new StepFailure(CodeComputerText.Elevated(app.Name));
        }

        public async Task Type(string text)
        {
            text = text.Replace("\r", "");
            int typed = 0; bool nextField = false;
            foreach (var piece in CodeComputerInput.Pieces(text))
            {
                string soFar = CodeComputerText.StoppedAfter(typed, text.Length, "characters");
                // A Tab went to the next field, which can be a password box.
                if (nextField && await host.FocusedElement(ct) is { Password: true }) throw new StepFailure(CodeComputerText.Password + soFar);
                Still(app, host.FocusedApp(), soFar);
                Send(CodeComputerInput.Type(piece));
                typed += piece.Length; nextField = piece[^1] == '\t';
            }
        }

        public void Press(ushort[] keys, int repeat)
        {
            for (int pressed = 0; pressed < repeat; pressed++)
            {
                Still(app, host.FocusedApp(), CodeComputerText.StoppedAfter(pressed, repeat, "presses"));
                Send(CodeComputerInput.Chord(keys, 1));
            }
        }

        /// <summary>Keeps keys down for a time, and lets them go as soon as another app is in front.</summary>
        public async Task Hold(ushort[] keys, TimeSpan duration)
        {
            Still(app, host.FocusedApp());
            try
            {
                Send([new(CodeComputerInput.Hold(keys, false))]);
                var held = Stopwatch.StartNew();
                while (duration - held.Elapsed is var left && left > TimeSpan.Zero)
                {
                    await Task.Delay(left < TimeSpan.FromMilliseconds(100) ? left : TimeSpan.FromMilliseconds(100), ct);
                    Still(app, host.FocusedApp());
                }
            }
            finally { host.Send([new(CodeComputerInput.Hold(keys, true))], CancellationToken.None); }
        }

        /// <summary>A click, a scroll, a move or a mouse button at a point of the screen.</summary>
        public void Point(int x, int y, IReadOnlyList<CodeComputerInput.Segment> input)
        {
            Still(app, host.AppAt(x, y));
            Send(input);
        }

        /// <summary>A drag. <paramref name="landing"/> is the app where it is let go, or null when there is none.</summary>
        public void Drag((int X, int Y) from, (int X, int Y) to, CodeComputerTarget? landing, IReadOnlyList<CodeComputerInput.Segment> input)
        {
            Still(app, host.AppAt(from.X, from.Y));
            if (landing != null) Still(landing, host.AppAt(to.X, to.Y));
            bool done = false;
            try { Send(input); done = true; }
            // Esc in the middle of a drag must not leave the button held down.
            finally { if (!done) host.Send(CodeComputerInput.Button(null, null, false, host.Screen()), CancellationToken.None); }
        }
    }
}
