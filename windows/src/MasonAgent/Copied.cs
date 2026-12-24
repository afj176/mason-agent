using Mason.Code;
using Windows.ApplicationModel.DataTransfer;

namespace Mason;

/// <summary>What every Copy button uses.</summary>
static class Copied
{
    /// <summary>Says in the window that nothing was copied.</summary>
    public static Action<string> Refused = _ => { };

    public static async void Text(string text, Action? done = null)
    {
        var data = new DataPackage(); data.SetText(text);
        if (await Put(data)) done?.Invoke();
    }
    public static async Task<bool> Put(DataPackage data)
    {
        if (await CodeCopying.Put(() => Clipboard.SetContent(data))) return true;
        Refused(CodeCopying.Busy); return false;
    }
}
