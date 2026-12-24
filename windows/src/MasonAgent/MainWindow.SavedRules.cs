using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Mason;

/// <summary>A project's saved rules (docs/design/review-fixes.md §1): the row in Harness settings that adds one, and
/// "Always allow…" on a question.</summary>
public sealed partial class MainWindow
{
    static TextBox RuleText(string text = "") => new() { Text = text, FontFamily = new FontFamily("Cascadia Mono, Consolas"), Padding = new Thickness(10, 6, 6, 5), IsSpellCheckEnabled = false, VerticalAlignment = VerticalAlignment.Center };

    /// <summary>One row: what the rule does, what it is for, its text and Add rule, all 32 px high. In a narrow page the
    /// text and its button go under the two choices. What is wrong with a rule shows on the line below.</summary>
    static FrameworkElement AddRuleRow(string project, Action<CodeApprovalRule> add)
    {
        var answer = new Segmented("What the rule does", new (string Label, string? Glyph)[] { ("Always allow", null), ("Always deny", null) });
        var kind = new Segmented("What the rule is for", new (string Label, string? Glyph)[] { ("Commands", null), ("Edits", null) });
        answer.Fit(32); kind.Fit(32);
        var text = RuleText(); AutomationProperties.SetName(text, "The start of a command");
        text.PlaceholderText = "git push";
        var problem = Muted("", 12); problem.TextWrapping = TextWrapping.Wrap; problem.Visibility = Visibility.Collapsed;
        problem.Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"];
        AutomationProperties.SetLiveSetting(problem, AutomationLiveSetting.Polite);
        void Problem(string? words) { problem.Text = words ?? ""; problem.Visibility = words == null ? Visibility.Collapsed : Visibility.Visible; }
        void Add()
        {
            var (rule, wrong) = CodeApprovalRules.Make(kind.Selected == 1 ? CodeEditRules.Tool : "run_command", answer.Selected == 0, text.Text, project);
            if (rule != null) try { add(rule); text.Text = ""; } catch (Exception e) { wrong = e.Message; }
            Problem(wrong);
        }
        var save = Button("Add rule", (_, _) => Add()); save.Height = 32;
        text.TextChanged += (_, _) => { if (text.Text.Length > 0) Problem(null); };
        text.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; Add(); } };
        kind.Changed += _ => { text.PlaceholderText = kind.Selected == 1 ? "secrets/" : "git push"; AutomationProperties.SetName(text, kind.Selected == 1 ? "A file or a folder in the project" : "The start of a command"); Problem(null); };

        var grid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        foreach (var width in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) grid.ColumnDefinitions.Add(new() { Width = width });
        foreach (var part in new FrameworkElement[] { answer.View, kind.View, text, save }) grid.Children.Add(part);
        void Arrange()
        {
            bool wide = grid.ActualWidth >= 660, one = grid.ActualWidth < 390; int rows = wide ? 1 : one ? 3 : 2;
            while (grid.RowDefinitions.Count > rows) grid.RowDefinitions.RemoveAt(rows);
            while (grid.RowDefinitions.Count < rows) grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            void Place(FrameworkElement part, int row, int column, int span) { Grid.SetRow(part, row); Grid.SetColumn(part, column); Grid.SetColumnSpan(part, span); }
            Place(answer.View, 0, 0, one ? 4 : 1); Place(kind.View, one ? 1 : 0, one ? 0 : 1, one ? 4 : wide ? 1 : 3);
            Place(text, wide ? 0 : one ? 2 : 1, wide ? 2 : 0, wide ? 1 : 3); Place(save, wide ? 0 : one ? 2 : 1, 3, 1);
        }
        grid.SizeChanged += (_, _) => Arrange(); Arrange();
        var body = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center }; body.Children.Add(grid); body.Children.Add(problem);
        var card = new Border { Child = body, Style = Token("MasonRowCard") };
        AutomationProperties.SetName(card, "Add a rule");
        return card;
    }

    /// <summary>"Always allow…" on a question: the rule it would save, which the user can change, and why a text can't be
    /// one. Null when no rule could answer for this request.</summary>
    static Button? AlwaysAllow(string host, CodeApproval request, CodeSession? owner, Action allowed, Action<string> say)
    {
        if (request.Offer is not { } offer) return null;
        var toolName = request.Tool.Replace('_', ' '); bool command = CodeCommandRules.IsCommandTool(request.Tool);
        var rule = RuleText(offer); rule.Header = request.Files != null ? "Allow changes to" : command ? "Allow when it starts with" : "Only for"; rule.MinWidth = 320;
        var note = new TextBlock { Text = command ? "Commands that start with this run without asking in this project. Each part of a chained command must be allowed. Remove it in Harness settings." : (request.Files == null && offer.Contains('/') ? "With / at the end it is for everything below. " : "") + "Saved for this project in your Mason profile. Remove it in Harness settings.", Style = Token("MasonCaptionSecondary"), MaxWidth = 340, TextWrapping = TextWrapping.Wrap };
        var always = new Button { Content = Row(Glyph("\uE8FB"), new TextBlock { Text = "Always allow…" }) };
        void Save()
        {
            try
            {
                string? unsaved = null;
                if (owner != null)
                {
                    var (made, problem) = CodeApprovalRules.Make(request, rule.Text, owner.Workspace);
                    if (made == null) { note.Text = problem ?? ""; return; }
                    unsaved = CodeApprovalRules.Keep(() => CodeApprovalRules.Add(host, CodeApprovalRules.Home(owner), made));
                }
                always.Flyout?.Hide(); allowed();
                if (unsaved != null) say(unsaved);
            }
            catch (Exception e) { note.Text = e.Message; }
        }
        rule.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; Save(); } };
        always.Flyout = new Flyout { Content = Stack(new TextBlock { Text = "Always allow " + toolName, Style = Token("MasonBodyStrong") }, rule, note, Button("Save rule and allow", (_, _) => Save(), true)) };
        AutomationProperties.SetName(always, "Always allow " + toolName + " in this project");
        return always;
    }
}
