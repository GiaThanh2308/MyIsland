using MyIsland.Modules.FileTray;

/// <summary>Drop screen targets: what File tray offers for the dragged files, and when a tile is off.</summary>
static class DropChecks
{
    public static void Run()
    {
        // File tray: one target, off only when every dragged item is already in the tray.
        var tray = new FileTrayState();
        tray.Items.Add(new TrayItem(@"C:\Docs\a.txt"));
        string[]? added = null;
        var t = FileTrayModule.DropTarget(tray, [@"c:\docs\A.TXT"], p => added = p);
        Require(t.Id == "add" && !t.Enabled && t.Subtitle == "Already in the tray");
        t = FileTrayModule.DropTarget(tray, [@"C:\Docs\a.txt", @"C:\Docs\b.txt"], p => added = p);
        Require(t.Enabled && t.Subtitle == "Keep them within reach");
        t.Drop([@"C:\Docs\b.txt"]);
        Require(added is [@"C:\Docs\b.txt"]);
        Require(FileTrayModule.DropTarget(tray, [], _ => { }).Enabled);
    }

    static void Require(bool condition) { if (!condition) throw new InvalidOperationException("assertion failed"); }
}
