namespace Mason.Code;

/// <summary>Artifact presentation intent, independent of native control geometry.</summary>
public static class CodePanels
{
    public static bool Open(CodeSession session, CodeTab artifact, bool user)
    {
        // Older sessions could pin the empty placeholder. A pin needs an artifact.
        if (session.Tabs.Count == 0) session.ViewerPinned = false;
        if (session.Tabs.All(t => t.Key != artifact.Key))
        {
            if (session.Tabs.Count >= 12) return false;
            session.Tabs.Add(artifact);
        }
        if (user || !session.ViewerPinned) session.SelectedTab = artifact.Key;
        if (user || !session.ViewerDismissed && !session.ViewerPinned)
        {
            session.ViewerVisible = true;
            if (user) session.ViewerDismissed = false;
        }
        return true;
    }

    /// <summary>
    /// steps-and-rewind.md §1: there is no Moments panel any more. A session saved with its Moments tab (Kind "activity")
    /// loses that tab; a panel that was showing it opens on another page, or is closed (the side panel opens on Changes).
    /// Turns, activities, changes and snapshots are not touched. Returns whether anything changed.
    /// </summary>
    public static bool Migrate(CodeSession session)
    {
        int index = session.Tabs.FindIndex(t => t.Kind == "activity");
        if (index < 0) return false;
        bool selected = session.SelectedTab == session.Tabs[index].Key;
        session.Tabs.RemoveAll(t => t.Kind == "activity");
        if (selected || session.SelectedTab == null) session.SelectedTab = session.Tabs.FirstOrDefault()?.Key;
        if (session.Tabs.Count == 0 || selected) { session.ViewerPinned = session.Tabs.Count > 0 && session.ViewerPinned; Hide(session); }
        return true;
    }

    public static void Hide(CodeSession session)
    {
        session.ViewerVisible = false;
        session.ViewerDismissed = true;
    }

    public static void Show(CodeSession session)
    {
        if (session.Tabs.Count == 0) return;
        session.ViewerVisible = true;
        session.ViewerDismissed = false;
    }

    public static void Close(CodeSession session, string key)
    {
        int index = session.Tabs.FindIndex(t => t.Key == key);
        if (index < 0) return;
        session.Tabs.RemoveAt(index);
        if (session.SelectedTab == key)
            session.SelectedTab = session.Tabs.Count == 0 ? null : session.Tabs[Math.Min(index, session.Tabs.Count - 1)].Key;
        if (session.Tabs.Count == 0) { session.ViewerPinned = false; Hide(session); }
    }
}
