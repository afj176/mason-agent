using System.IO;
using System.Text.Json;
using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;

namespace Mason;

/// <summary>
/// Harness settings for a project, laid out like Windows Settings: approval rules (G4), custom agents and commands (G5),
/// MCP servers (G6), scheduled runs (G7), the project policy and extension bundles.
/// </summary>
public sealed partial class MainWindow
{
    FrameworkElement HarnessSettings(CodeSession session, CodeViewerEntry entry)
    {
        var scope = new CodeWorkspace(session.Workspace);
        var status = new InfoBar { IsClosable = true, IsOpen = false };
        void Say(string message, InfoBarSeverity severity = InfoBarSeverity.Success) { status.Message = message; status.Severity = severity; status.IsOpen = true; }
        void Fail(Exception e) => Say(e.Message, InfoBarSeverity.Error);

        // ── G4 saved rules ─────────────────────────────────────────────────────────────────────────
        var rulesHost = new StackPanel { Spacing = 4 }; string rulesHome = CodeApprovalRules.Home(session);
        void RenderRules()
        {
            rulesHost.Children.Clear();
            rulesHost.Children.Add(AddRuleRow(scope.Root, rule => { CodeApprovalRules.Add(Store.Root, rulesHome, rule); RenderRules(); Say("Rule saved."); }));
            var rules = CodeApprovalRules.Load(Store.Root, rulesHome).ToArray();
            if (rules.Length == 0) { rulesHost.Children.Add(SettingsCard("\uE8FB", "No saved rules", "Add one here, or choose Always allow… on a question to stop being asked for that command, folder or MCP tool in this project.")); return; }
            foreach (var rule in rules)
            {
                var revoke = SubtleButton("Revoke", (_, _) => { try { CodeApprovalRules.Remove(Store.Root, rulesHome, rule); RenderRules(); Say("Rule revoked."); } catch (Exception e) { Fail(e); } }, "\uE711");
                rulesHost.Children.Add(SettingsCard(rule.Allow ? "\uE73E" : "\uE711", (rule.Allow ? "Allow " : "Deny ") + rule.Tool.Replace('_', ' '), rule.Covers + " · saved " + rule.Created.ToLocalTime().ToString("d"), revoke));
            }
        }
        RenderRules();

        // ── G5 agents and commands ─────────────────────────────────────────────────────────────────
        var definitionsHost = new StackPanel { Spacing = 4 };
        void RenderDefinitions()
        {
            definitionsHost.Children.Clear();
            IReadOnlyList<CodeDefinition> agents = [], commands = [];
            try { agents = CodeCustomization.Agents(Store.Root, scope.Root); commands = CodeCustomization.Commands(Store.Root, scope.Root); } catch (Exception e) { Fail(e); }
            foreach (var agent in agents)
                definitionsHost.Children.Add(SettingsCard("\uE77B", agent.Name, (agent.Description.Length > 0 ? agent.Description + " · " : "") + (agent.Mode == "ask" ? "Ask only · " : "") + agent.Source, Pill("Agent", Tone.Accent)));
            foreach (var command in commands)
                definitionsHost.Children.Add(SettingsCard("\uE756", "/" + command.Name, (command.Description.Length > 0 ? command.Description + " · " : "") + command.Source, Pill("Command", Tone.Neutral)));
            if (agents.Count + commands.Count == 0)
                definitionsHost.Children.Add(SettingsCard("\uE8A5", "No custom agents or commands yet", "Add Markdown files to .mason/agents or .mason/commands. Files in .claude/agents, .claude/commands and .opencode/command are read too."));
        }
        async Task CreateDefinition(bool agent)
        {
            var name = new TextBox { Header = "Name", PlaceholderText = agent ? "reviewer" : "fix-issue", MaxLength = 48 };
            var description = new TextBox { Header = "Description", PlaceholderText = agent ? "Reviews changes and reports risks" : "Fix a numbered issue" };
            var body = new TextBox { Header = agent ? "Instructions" : "Request template", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 120, PlaceholderText = agent ? "Never edit files. Read the change and list risks with file and line." : "Fix issue $1. Extra context: $ARGUMENTS" };
            var askOnly = new ToggleSwitch { Header = "Ask only (no edits or commands)", IsOn = agent };
            var content = Stack(Muted("Saved as " + Path.Combine(".mason", agent ? "agents" : "commands", "NAME.md") + " in the project, so it travels with the repository.", 14), name, description, body);
            if (agent) content.Children.Add(askOnly);
            if (await new ContentDialog { XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme, Title = agent ? "New agent" : "New command", Content = new ScrollViewer { Content = content, MaxHeight = 460 }, PrimaryButtonText = "Create", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary }.ShowAsync() != ContentDialogResult.Primary) return;
            try
            {
                // Read the boxes on the UI thread; only the file work runs on the worker (a TextBox read off-thread throws).
                string nameText = name.Text, descriptionText = description.Text, bodyText = Typed(body); bool askOnlyOn = askOnly.IsOn;
                var path = await Task.Run(() => CodeCustomization.Create(scope.Root, agent, nameText, descriptionText, bodyText, askOnlyOn));
                RenderDefinitions(); Say("Created " + Path.GetRelativePath(scope.Root, path) + ".");
            }
            catch (Exception e) { Fail(e); }
        }
        RenderDefinitions();

        // ── G6 MCP servers ─────────────────────────────────────────────────────────────────────────
        var mcpHost = new StackPanel { Spacing = 4 };
        void RenderMcp()
        {
            mcpHost.Children.Clear();
            List<McpRegistration> servers;
            try { servers = CodeMcpRegistry.ReadAll(Store.Root); } catch (Exception e) { Fail(e); return; }
            if (servers.Count == 0) mcpHost.Children.Add(SettingsCard("\uE968", "No MCP servers", "Add a local stdio server (a program such as npx), a streamable HTTP server on 127.0.0.1, or an HTTPS server. Mason shows each call for approval unless a rule allows it, and asks before it talks to a new host."));
            foreach (var server in servers)
            {
                var enabled = Switch(server.Enabled, on =>
                {
                    try { var all = CodeMcpRegistry.ReadAll(Store.Root); var i = all.FindIndex(s => s.Name == server.Name); all[i] = all[i] with { Enabled = on }; CodeMcpRegistry.Save(Store.Root, all); Say(server.Name + (on ? " enabled." : " disabled.")); }
                    catch (Exception e) { Fail(e); RenderMcp(); }
                }, "Enable " + server.Name);
                var edit = SubtleIconButton("\uE70F", "Edit " + server.Name, async (_, _) => await EditMcp(server));
                var remove = SubtleIconButton("\uE74D", "Remove " + server.Name, (_, _) =>
                {
                    try { CodeMcpRegistry.Save(Store.Root, CodeMcpRegistry.ReadAll(Store.Root).Where(s => s.Name != server.Name).ToList()); RenderMcp(); Say("Removed " + server.Name + "."); } catch (Exception e) { Fail(e); }
                });
                var transport = server.Executable != null ? "stdio · " + Path.GetFileName(server.Executable) : CodeMcpRegistry.RemoteHost(server) is { Length: > 0 } remoteHost ? "HTTPS · " + remoteHost + " · remote" : "HTTP · " + server.Endpoint;
                mcpHost.Children.Add(SettingsCard(server.Executable != null ? "\uE756" : "\uE774", server.Name, transport + " · " + server.Tools.Length + " allowed tools" + (server.Tools.Length > 0 ? ": " + string.Join(", ", server.Tools.Take(4)) + (server.Tools.Length > 4 ? "…" : "") : ""), Row(edit, remove, enabled)));
            }
        }
        async Task EditMcp(McpRegistration? existing)
        {
            var name = new TextBox { Header = "Name", Text = existing?.Name ?? "", PlaceholderText = "docs", IsEnabled = existing == null };
            var kind = new Segmented("Transport", new (string Label, string? Glyph)[] { ("Local program (stdio)", "\uE756"), ("HTTP or HTTPS", "\uE774") }, existing?.Executable == null && existing != null ? 1 : 0);
            var executable = new TextBox { Header = "Program", Text = existing?.Executable ?? "", PlaceholderText = @"npx, or C:\Tools\docs-mcp.exe" };
            var arguments = new TextBox { Header = "Arguments (one per line)", Text = string.Join("\n", existing?.Arguments ?? []), AcceptsReturn = true, MinHeight = 64 };
            // docs/design/review-fixes.md §20: what the program finds in its environment.
            var variables = new TextBox { Header = "Environment (one per line, NAME=value)", Text = CodeMcpEnvironment.Format(existing), PlaceholderText = "API_KEY=${API_KEY}", AcceptsReturn = true, MinHeight = 48 };
            var endpoint = new TextBox { Header = "Endpoint", Text = existing?.Executable == null ? existing?.Endpoint ?? "" : "", PlaceholderText = "http://127.0.0.1:8088/mcp or https://example.com/mcp" };
            // docs/design/harness-parity.md §11: headers for an HTTPS server (an API key, say) and a time limit per server.
            var headers = new TextBox { Header = "Headers (one per line, Name: value)", Text = CodeMcpRegistry.FormatHeaders(existing), AcceptsReturn = true, MinHeight = 48 };
            var timeLimit = new TextBox { Header = "Time limit (seconds)", Text = existing == null || existing.TimeoutSeconds == 20 ? "" : existing.TimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), PlaceholderText = "20" };
            var browse = Button("Browse…", async (_, _) => { var picker = new FileOpenPicker(AppWindow.Id); foreach (var ending in new[] { ".exe", ".cmd", ".bat" }) picker.FileTypeFilter.Add(ending); var file = await picker.PickSingleFileAsync(); if (file != null) executable.Text = file.Path; });
            var tools = new StackPanel { Spacing = 2 };
            var toolNote = Muted("Choose which tools the agent may call. Discover lists what the server offers.", 12);
            var chosen = new HashSet<string>(existing?.Tools ?? [], StringComparer.Ordinal);
            void ShowTools(IEnumerable<McpToolInfo> found)
            {
                tools.Children.Clear();
                foreach (var tool in found)
                {
                    var box = new CheckBox { Content = new StackPanel { Children = { new TextBlock { Text = tool.Name, Style = Token("MasonBody") }, new TextBlock { Text = tool.Description, Style = Token("MasonCaptionSecondary"), MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis } } }, IsChecked = chosen.Contains(tool.Name) };
                    box.Checked += (_, _) => chosen.Add(tool.Name); box.Unchecked += (_, _) => chosen.Remove(tool.Name);
                    tools.Children.Add(box);
                }
            }
            ShowTools(chosen.Select(t => new McpToolInfo(t, "")));
            McpRegistration Draft() => kind.Selected == 0
                ? new(name.Text.Trim(), "", chosen.ToArray(), CodeMcpPrograms.Require(executable.Text.Trim()), arguments.Text.Split('\r', '\n').Select(a => a.Trim()).Where(a => a.Length > 0).ToArray(), existing?.Resources, existing?.Enabled ?? true, null, CodeMcpRegistry.ParseTimeout(timeLimit.Text), CodeMcpEnvironment.Parse(variables.Text, existing))
                : new(name.Text.Trim(), endpoint.Text.Trim(), chosen.ToArray(), null, null, existing?.Resources, existing?.Enabled ?? true, CodeMcpRegistry.ParseHeaders(headers.Text), CodeMcpRegistry.ParseTimeout(timeLimit.Text));
            var discover = IconButton("\uE721", "Discover tools", async (_, _) =>
            {
                try { toolNote.Text = "Connecting…"; var found = await CodeMcpRegistry.Discover(Draft() with { Tools = [] }, entry.Cancellation.Token); ShowTools(found); toolNote.Text = found.Length + " tools offered."; }
                catch (Exception e) { toolNote.Text = "Could not connect: " + e.Message; }
            });
            var stdioPanel = Stack(Row(executable, browse), arguments, variables, Muted("Values are kept in Mason's data folder on this computer. ${NAME} is read from your environment when the server starts.", 12)); executable.MinWidth = 320;
            void Arrange() { stdioPanel.Visibility = kind.Selected == 0 ? Visibility.Visible : Visibility.Collapsed; endpoint.Visibility = headers.Visibility = kind.Selected == 1 ? Visibility.Visible : Visibility.Collapsed; }
            kind.Changed += _ => Arrange(); Arrange();
            var content = Stack(name, kind.View, stdioPanel, endpoint, headers, timeLimit, Divider(), Row(new TextBlock { Text = "Allowed tools", Style = Token("MasonBodyStrong"), VerticalAlignment = VerticalAlignment.Center }, discover), toolNote, tools);
            var dialog = new ContentDialog { XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme, Title = existing == null ? "Add MCP server" : "Edit " + existing.Name, Content = new ScrollViewer { Content = content, MaxHeight = 520 }, PrimaryButtonText = "Save", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            try
            {
                var all = CodeMcpRegistry.ReadAll(Store.Root).Where(s => s.Name != (existing?.Name ?? name.Text.Trim())).ToList();
                all.Add(Draft()); CodeMcpRegistry.Save(Store.Root, all); RenderMcp(); Say("Saved " + name.Text.Trim() + ".");
            }
            catch (Exception e) { Fail(e); }
        }
        RenderMcp();

        // ── G7 schedules ───────────────────────────────────────────────────────────────────────────
        var schedulesHost = new StackPanel { Spacing = 4 };
        int schedulesDrawn = 0;
        async void RenderSchedules()
        {
            int drawing = ++schedulesDrawn;
            // Off the window's thread: a folder on a drive that is away can take its time to say so.
            List<(CodeSchedule Schedule, bool Here)> all = []; string? unreadable = null;
            try { all = await Task.Run(() => CodeSchedules.Shown(Store.Root, scope.Root)); } catch (IOException e) { unreadable = e.Message; } catch (Exception e) { Fail(e); return; }
            if (drawing != schedulesDrawn) return;
            schedulesHost.Children.Clear();
            if (unreadable != null) schedulesHost.Children.Add(SettingsCard("\uE823", unreadable, Store.Root));
            else if (all.Count == 0) schedulesHost.Children.Add(SettingsCard("\uE823", "No scheduled runs", "Run a request on a schedule as a background task, for example nightly tests or a weekly dependency review. Runs happen while Mason is open; a missed run starts once when it next opens."));
            foreach (var (schedule, here) in all)
            {
                var toggle = Switch(schedule.Enabled, on => ChangeSchedules(() => CodeSchedules.Switch(Store.Root, schedule.Id, on, DateTimeOffset.Now)), "Enable " + schedule.Name);
                var run = SubtleIconButton("\uE768", "Run now", async (_, _) => { await RunSchedule(schedule); RenderSchedules(); });
                var remove = SubtleIconButton("\uE74D", "Remove " + schedule.Name, (_, _) => ChangeSchedules(() => CodeSchedules.Remove(Store.Root, schedule.Id)));
                var last = !here ? " · " + CodeSchedules.FolderGone + ": " + schedule.Workspace : schedule.LastRun is { } at ? " · last " + at.ToLocalTime().ToString("g") + (schedule.LastOutcome.Length > 0 ? " (" + schedule.LastOutcome + ")" : "") : "";
                schedulesHost.Children.Add(SettingsCard("\uE823", schedule.Name, schedule.Describe() + (schedule.Auto ? " · Auto" : " · Plan") + last, Row(run, remove, toggle)));
            }
        }
        void ChangeSchedules(Action change) { try { change(); RenderSchedules(); } catch (Exception e) { Fail(e); } }
        async Task AddSchedule()
        {
            var connections = (Store.Read<List<AiEndpointProfile>>("ai-connections.json") ?? []).Where(p => p.ManagedCapability is null or AiCapability.Chat).ToList();
            if (connections.Count == 0) { Say("Save a chat model connection in Models first; schedules run with a saved connection.", InfoBarSeverity.Warning); return; }
            var name = new TextBox { Header = "Name", PlaceholderText = "Nightly tests" };
            var prompt = new TextBox { Header = "Request", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 96, PlaceholderText = "Run the test suite and summarise any failures with file and line." };
            var cadence = new Segmented("Cadence", new (string Label, string? Glyph)[] { ("Hourly", null), ("Daily", null), ("Weekdays", null), ("Weekly", null) }, 2);
            var time = new TimePicker { Header = "At", Time = new TimeSpan(9, 0, 0), MinuteIncrement = 5 };
            var day = new ComboBox { Header = "Day", ItemsSource = Enum.GetNames<DayOfWeek>(), SelectedIndex = 1 };
            var model = new ComboBox { Header = "Model connection", ItemsSource = connections.Select(c => c.DisplayName).ToArray(), SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
            var auto = new ToggleSwitch { Header = "Allow edits without asking (Auto; commands need a saved rule)", IsOn = false };
            cadence.Changed += i => day.Visibility = i == 3 ? Visibility.Visible : Visibility.Collapsed; day.Visibility = Visibility.Collapsed;
            var content = Stack(name, prompt, new TextBlock { Text = "Cadence", Style = Token("MasonBody") }, cadence.View, Row(time, day), model, auto);
            if (await new ContentDialog { XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme, Title = "Schedule a run", Content = new ScrollViewer { Content = content, MaxHeight = 520 }, PrimaryButtonText = "Schedule", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary }.ShowAsync() != ContentDialogResult.Primary) return;
            try
            {
                var schedule = new CodeSchedule(Guid.NewGuid(), name.Text.Trim(), scope.Root, Typed(prompt).Trim(), connections[model.SelectedIndex].Id, auto.IsOn, (ScheduleCadence)cadence.Selected, TimeOnly.FromTimeSpan(time.Time), (DayOfWeek)Math.Max(0, day.SelectedIndex)) { LastRun = DateTimeOffset.Now };
                CodeSchedules.Add(Store.Root, schedule);
                RenderSchedules(); Say("Scheduled “" + schedule.Name + "” · next " + schedule.Next(DateTimeOffset.Now).ToString("g") + ".");
            }
            catch (Exception e) { Fail(e); }
        }
        RenderSchedules();

        // ── Project policy and bundles (existing) ──────────────────────────────────────────────────
        var current = CodeProjectPolicy.Load(Store.Root, scope.Root, true);
        var name = new TextBox { Header = "Policy name", Text = current?.Name ?? "", MaxLength = 80, PlaceholderText = "Release freeze" };
        var workflows = new TextBox { Header = "Allowed model workflows", Text = current?.Workflows == null ? "*" : string.Join(", ", current.Workflows), PlaceholderText = "* for all, empty for none" };
        var expiry = new TextBox { Header = "Expires (optional, UTC)", Text = current?.Expires?.UtcDateTime.ToString("O") ?? "" };
        var hooks = new ToggleSwitch { Header = "Run project workflow events in Auto", IsOn = current?.EnableHooks == true };
        string[] List(string text) => text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToArray();
        var apply = Button("Apply policy", (_, _) =>
        {
            try
            {
                DateTimeOffset? until = null; if (expiry.Text.Trim().Length > 0) until = DateTimeOffset.Parse(expiry.Text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal);
                // Tools and skills are switched in their own sections; the policy keeps whatever they set.
                var latest = CodeProjectPolicy.Load(Store.Root, scope.Root, true);
                CodeProjectPolicy.Set(Store.Root, scope.Root, new CodeProjectPolicy(name.Text.Trim(), scope.Root, latest?.DisabledTools ?? [], workflows.Text.Trim() == "*" ? null : List(workflows.Text), until, hooks.IsOn, latest?.DisabledSkills));
                Say("Policy saved for " + scope.Root);
            }
            catch (Exception e) { Fail(e); }
        }, true);
        var revoke = Button("Revoke policy", (_, _) => { try { CodeProjectPolicy.Set(Store.Root, scope.Root, null); name.Text = expiry.Text = ""; workflows.Text = "*"; hooks.IsOn = false; Say("Policy revoked."); } catch (Exception e) { Fail(e); } });
        var policyForm = new Border { Style = Token("MasonCard"), Child = Stack(FormGrid(name, expiry, workflows), hooks, Row(apply, revoke)) };

        // Extensions and language servers: the same sections as the Add tools dialog.
        var extensionsHost = ExtensionsSection((message, severity) => Say(message, severity), Fail, entry.Cancellation.Token);
        var languagesHost = LanguagesSection(scope, (message, severity) => Say(message, severity), Fail, entry.Cancellation.Token);
        var languagesNote = CodeNote("After each edit Mason hands the file to its language's server, and the errors the server reports go back to the model. A server runs with your Windows account, so Mason asks before starting one. Mason installs one only when you choose Install, using that language's own tool.");

        var (skillActions, skillsHost) = SkillsSection(scope, message => Say(message), Fail);
        var toolsHost = ToolCatalogSection(scope, message => Say(message), Fail);
        var internetHost = InternetSection(scope, message => Say(message), Fail);
        var mcpHeading = new TextBlock { Text = "MCP servers", Style = Token("MasonBodyStrong"), Margin = new Thickness(1, 12, 0, 2) };

        var page = SettingsPage(
            PageHeader("Harness settings", "Approvals, agents, skills, tools and schedules for " + Path.GetFileName(scope.Root)),
            status,
            SettingsGroup("Saved rules"), rulesHost,
            SettingsGroup("Agents and commands"), Row(IconButton("\uE77B", "New agent", async (_, _) => await CreateDefinition(true)), IconButton("\uE756", "New command", async (_, _) => await CreateDefinition(false)), Button("Refresh", (_, _) => RenderDefinitions())), definitionsHost,
            SettingsGroup("Skills"), skillActions, skillsHost,
            SettingsGroup("Tools"), Muted("Switch a tool off and Mason will not use it in this project.", 12), toolsHost,
            mcpHeading, Row(IconButton("\uE710", "Add server", async (_, _) => { await ShowAddTools(scope.Root, AddToolsSection.Connectors); RenderMcp(); }, true)), mcpHost,
            SettingsGroup("Internet"), internetHost,
            SettingsGroup("Background runs"), SettingsCard("\uE8F1", "Background", "Runs working in their own worktree for this project: their state, what they need from you, and their Done cards to apply.", Button("Open the Background list", (_, _) => openBackgroundList?.Invoke())),
            SettingsGroup("Scheduled runs"), Row(IconButton("\uE710", "Schedule a run", async (_, _) => await AddSchedule(), true)), schedulesHost,
            SettingsGroup("Project policy"), policyForm,
            SettingsGroup("Language servers"), languagesNote, languagesHost,
            SettingsGroup("Extensions"), extensionsHost);
        page.Padding = new Thickness(24, 16, 24, 0);
        return page;
    }
}
