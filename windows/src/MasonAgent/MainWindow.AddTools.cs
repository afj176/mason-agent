using System.IO;
using System.Text.Json;
using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.Windows.Storage.Pickers;

namespace Mason;

/// <summary>
/// The Add tools dialog (Skills, Connectors, Extensions, Language support), opened from the Code and Chat Tools popovers,
/// from /tools add in the request box, and from Settings. Each section uses the same functions as Settings and the CLI:
/// CodeSkills.Create, CodeMcpRegistry.Discover and Save, CodeBundles.Inspect and Save, CodeLanguageServers.Install.
/// Confirmations are flyouts, because only one ContentDialog can be open at a time.
/// </summary>
public sealed partial class MainWindow
{
    public enum AddToolsSection { Skills, Connectors, Extensions, Languages }

    static readonly (AddToolsSection Section, string Name, string Blurb, string Glyph)[] AddToolsSections =
    [
        (AddToolsSection.Skills, "Skills", "Instructions for recurring work", "\uE82D"),
        (AddToolsSection.Connectors, "Connectors", "Tool servers (MCP) on this computer", "\uE968"),
        (AddToolsSection.Extensions, "Extensions", "Bundles of skills and connectors", "\uE74C"),
        (AddToolsSection.Languages, "Language support", "Precise code navigation", "\uE943"),
    ];

