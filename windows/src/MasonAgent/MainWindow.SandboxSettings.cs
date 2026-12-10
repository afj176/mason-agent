using System.IO;
using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Mason;

public sealed partial class MainWindow
{
    /// <summary>
    /// The Sandbox block (docs/design/sandbox.md §1, §3, §4, §5): folders this project's commands may also write, paths in
    /// the project hidden from them and secret-looking variables passed through, each with Remove. Removing a folder also
    /// takes the sandbox's grant off it. The same list is /sandbox in mason and in the message box.
    /// </summary>
    StackPanel SandboxSection(CodeWorkspace scope, Action<string> say, Action<Exception> fail)
    {
        var host = new StackPanel { Spacing = 4 };
        void Render()
        {
            host.Children.Clear();
            var folders = CodeSandboxRoots.Folders(Store.Root, scope.Root);
            var hidden = CodeSandboxRoots.Hidden(Store.Root, scope.Root);
            var variables = CodeSandboxRoots.PassedVariables(Store.Root, scope.Root);
            FrameworkElement Remove(string tool, string subject, string said) =>
                SubtleButton("Remove", (_, _) => { try { CodeSandboxRoots.Forget(Store.Root, scope.Root, tool, subject); Render(); say(said); } catch (Exception e) { fail(e); } }, "");
            if (folders.Count + hidden.Count + variables.Count == 0)
                host.Children.Add(SettingsCard("", "Only the project", "Commands in Auto write the project, its own sandbox home and temp folder. When one is blocked from a folder, Mason asks, and folders you allow are listed here.", null));
            foreach (var folder in folders)
                host.Children.Add(SettingsCard("", folder, "Commands may write here · " + Path.GetFileName(scope.Root), Remove(CodeSandboxRoots.WriteTool, folder, folder + " is read-only to commands again.")));
            foreach (var path in hidden)
                host.Children.Add(SettingsCard("", path, "Hidden from commands", Remove(CodeSandboxRoots.HideTool, path, path + " is no longer hidden from commands.")));
            foreach (var name in variables)
                host.Children.Add(SettingsCard("", name, "Passed to commands although its name looks secret", Remove(CodeSandboxRoots.EnvTool, name, name + " is kept from commands again.")));
            var notice = Muted("Commands may never change " + string.Join(", ", CodeSandboxProject.Protected) + ", and never read your home folder, its credentials or Mason's data. Add with /sandbox allow, hide or env.", 12);
            notice.Margin = new Thickness(2, 4, 0, 0); notice.TextWrapping = TextWrapping.Wrap;
            host.Children.Add(notice);
        }
        Render();
        return host;
    }
}
