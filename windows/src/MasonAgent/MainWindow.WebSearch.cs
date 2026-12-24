using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Mason;

/// <summary>
/// Settings › Web search (search-providers.md §3, board A): four providers, one row each; the chosen row opens with its
/// address or key and Test. Choosing a provider, or saving its key or address, saves at once and runs Test once; the
/// choice is kept even when the test fails. A saved key is never read back into the field: it shows only that one is saved.
/// </summary>
public sealed partial class MainWindow
{
    FrameworkElement? webSearchSection;
    Action? refreshWebSearch;

    /// <summary>Opens Settings at Web search (the "Search settings" link on a failed search step).</summary>
    void OpenSearchSettings()
    {
        Navigate("Settings");
        refreshWebSearch?.Invoke();
        ScrollSettingsTo(webSearchSection);
    }

    /// <summary>The first time Settings is shown it has no layout yet, and nowhere to scroll to.</summary>
    void ScrollSettingsTo(FrameworkElement? section) => DispatcherQueue.TryEnqueue(() =>
    {
        section?.UpdateLayout();
        section?.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0, AnimationDesired = !preferences.ReducedMotion });
    });

    FrameworkElement WebSearchSettings()
    {
        const double ControlHeight = 32;
        // Stands in for a saved key, so the PasswordBox shows dots without ever holding the real key.
        const string SavedKeyMask = "\u0001saved-key\u0001";
        string data = Store.Root;
        var panel = new StackPanel { Spacing = 6, MaxWidth = 620, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 16, 0, 0) };
        panel.Children.Add(new TextBlock { Text = "Web search", Style = Token("MasonBodyStrong") });
        var intro = Muted(CodeWebSearchSettings.Intro, 12); intro.TextWrapping = TextWrapping.Wrap;
        panel.Children.Add(intro);
        var rows = new StackPanel();
        // Board A: the four rows sit in one bordered box, divided by lines; the chosen row is tinted.
        panel.Children.Add(new Border { Child = rows, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"], Margin = new Thickness(0, 4, 0, 0) });
        var footer = Muted(CodeWebSearchSettings.Footer, 12); footer.TextWrapping = TextWrapping.Wrap; footer.Margin = new Thickness(0, 4, 0, 0);
        panel.Children.Add(footer);
        AutomationProperties.SetName(panel, "Web search");
        webSearchSection = panel;

        var chosen = CodeWebSearchSettings.Saved(data).Provider;
        string? words = null; bool ok = false, testing = false;
        CancellationTokenSource? test = null;

        async Task RunTest()
        {
            test?.Cancel();
            var mine = test = new CancellationTokenSource();
            var provider = chosen;
            testing = true; words = null; Render();
            (bool Ok, string Words) outcome;
            try { outcome = await Task.Run(() => CodeWebSearchSettings.Test(CodeWebSearchSettings.Load(data), mine.Token)); }
            catch (OperationCanceledException) { return; }
            catch (CodeSearchException e) { outcome = (false, e.Message); }
            if (!ReferenceEquals(mine, test) || provider != chosen) return;
            testing = false; ok = outcome.Ok;
            words = outcome.Ok ? outcome.Words + (CodeWebSearchSettings.NeedsKey(provider) ? " Key saved on this computer only." : "") : outcome.Words;
            Render();
        }

        void Choose(CodeWebSearchProvider provider)
        {
            if (provider == chosen) return;
            chosen = provider;
            try { CodeWebSearchSettings.SetProvider(data, provider); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _ = Notice("The setting could not be saved", e.Message);
                chosen = CodeWebSearchSettings.Saved(data).Provider; DispatcherQueue.TryEnqueue(Render);
                return;
            }
            // After the click has finished: Render rebuilds the rows this radio button is in.
            DispatcherQueue.TryEnqueue(() => _ = RunTest());
        }

        Grid Balanced(FrameworkElement field, params FrameworkElement[] buttons)
        {
            var grid = new Grid { ColumnSpacing = 8 };
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            field.Height = ControlHeight; field.MinHeight = ControlHeight; field.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(field);
            for (int i = 0; i < buttons.Length; i++)
            {
                grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                buttons[i].Height = ControlHeight; buttons[i].MinHeight = ControlHeight; buttons[i].VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(buttons[i], i + 1); grid.Children.Add(buttons[i]);
            }
            return grid;
        }

        Button TestButton() { var button = new Button { Content = "Test", Padding = new Thickness(14, 0, 14, 0), IsEnabled = !testing }; button.Click += (_, _) => _ = RunTest(); AutomationProperties.SetName(button, "Test web search"); return button; }

        FrameworkElement Detail(CodeWebSearchProvider provider)
        {
            var detail = new StackPanel { Spacing = 8, Margin = new Thickness(40, 0, 14, 14) };
            switch (provider)
            {
                case CodeWebSearchProvider.SearXNG:
                {
                    var saved = CodeWebSearchSettings.Saved(data).SearXNG;
                    var address = new TextBox { Text = saved, PlaceholderText = "http://localhost:8888" };
                    AutomationProperties.SetName(address, "SearXNG address");
                    void Save()
                    {
                        var typed = address.Text.Trim();
                        if (typed == CodeWebSearchSettings.Saved(data).SearXNG) return;
                        try { address.Text = CodeWebSearchSettings.SetSearXNG(data, typed); _ = RunTest(); }
                        catch (ArgumentException e) { ok = false; words = e.Message; Render(); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _ = Notice("The setting could not be saved", e.Message); }
                    }
                    address.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; Save(); } };
                    address.LostFocus += (_, _) => Save();
                    detail.Children.Add(Muted("Server address", 12));
                    detail.Children.Add(Balanced(address, TestButton()));
                    break;
                }
                case CodeWebSearchProvider.Brave or CodeWebSearchProvider.Tavily:
                {
                    bool has = CodeWebSearchSettings.HasKey(data, provider);
                    var key = new PasswordBox { Password = has ? SavedKeyMask : "", PlaceholderText = "Paste your key" };
                    AutomationProperties.SetName(key, CodeWebSearchSettings.Name(provider) + " API key" + (has ? ", saved" : ""));
                    key.GotFocus += (_, _) => { if (key.Password == SavedKeyMask) key.SelectAll(); };
                    void Save()
                    {
                        var typed = key.Password.Trim();
                        if (typed.Length == 0 || typed == SavedKeyMask) return;
                        try { CodeWebSearchSettings.SaveKey(data, provider, typed); key.Password = SavedKeyMask; _ = RunTest(); }
                        catch (ArgumentException e) { ok = false; words = e.Message; Render(); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _ = Notice("The key could not be saved", e.Message); }
                    }
                    key.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; Save(); } };
                    key.LostFocus += (_, _) => Save();
                    var buttons = new List<FrameworkElement> { TestButton() };
                    if (has)
                    {
                        var remove = new Button { Content = "Remove key", Padding = new Thickness(14, 0, 14, 0) };
                        remove.Click += (_, _) =>
                        {
                            try { CodeWebSearchSettings.RemoveKey(data, provider); }
                            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _ = Notice("The key could not be removed", e.Message); return; }
                            test?.Cancel(); testing = false; ok = false; words = CodeWeb.KeyMissing(provider); Render();
                        };
                        AutomationProperties.SetName(remove, "Remove the " + CodeWebSearchSettings.Name(provider) + " key");
                        buttons.Add(remove);
                    }
                    detail.Children.Add(Muted("API key", 12));
                    detail.Children.Add(Balanced(key, buttons.ToArray()));
                    break;
                }
                default:
                {
                    var only = TestButton(); only.Height = ControlHeight; only.HorizontalAlignment = HorizontalAlignment.Left;
                    detail.Children.Add(only);
                }
                    break;
            }
            if (testing) detail.Children.Add(Row(new ProgressRing { IsActive = true, Width = 14, Height = 14 }, Muted("Searching for “" + CodeWebSearchSettings.TestQuery + "”…", 12)));
            else if (words != null)
            {
                bool dark = root.ActualTheme == ElementTheme.Dark;
                var mark = Glyph(ok ? "" : "", 14); mark.Foreground = ModelTones.InkBrush(ok ? Tone.Good : Tone.Warn, dark); mark.VerticalAlignment = VerticalAlignment.Top; mark.Margin = new Thickness(0, 2, 0, 0);
                var said = new TextBlock { Text = words, Style = Token("MasonBody"), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
                var line = new Grid { ColumnSpacing = 8 };
                line.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                line.Children.Add(mark); Grid.SetColumn(said, 1); line.Children.Add(said);
                AutomationProperties.SetName(line, (ok ? "Test passed: " : "Test problem: ") + words);
                AutomationProperties.SetLiveSetting(line, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
                detail.Children.Add(line);
            }
            if (CodeWebSearchSettings.KeyLink(provider) is { } link)
            {
                var get = new HyperlinkButton { Content = link.Text, NavigateUri = new Uri(link.Url), Padding = new Thickness(0), MinHeight = 0, FontSize = 12 };
                detail.Children.Add(get);
            }
            return detail;
        }

        void Render()
        {
            rows.Children.Clear();
            if (CodeWebSearchSettings.Problem(data) is { } problem)
            {
                var unread = UnreadSettings(problem); unread.Margin = new Thickness(14, 12, 14, 12); rows.Children.Add(unread);
                return;
            }
            foreach (var provider in CodeWebSearchSettings.All)
            {
                var name = new TextBlock { Text = CodeWebSearchSettings.Name(provider), Style = Token("MasonBodyStrong") };
                var note = new TextBlock { Text = CodeWebSearchSettings.Note(provider), Style = Token("MasonCaptionSecondary"), TextWrapping = TextWrapping.Wrap };
                var radio = new RadioButton { GroupName = "web-search-provider", Content = Stack2(name, note), IsChecked = provider == chosen, Padding = new Thickness(8, 4, 0, 4) };
                AutomationProperties.SetName(radio, CodeWebSearchSettings.Name(provider));
                var target = provider;
                radio.Checked += (_, _) => Choose(target);
                radio.Margin = new Thickness(14, 6, 14, 6);
                var cell = new StackPanel();
                cell.Children.Add(radio);
                if (provider == chosen) cell.Children.Add(Detail(provider));
                bool last = provider == CodeWebSearchSettings.All[^1], dark = root.ActualTheme == ElementTheme.Dark;
                rows.Children.Add(new Border
                {
                    Child = cell, BorderThickness = new Thickness(0, 0, 0, last ? 0 : 1), BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                    Background = provider == chosen ? new SolidColorBrush(ThemePalette.AccentAlpha(dark, dark ? (byte)40 : (byte)22)) : null,
                    CornerRadius = new CornerRadius(provider == CodeWebSearchSettings.All[0] ? 8 : 0, provider == CodeWebSearchSettings.All[0] ? 8 : 0, last ? 8 : 0, last ? 8 : 0),
                });
            }
        }

        // Another window or mason may have changed the choice; read it again whenever Settings is shown.
        refreshWebSearch = () =>
        {
            var saved = CodeWebSearchSettings.Saved(data).Provider;
            if (saved != chosen && !testing) { chosen = saved; words = null; }
            Render();
        };
        root.ActualThemeChanged += (_, _) => Render();
        Render();
        return panel;
    }
}