    /// <summary>Opens Add tools on a section. <paramref name="workspace"/> is the project, or null in Chat.</summary>
    async Task ShowAddTools(string? workspace, AddToolsSection start = AddToolsSection.Skills)
    {
        if (dialogOpen) return;
        using var closing = new CancellationTokenSource();
        try
        {
            // The project's folder can be deleted, moved or on a drive that isn't connected. Only its own skills need it.
            CodeWorkspace? scope = null; var missing = new InfoBar { IsClosable = false, IsOpen = false, Severity = InfoBarSeverity.Warning };
            try { if (workspace != null) scope = new CodeWorkspace(workspace); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                missing.Message = (e is DirectoryNotFoundException ? "The project’s folder is not there: " + workspace + "." : e.Message) + " Skills for this project need it; the rest can be added.";
                missing.IsOpen = true;
            }
            var status = new InfoBar { IsClosable = true, IsOpen = false };
            void Say(string message, InfoBarSeverity severity = InfoBarSeverity.Success) { status.Message = message; status.Severity = severity; status.IsOpen = true; }
            void Fail(Exception e) => Say(e.Message, InfoBarSeverity.Error);

            var list = new ListView { SelectionMode = ListViewSelectionMode.Single, Width = 230 };
            AutomationProperties.SetName(list, "Add tools sections");
            foreach (var (_, name, blurb, glyph) in AddToolsSections)
            {
                var text = new StackPanel { Spacing = 0 };
                text.Children.Add(new TextBlock { Text = name, Style = Token("MasonBody") });
                text.Children.Add(new TextBlock { Text = blurb, Style = Token("MasonCaptionSecondary"), TextWrapping = TextWrapping.Wrap, MaxWidth = 170 });
                var item = new ListViewItem { Content = Row(Glyph(glyph, 16), text), Padding = new Thickness(10, 8, 10, 8) };
                AutomationProperties.SetName(item, name);
                list.Items.Add(item);
            }
            var host = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Top };
            FrameworkElement Section(AddToolsSection section) => section switch
            {
                AddToolsSection.Skills => AddSkillsPane(scope, Say, Fail),
                AddToolsSection.Connectors => AddConnectorPane(Say, Fail, closing.Token),
                AddToolsSection.Extensions => Stack(Muted("An extension bundles skills, connectors and commands. Installing one adds them all, each still switchable on its own.", 14), ExtensionsSection(Say, Fail, closing.Token)),
                _ => Stack(Muted("Mason hands each edited file to its language's server and gives the errors it reports back to the model. Install uses that language's own tool.", 14), LanguagesSection(scope, Say, Fail, closing.Token)),
            };
            // A look at another section leaves what was typed in this one (docs/design/review-fixes.md §25).
            var panes = new Dictionary<AddToolsSection, FrameworkElement>();
            list.SelectionChanged += (_, _) =>
            {
                if (list.SelectedIndex < 0) return;
                status.IsOpen = false; var section = AddToolsSections[list.SelectedIndex].Section;
                try { host.Content = panes.TryGetValue(section, out var pane) ? pane : panes[section] = Section(section); }
                catch (Exception e) { Fail(e); }
            };
            list.SelectedIndex = Array.FindIndex(AddToolsSections, s => s.Section == start);
            var body = new ScrollViewer { Content = Stack(missing, status, host), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 12, 0) };
            var layout = new Grid { ColumnSpacing = 20, Height = 480 };
            layout.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            layout.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            layout.Children.Add(list); Grid.SetColumn(body, 1); layout.Children.Add(body);
            var dialog = new ContentDialog { XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme, Title = "Add tools", Content = layout, CloseButtonText = "Close", DefaultButton = ContentDialogButton.Close };
            dialog.Resources["ContentDialogMaxWidth"] = 900.0;
            layout.Width = 780;
            await ShowDialog(dialog);
        }
        finally { closing.Cancel(); }
    }

    /// <summary>Skills: what a skill is, New skill… (the new-skill form inline) and Show skills folder.</summary>
    FrameworkElement AddSkillsPane(CodeWorkspace? scope, Action<string, InfoBarSeverity> say, Action<Exception> fail)
    {
        var intro = Muted("A skill is a folder of instructions Mason reads when a request matches it. Project skills travel with the repo; yours follow you to every project.", 14);
        intro.TextWrapping = TextWrapping.Wrap;
        var name = new TextBox { Header = "Name", PlaceholderText = "release-notes", MaxLength = 48 };
        var description = new TextBox { Header = "Description", PlaceholderText = "Write release notes from the merged pull requests" };
        var create = Button("Create", (_, _) => { }, true);
        var form = Stack(Muted("Saved as .mason/skills/NAME/SKILL.md in the project, so it travels with the repository. The agent sees the name and description, and reads the rest when the work calls for it.", 12), name, description, create);
        form.Visibility = Visibility.Collapsed;
        create.Click += (_, _) =>
        {
            try
            {
                var file = CodeSkills.Create(scope!.Root, name.Text.Trim(), description.Text.Trim());
                say("Created " + Path.GetRelativePath(scope.Root, file) + ".", InfoBarSeverity.Success);
                name.Text = description.Text = ""; form.Visibility = Visibility.Collapsed;
                OpenWithDefault(file);
            }
            catch (Exception e) { fail(e); }
        };
        var newSkill = IconButton("\uE710", "New skill…", (_, _) => { form.Visibility = form.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible; if (form.Visibility == Visibility.Visible) name.Focus(FocusState.Programmatic); }, true);
        newSkill.IsEnabled = scope != null;
        if (scope == null) ToolTipService.SetToolTip(newSkill, "Open a project in Code to make a project skill.");
        var folder = IconButton("\uE838", "Show skills folder", (_, _) =>
        {
            try
            {
                var path = scope == null ? Path.Combine(Store.Root, "skills") : Path.Combine(scope.Root, ".mason", "skills");
                Directory.CreateDirectory(path);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(CodePrograms.Explorer, "\"" + path + "\"") { UseShellExecute = true });
            }
            catch (Exception e) { fail(e); }
        });
        return Stack(intro, Row(newSkill, folder), form);
    }

    /// <summary>Connectors: the add-server form in plain words, with discovery and the allow-list.</summary>
    FrameworkElement AddConnectorPane(Action<string, InfoBarSeverity> say, Action<Exception> fail, CancellationToken cancellation)
    {
        var intro = Muted("Connectors use MCP. Mason runs them on this computer and asks you which of their tools it may call.", 14);
        intro.TextWrapping = TextWrapping.Wrap;
        var name = new TextBox { Header = "Name", PlaceholderText = "docs", MaxLength = 64 };
        var kind = new Segmented("How it runs", new (string Label, string? Glyph)[] { ("Local program", "\uE756"), ("HTTP or HTTPS", "\uE774") }, 0);
        var program = new TextBox { Header = "Program and arguments", PlaceholderText = "npx -y docs-mcp, or \"C:\\Tools\\docs-mcp.exe\" --stdio", MinWidth = 320 };
        // docs/design/review-fixes.md §20: what the program finds in its environment, next to where an address has its headers.
        var variables = new TextBox { Header = "Environment (one per line, NAME=value)", PlaceholderText = "API_KEY=${API_KEY}", AcceptsReturn = true, MinHeight = 48 };
        var variablesNote = Muted("Values are kept in Mason's data folder on this computer. ${NAME} is read from your environment when the server starts.", 12);
        variablesNote.TextWrapping = TextWrapping.Wrap;
        var browse = Button("Browse…", async (_, _) =>
        {
            try
            {
                var picker = new FileOpenPicker(AppWindow.Id); foreach (var ending in new[] { ".exe", ".cmd", ".bat" }) picker.FileTypeFilter.Add(ending);
                var file = await picker.PickSingleFileAsync();
                if (file != null) program.Text = "\"" + file.Path + "\"" + (SplitCommandLine(program.Text) is { Length: > 1 } words ? " " + string.Join(' ', words.Skip(1).Select(Quote)) : "");
            }
            catch (Exception e) { fail(e); }
        });
        browse.VerticalAlignment = VerticalAlignment.Bottom;
        var address = new TextBox { Header = "Address", PlaceholderText = "http://127.0.0.1:8088/mcp or https://example.com/mcp" };
        // docs/design/harness-parity.md §11: headers for an HTTPS server (an API key, say); each new host still asks first.
        var headers = new TextBox { Header = "Headers (one per line, Name: value)", AcceptsReturn = true, MinHeight = 48 };
        var tools = new StackPanel { Spacing = 2 };
        var toolNote = Muted("Find its tools lists what the server offers. Choose the ones Mason may call.", 12);
        toolNote.TextWrapping = TextWrapping.Wrap;
        var chosen = new HashSet<string>(StringComparer.Ordinal);
        var programRow = Row(program, browse);
        void Arrange() { programRow.Visibility = variables.Visibility = variablesNote.Visibility = kind.Selected == 0 ? Visibility.Visible : Visibility.Collapsed; address.Visibility = headers.Visibility = kind.Selected == 1 ? Visibility.Visible : Visibility.Collapsed; }
        kind.Changed += _ => Arrange(); Arrange();
        McpRegistration Draft()
        {
            if (kind.Selected == 0)
            {
                var words = SplitCommandLine(program.Text);
                if (words.Length == 0) throw new ArgumentException("Give the program, then its arguments.");
                return new(name.Text.Trim(), "", chosen.ToArray(), CodeMcpPrograms.Require(words[0]), words[1..], Env: CodeMcpEnvironment.Parse(variables.Text));
            }
            return new(name.Text.Trim(), address.Text.Trim(), chosen.ToArray(), Headers: CodeMcpRegistry.ParseHeaders(headers.Text));
        }
        var find = IconButton("\uE721", "Find its tools", (_, _) => { });
        find.Click += async (_, _) =>
        {
            find.IsEnabled = false;
            try
            {
                toolNote.Text = "Connecting…";
                var found = await CodeMcpRegistry.Discover(Draft() with { Tools = [], Enabled = true }, cancellation);
                tools.Children.Clear(); chosen.Clear();
                foreach (var tool in found)
                {
                    var label = new StackPanel { Spacing = 0 };
                    var title = Row(new TextBlock { Text = tool.Name, Style = Token("MasonBody"), VerticalAlignment = VerticalAlignment.Center });
                    if (tool.ReadOnly is bool reads) title.Children.Add(Pill(reads ? "reads" : "changes things", reads ? Tone.Neutral : Tone.Warn));
                    label.Children.Add(title);
                    if (tool.Description.Length > 0) label.Children.Add(new TextBlock { Text = tool.Description, Style = Token("MasonCaptionSecondary"), MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.Wrap });
                    var box = new CheckBox { Content = label };
                    AutomationProperties.SetName(box, "Allow " + tool.Name);
                    box.Checked += (_, _) => chosen.Add(tool.Name); box.Unchecked += (_, _) => chosen.Remove(tool.Name);
                    tools.Children.Add(box);
                }
                toolNote.Text = found.Length == 0 ? "It offers no tools." : found.Length + " tool" + (found.Length == 1 ? "" : "s") + " offered. Choose the ones Mason may call.";
            }
            catch (Exception e) when (e is not OutOfMemoryException) { toolNote.Text = "Could not connect: " + e.Message; }
            finally { find.IsEnabled = true; }
        };
        var add = Button("Add connector", (_, _) =>
        {
            try
            {
                var server = Draft();
                if (server.Name.Length == 0) throw new ArgumentException("Give the connector a name.");
                var all = CodeMcpRegistry.ReadAll(Store.Root);
                if (all.Any(s => s.Name.Equals(server.Name, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("A connector named " + server.Name + " is already added.");
                all.Add(server); CodeMcpRegistry.Save(Store.Root, all);
                say("Added " + server.Name + (server.Tools.Length == 0 ? ". It has no tools Mason may call yet." : " with " + server.Tools.Length + " tool" + (server.Tools.Length == 1 ? "" : "s") + "."), InfoBarSeverity.Success);
                name.Text = program.Text = variables.Text = address.Text = headers.Text = ""; tools.Children.Clear(); chosen.Clear();
                toolNote.Text = "Find its tools lists what the server offers. Choose the ones Mason may call.";
            }
            catch (Exception e) { fail(e); }
        }, true);
        return Stack(intro, name, new TextBlock { Text = "How it runs", Style = Token("MasonBody") }, kind.View, programRow, variables, variablesNote, address, headers, find, toolNote, tools, add);
    }

    static string Quote(string word) => word.Contains(' ') || word.Length == 0 ? "\"" + word + "\"" : word;

    static string[] SplitCommandLine(string text) => CodeMcpPrograms.Words(text);

    /// <summary>Installed extensions with Choose extension…, Enable or disable and Uninstall. Shared by Settings and Add tools.</summary>
    FrameworkElement ExtensionsSection(Action<string, InfoBarSeverity> say, Action<Exception> fail, CancellationToken cancellation)
    {
        var bundles = new ListView { MaxHeight = 220, SelectionMode = ListViewSelectionMode.Single };
        AutomationProperties.SetName(bundles, "Installed extensions");
        var bundleInfo = new TextBlock { Style = Token("MasonMono"), MaxLines = 14, TextTrimming = TextTrimming.CharacterEllipsis };
        InstalledBundle[] packages = []; (string Name, string Line)[] damaged = [];
        Button toggle = null!, uninstall = null!;
        void Refresh()
        {
            try { packages = CodeBundles.List(Store.Root); damaged = CodeBundles.Damaged(Store.Root); } catch (Exception e) { fail(e); packages = []; damaged = []; }
            int count = packages.Length + damaged.Length;
            bundles.ItemsSource = count == 0 ? new[] { "No extensions installed yet." } : packages.Select(b => b.Package.Name + " " + b.Package.Version + " · " + (b.Enabled ? "Enabled" : "Disabled")).Concat(damaged.Select(b => b.Line)).ToArray();
            bundles.IsEnabled = count > 0;
            toggle.IsEnabled = uninstall.IsEnabled = count > 0;
            bundleInfo.Text = "";
        }
        // One that can't be read can only be uninstalled, or installed again.
        bundles.SelectionChanged += (_, _) => { toggle.IsEnabled = bundles.SelectedIndex < packages.Length; if (bundles.SelectedIndex >= 0) bundleInfo.Text = bundles.SelectedIndex >= packages.Length ? "" : JsonSerializer.Serialize(packages[bundles.SelectedIndex].Package, new JsonSerializerOptions { WriteIndented = true }); };
        Button choose = null!;
        choose = IconButton("\uE8B5", "Choose extension…", async (_, _) =>
        {
            try
            {
                var picker = new FileOpenPicker(AppWindow.Id); picker.FileTypeFilter.Add(".json"); var f = await picker.PickSingleFileAsync(); if (f == null) return;
                if (new FileInfo(f.Path).Length > 512000) throw new InvalidDataException("Extension package is too large.");
                var p = CodeBundles.Inspect(await File.ReadAllTextAsync(f.Path, cancellation));
                var details = new TextBlock { Text = JsonSerializer.Serialize(p, new JsonSerializerOptions { WriteIndented = true }), Style = Token("MasonMono"), IsTextSelectionEnabled = true };
                var confirm = Fluent.Acrylic(new Flyout());
                var install = Button("Install disabled", (_, _) =>
                {
                    try { CodeBundles.Save(Store.Root, p, false); Refresh(); say("Installed " + p.Name + " " + p.Version + " (disabled).", InfoBarSeverity.Success); }
                    catch (Exception e) { fail(e); }
                    confirm.Hide();
                }, true);
                confirm.Content = Stack(new TextBlock { Text = p.Name + " " + p.Version, Style = Token("MasonBodyStrong") }, new ScrollViewer { Content = details, MaxHeight = 320, MaxWidth = 460 }, Row(install, Button("Cancel", (_, _) => confirm.Hide())));
                confirm.ShowAt(choose);
            }
            catch (Exception e) { fail(e); }
        }, true);
        toggle = Button("Enable or disable", (_, _) => { try { if (bundles.SelectedIndex < 0 || bundles.SelectedIndex >= packages.Length) return; var b = packages[bundles.SelectedIndex]; CodeBundles.Save(Store.Root, b.Package, !b.Enabled); Refresh(); } catch (Exception e) { fail(e); } });
        uninstall = Button("Uninstall", (_, _) =>
        {
            int at = bundles.SelectedIndex; if (at < 0 || at >= packages.Length + damaged.Length) return;
            var name = at < packages.Length ? packages[at].Package.Name : damaged[at - packages.Length].Name;
            var confirm = Fluent.Acrylic(new Flyout());
            confirm.Content = Stack(new TextBlock { Text = "Uninstall " + name + "?", Style = Token("MasonBodyStrong") },
                Row(Button("Uninstall", (_, _) => { try { CodeBundles.Remove(Store.Root, name); Refresh(); say("Uninstalled " + name + ".", InfoBarSeverity.Success); } catch (Exception e) { fail(e); } confirm.Hide(); }, true), Button("Cancel", (_, _) => confirm.Hide())));
            confirm.ShowAt(uninstall);
        });
        Refresh();
        return Stack(choose, new Border { Style = Token("MasonCard"), Child = Stack(bundles, bundleInfo, Row(toggle, uninstall)) });
    }

    /// <summary>Language support: "In this project" (the project's languages, and TypeScript and JavaScript when it has
    /// scripts), then "All languages" with a filter, each with its state, an Install button when Mason can install the
    /// server, or the setup hint. A language in the first list is not repeated in the second. Without a project
    /// (Chat) only the full list shows.</summary>
    StackPanel LanguagesSection(CodeWorkspace? scope, Action<string, InfoBarSeverity> say, Action<Exception> fail, CancellationToken cancellation)
    {
        StackPanel mine = new() { Spacing = 4 }, others = new() { Spacing = 4 }, unread = new();
        var filter = new TextBox { PlaceholderText = "Find a language", Width = 220, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(filter, "Find a language");
        FrameworkElement Card(CodeLanguage language)
        {
            var state = CodeLanguageServers.State(language, Store.Root, scope?.Root);
            var (described, canInstall) = CodeLanguageServers.Described(language, Store.Root, scope?.Root);
            if (state.Installed != null) return SettingsCard("", language.Name, "Installed · " + state.Installed);
            if (!canInstall) return SettingsCard("", language.Name, described);
            var install = Button("Install", async (sender, _) =>
            {
                var pressed = (Button)sender; pressed.IsEnabled = false;
                try { say("Installing the " + language.Name + " server. This can take a few minutes.", InfoBarSeverity.Informational); say(await Task.Run(() => CodeLanguageServers.Install(language, Store.Root, cancellation, scope?.Root)), InfoBarSeverity.Success); }
                catch (Exception e) when (e is InvalidOperationException or IOException or OperationCanceledException) { fail(e); }
                Render();
            });
            AutomationProperties.SetName(install, "Install " + language.Name);
            return SettingsCard("", language.Name, described, install);
        }
        CodeLanguage[] present = [];
        bool scripts = false;
        void Render()
        {
            mine.Children.Clear();
            unread.Children.Clear(); if (CodeLanguageServers.Problem(Store.Root) is { } problem) unread.Children.Add(UnreadSettings(problem));
            try
            {
                if (scope != null)
                {
                    present = CodeLanguageServers.Present(scope);
                    scripts = CodeLanguageServers.HasScripts(scope);
                    foreach (var language in present) mine.Children.Add(Card(language));
                    if (scripts) mine.Children.Add(SettingsCard("", "TypeScript and JavaScript", "Built in"));
                    if (mine.Children.Count == 0) mine.Children.Add(Muted("No file in this project is in a language Mason knows a server for.", 12));
                }
            }
            catch (Exception e) { fail(e); }
            RenderOthers();
        }
        void RenderOthers()
        {
            others.Children.Clear();
            var text = filter.Text.Trim();
            foreach (var language in CodeLanguageServers.Known.Where(l => !present.Contains(l) && (text.Length == 0 || l.Name.Contains(text, StringComparison.OrdinalIgnoreCase) || l.Key.Contains(text, StringComparison.OrdinalIgnoreCase))))
            {
                try { others.Children.Add(Card(language)); } catch (Exception e) { fail(e); return; }
            }
            if (others.Children.Count == 0) others.Children.Add(Muted("No language matches.", 12));
        }
        filter.TextChanged += (_, _) => RenderOthers();
        Render();
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(unread);
        if (scope != null) { panel.Children.Add(new TextBlock { Text = "In this project", Style = Token("MasonBodyStrong") }); panel.Children.Add(mine); }
        panel.Children.Add(new TextBlock { Text = "All languages", Style = Token("MasonBodyStrong"), Margin = new Thickness(0, scope == null ? 0 : 12, 0, 0) });
        panel.Children.Add(filter); panel.Children.Add(others);
        return panel;
    }
}
