using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Automation;

namespace Mason.WindowHost;

/// <summary>
/// Mason's accessibility helper (computer-use.md §1, §5): UI Automation for app_find and app_act, and the element under a
/// point or with the focus (its name, and whether it is a password box). It runs as its own process so a hang in another
/// app's UI Automation cannot freeze Mason. Every coordinate is in physical pixels (per-monitor DPI aware). It never
/// moves the mouse or presses keys; Mason's engine sends input itself with SendInput.
/// </summary>
public sealed class Request
{
    public string operation { get; set; } = "";
    public long[] windows { get; set; } = new long[0];
    public string query { get; set; } = "";
    public string id { get; set; } = "";
    public string act { get; set; } = "";
    public string value { get; set; } = "";
    public int x { get; set; }
    public int y { get; set; }
}

public sealed class Control
{
    public string Id { get; set; } = ""; public string Role { get; set; } = ""; public string Name { get; set; } = ""; public string? Value { get; set; }
    public bool Press { get; set; } public bool Set { get; set; } public int? X { get; set; } public int? Y { get; set; } public bool Password { get; set; }
}

internal static class Program
{
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);

    static string Role(AutomationElement.AutomationElementInformation info) => info.ControlType.ProgrammaticName.Replace("ControlType.", "");

    static bool CanPress(AutomationElement el) =>
        el.TryGetCurrentPattern(InvokePattern.Pattern, out _) || el.TryGetCurrentPattern(TogglePattern.Pattern, out _) ||
        el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out _) || el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out _);

    static IEnumerable<KeyValuePair<Control, AutomationElement>> Walk(long[] windows, int limit)
    {
        var queue = new Queue<AutomationElement>();
        foreach (var w in windows)
        {
            try { queue.Enqueue(AutomationElement.FromHandle(new IntPtr(w))); }
            catch (Exception e) when (e is ElementNotAvailableException or ArgumentException) { }
        }
        var walk = TreeWalker.ControlViewWalker;
        for (int seen = 0; queue.Count > 0 && seen < limit; seen++)
        {
            var el = queue.Dequeue(); Control? node = null;
            try
            {
                var info = el.Current;
                string name = info.Name ?? "";
                var rect = info.BoundingRectangle;
                bool shown = !info.IsOffscreen && !rect.IsEmpty && rect.Width > 0 && rect.Height > 0;
                string? value = null; bool settable = false;
                if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp))
                {
                    var pattern = (ValuePattern)vp;
                    settable = info.IsEnabled && !pattern.Current.IsReadOnly && !info.IsPassword;
                    if (!info.IsPassword) { value = pattern.Current.Value ?? ""; if (value.Length > 200) value = value.Substring(0, 200); }
                }
                node = new Control
                {
                    Id = string.Join("-", el.GetRuntimeId()), Role = Role(info), Name = name.Length > 180 ? name.Substring(0, 180) : name, Value = value,
                    Press = info.IsEnabled && CanPress(el), Set = settable, Password = info.IsPassword,
                    X = shown ? (int?)(int)Math.Round(rect.X + rect.Width / 2) : null, Y = shown ? (int?)(int)Math.Round(rect.Y + rect.Height / 2) : null,
                };
                for (var child = walk.GetFirstChild(el); child != null && queue.Count + seen < limit; child = walk.GetNextSibling(child)) queue.Enqueue(child);
            }
            catch (ElementNotAvailableException) { continue; }
            if (node != null) yield return new KeyValuePair<Control, AutomationElement>(node, el);
        }
    }

    static object? Describe(AutomationElement? el)
    {
        if (el == null) return null;
        var info = el.Current;
        return new { Name = info.Name ?? "", Role = Role(info), Password = info.IsPassword, ProcessId = info.ProcessId };
    }

    [MTAThread]
    static int Main()
    {
        try
        {
            try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch (EntryPointNotFoundException) { }
            Console.InputEncoding = new UTF8Encoding(false); Console.OutputEncoding = new UTF8Encoding(false);
            var json = new JavaScriptSerializer { MaxJsonLength = 4000000 };
            var req = json.Deserialize<Request>(Console.In.ReadToEnd());
            switch (req.operation)
            {
                case "point":
                    Console.WriteLine(json.Serialize(Describe(AutomationElement.FromPoint(new System.Windows.Point(req.x, req.y)))));
                    return 0;
                case "focus":
                    Console.WriteLine(json.Serialize(Describe(AutomationElement.FocusedElement)));
                    return 0;
                case "find":
                {
                    var query = (req.query ?? "").Trim();
                    var found = Walk(req.windows, 1200).Select(e => e.Key)
                        .Where(c => c.Name.Length > 0 || c.Press || c.Set)
                        .Where(c => query.Length == 0 || c.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 || c.Role.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            (c.Value != null && c.Value.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0))
                        .Take(200).ToArray();
                    Console.WriteLine(json.Serialize(found));
                    return 0;
                }
                case "act":
                {
                    var entry = Walk(req.windows, 1200).FirstOrDefault(e => e.Key.Id == req.id);
                    if (entry.Value == null) throw new InvalidOperationException("That control is gone. Call app_find again.");
                    var el = entry.Value;
                    if (req.act == "set")
                    {
                        if (el.Current.IsPassword) throw new InvalidOperationException("Didn't type into a password box. Ask the user to type it, then continue.");
                        if (!el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp) || ((ValuePattern)vp).Current.IsReadOnly) throw new InvalidOperationException("This control can't be set.");
                        ((ValuePattern)vp).SetValue(req.value);
                    }
                    else if (req.act == "press")
                    {
                        if (el.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke)) ((InvokePattern)invoke).Invoke();
                        else if (el.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle)) ((TogglePattern)toggle).Toggle();
                        else if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var select)) ((SelectionItemPattern)select).Select();
                        else if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expand))
                        {
                            var p = (ExpandCollapsePattern)expand;
                            if (p.Current.ExpandCollapseState == ExpandCollapseState.Collapsed) p.Expand(); else p.Collapse();
                        }
                        else throw new InvalidOperationException("This control can't be pressed.");
                    }
                    else throw new InvalidOperationException("operation is press or set.");
                    Console.WriteLine(json.Serialize(new { Done = true, Name = entry.Key.Name }));
                    return 0;
                }
                default:
                    throw new InvalidOperationException("Unknown operation.");
            }
        }
        catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
    }
}
