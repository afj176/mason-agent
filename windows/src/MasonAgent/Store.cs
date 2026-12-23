using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Mason;

/// <summary>Saved in appearance.json. Theme is the mode (Default = Auto, Light, Dark); Family is the theme family (ThemeFamilies), also read by the CLI.</summary>
public sealed record AppPreferences(string Theme = "Default", double FontSize = 14, bool ReducedMotion = false, WindowPlacement? Window = null, string Family = "Blueprint", bool SidebarRail = false, bool FullStepDetails = false, double ThreadBesidePanel = 0, double SidebarWidth = 0, double ChangesListWidth = 0, double ChatPreviewWidth = 0);
/// <summary>Where the main window was last shown, in physical pixels; restored only onto a display that still exists.</summary>
public sealed record WindowPlacement(int X, int Y, int Width, int Height, bool Maximized);
public static class Store
{
    public static string Root => Environment.GetEnvironmentVariable("MASON_DATA_HOME") ?? (File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.flag")) ? Path.Combine(AppContext.BaseDirectory, "data") : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MasonAgent"));
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    static string What(string file) => file == "ai-connections.json" ? "The saved connections" : "The saved settings";
    /// <summary>A file that can't be read is an <see cref="IOException"/> that names it, and then it is not written over either.</summary>
    public static T? Read<T>(string file) where T : class => Mason.Code.CodeSavedFile.Read<T>(Path.Combine(Root, file), What(file));
    /// <summary>The same before a change to it: what another window or the terminal saved meanwhile stays.</summary>
    public static T? ToChange<T>(string file) where T : class => Mason.Code.CodeSavedFile.ToChange<T>(Path.Combine(Root, file), What(file));
    public static void Write<T>(string file, T value) where T : class => Mason.Code.CodeSavedFile.Write(Path.Combine(Root, file), value, What(file), Indented);
    public static string Protect(string text) => Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(text), null, DataProtectionScope.CurrentUser));
    public static string Unprotect(string text) => string.IsNullOrEmpty(text) ? "" : Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(text), null, DataProtectionScope.CurrentUser));
}
