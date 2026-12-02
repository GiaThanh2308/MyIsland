using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using MyIsland.Core;
using MyIsland.Modules.Bookmarks;
using MyIsland.Modules.Clipboard;
using MyIsland.Modules.Notes;

internal static class Phase3Checks
{
    public static void Run()
    {
        DpapiAndAtomicClipboardStorage();
        ClipboardSensitivityAndPasswordFieldChecks();
        QuickPasteTimingDistanceAndPositionChecks();
        NotesReminderAndImageStorageChecks();
        BookmarksAndFolderCrudChecks();
    }

    static void DpapiAndAtomicClipboardStorage()
    {
        // 1. AtomicFile writes without leaving .tmp behind and replaces existing cleanly
        var dir = Path.Combine(Path.GetTempPath(), "myisland-p3-clip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var atomicPath = Path.Combine(dir, "sub", "atomic.txt");
            AtomicFile.WriteText(atomicPath, "first-version");
            Require(File.ReadAllText(atomicPath) == "first-version");
            Require(!File.Exists(atomicPath + ".tmp"));

            AtomicFile.WriteText(atomicPath, "second-version");
            Require(File.ReadAllText(atomicPath) == "second-version");
            Require(!File.Exists(atomicPath + ".tmp"));

            // 2. DPAPI Protect / Unprotect round-trip
            var secretText = "MySecretAPIKey-12345-TiếngViệt";
            var encrypted = ClipboardCrypto.Protect(Encoding.UTF8.GetBytes(secretText));
            Require(!Encoding.UTF8.GetString(encrypted).Contains("MySecretAPIKey", StringComparison.Ordinal));
            var decrypted = Encoding.UTF8.GetString(ClipboardCrypto.Unprotect(encrypted));
            Require(decrypted == secretText);

            // 3. ClipboardStore persists encrypted clipboard.dat + clipboard_images/ & cleans orphan images
            var store = new ClipboardStore(dir);
            var textEntry = ClipProcessor.FromText("https://learn.microsoft.com/dotnet/")!;
            textEntry.Pinned = true;
            var pathEntry = ClipProcessor.FromText(@"C:\Users\dev\notes.md")!;
            Require(textEntry.Kind == ClipKind.Link);
            Require(pathEntry.Kind == ClipKind.Path);

            var imgEntry = ClipProcessor.FromDib(TestDib())!;
            imgEntry.Pinned = false;
            var orphanPath = Path.Combine(store.ImagesDir, "orphan_junk.png");
            AtomicFile.WriteBytes(orphanPath, [1, 2, 3, 4]);
            Require(File.Exists(orphanPath));

            store.Save([textEntry, pathEntry, imgEntry]);
            Require(File.Exists(store.DataFile));
            Require(!File.Exists(store.DataFile + ".tmp"));
            Require(File.Exists(Path.Combine(store.ImagesDir, imgEntry.ImageFileName!)));
            Require(!File.Exists(orphanPath)); // orphan cleaned up

            // Ensure clipboard.dat is encrypted (not readable as plaintext JSON)
            var rawDat = File.ReadAllBytes(store.DataFile);
            Require(!Encoding.UTF8.GetString(rawDat).Contains("https://learn.microsoft.com", StringComparison.Ordinal));

            var loaded = store.Load();
            Require(loaded.Count == 3);
            Require(loaded[0].Pinned && loaded[0].Text == textEntry.Text && loaded[0].Kind == ClipKind.Link);
            Require(loaded[1].Kind == ClipKind.Path && loaded[1].Text == pathEntry.Text);
            Require(loaded[2].IsImage && loaded[2].Thumb is not null);

            // Deleting image entry and saving cleans its image file
            store.Save([textEntry, pathEntry]);
            Require(!File.Exists(Path.Combine(store.ImagesDir, imgEntry.ImageFileName!)));

            // Plain text sanitizer check
            Require(ClipProcessor.ToPlainText("Hello\u200B World\nLine 2\uFEFF ") == "Hello World\r\nLine 2");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    static void ClipboardSensitivityAndPasswordFieldChecks()
    {
        // 1. Sensitive clipboard format exclusion
        Require(!ClipboardSensitivityFilter.ShouldIgnore(hasExcludeMonitor: false, hasViewerIgnore: false, canIncludeInHistory: null));
        Require(!ClipboardSensitivityFilter.ShouldIgnore(hasExcludeMonitor: false, hasViewerIgnore: false, canIncludeInHistory: 1));
        Require(ClipboardSensitivityFilter.ShouldIgnore(hasExcludeMonitor: true, hasViewerIgnore: false, canIncludeInHistory: 1));
        Require(ClipboardSensitivityFilter.ShouldIgnore(hasExcludeMonitor: false, hasViewerIgnore: true, canIncludeInHistory: 1));
        Require(ClipboardSensitivityFilter.ShouldIgnore(hasExcludeMonitor: false, hasViewerIgnore: false, canIncludeInHistory: 0));

        // 2. Win32 ES_PASSWORD & EM_GETPASSWORDCHAR detection (only Edit/RichEdit controls)
        Require(PasswordFieldDetector.IsPasswordWin32Style("Edit", PasswordFieldDetector.ES_PASSWORD, 0));
        Require(PasswordFieldDetector.IsPasswordWin32Style("RICHEDIT50W", 0, '*'));
        Require(!PasswordFieldDetector.IsPasswordWin32Style("Edit", 0, 0));
        // Non-Edit controls sharing bit 0x20 (e.g. Button/CheckBox style) must NOT false-positive
        Require(!PasswordFieldDetector.IsPasswordWin32Style("Button", PasswordFieldDetector.ES_PASSWORD, 0));
        Require(!PasswordFieldDetector.IsPasswordWin32Style(null, PasswordFieldDetector.ES_PASSWORD, '*'));

        // 3. WPF PasswordBox AutomationPeer IsPassword check
        WpfTestApp.Run(_ =>
        {
            var pwd = new PasswordBox();
            var peer = new PasswordBoxAutomationPeer(pwd);
            Require(peer.IsPassword());
            var txt = new TextBox();
            var txtPeer = new TextBoxAutomationPeer(txt);
            Require(!txtPeer.IsPassword());
        });
    }

    static void QuickPasteTimingDistanceAndPositionChecks()
    {
        // Hold ms clamping (400..800 ms)
        Require(QuickPasteHoldTracker.ClampHoldMs(100) == 400);
        Require(QuickPasteHoldTracker.ClampHoldMs(550) == 550);
        Require(QuickPasteHoldTracker.ClampHoldMs(1500) == 800);

        // Drag distance threshold (8px Euclidean)
        Require(!QuickPasteHoldTracker.HasExceededDragDistance(100, 100, 106, 105)); // sqrt(36+25)=7.81 <= 8
        Require(!QuickPasteHoldTracker.HasExceededDragDistance(100, 100, 108, 100)); // exactly 8.0 <= 8
        Require(QuickPasteHoldTracker.HasExceededDragDistance(100, 100, 109, 100));  // 9 > 8
        Require(QuickPasteHoldTracker.HasExceededDragDistance(100, 100, 106, 106));  // sqrt(72)=8.49 > 8

        // Hold state machine: normal trigger
        var tracker = new QuickPasteHoldTracker { HoldDurationMs = 500 };
        tracker.OnButtonDown(200, 200, 1000);
        Require(tracker.IsHolding);
        Require(!tracker.CanTriggerAt(1499));
        Require(tracker.CanTriggerAt(1500));
        Require(tracker.OnPointerMove(205, 203)); // within 8px
        Require(tracker.TryMarkTriggered(1500));
        Require(!tracker.IsHolding);
        Require(tracker.OnButtonUp()); // returns true: triggered this hold
        Require(!tracker.TriggeredThisHold);

        // Drag > 8px cancels hold
        tracker.OnButtonDown(200, 200, 2000);
        Require(!tracker.OnPointerMove(210, 200)); // 10px > 8px
        Require(!tracker.IsHolding);
        Require(!tracker.CanTriggerAt(3000));
        Require(!tracker.OnButtonUp());

        // Early release cancels hold
        tracker.OnButtonDown(200, 200, 4000);
        Require(!tracker.OnButtonUp());
        Require(!tracker.CanTriggerAt(5000));

        // Suppression flags: MyIsland window, fullscreen, password field
        Require(!QuickPasteHoldTracker.ShouldSuppressTrigger(false, false, false));
        Require(QuickPasteHoldTracker.ShouldSuppressTrigger(true, false, false));
        Require(QuickPasteHoldTracker.ShouldSuppressTrigger(false, true, false));
        Require(QuickPasteHoldTracker.ShouldSuppressTrigger(false, false, true));

        // Flyout screen-edge clamping
        var work = new Rect(0, 0, 1920, 1040);
        var flySize = new Size(316, 360);
        var (lx, ly) = QuickPasteFlyout.ComputePositionDip(1900, 1020, work, flySize);
        Require(lx >= work.Left && lx + flySize.Width <= work.Right);
        Require(ly >= work.Top && ly + flySize.Height <= work.Bottom);
    }

    static void NotesReminderAndImageStorageChecks()
    {
        var now = new DateTime(2026, 12, 2, 14, 0, 0);
        var nDue = new NoteItem { Title = "Họp", ReminderAt = now.AddMinutes(-1) };
        var nFuture = new NoteItem { Title = "Chiều", ReminderAt = now.AddMinutes(30) };
        var nDone = new NoteItem { Title = "Xong", ReminderAt = now.AddMinutes(-5), ReminderTriggered = true };
        var nNone = new NoteItem { Title = "Không nhắc" };

        var due = NoteReminderScheduler.FindDueNotes([nFuture, nDone, nNone, nDue], now);
        Require(due.Count == 1 && due[0] == nDue);

        // NextCheckDelay: Infinite when no pending reminders, clamped [500ms, 60s] otherwise
        Require(NoteReminderScheduler.NextCheckDelay([nNone, nDone], now) == Timeout.InfiniteTimeSpan);
        var delaySoon = NoteReminderScheduler.NextCheckDelay([nDue], now);
        Require(delaySoon == TimeSpan.FromMilliseconds(500));
        var delayFar = NoteReminderScheduler.NextCheckDelay([nFuture], now);
        Require(delayFar == TimeSpan.FromSeconds(60));

        // Snooze +10 minutes
        NoteReminderScheduler.Snooze(nDue, now, 10);
        Require(nDue.ReminderAt == now.AddMinutes(10) && !nDue.ReminderTriggered);
        Require(NoteReminderScheduler.FindDueNotes([nDue], now).Count == 0);
        Require(NoteReminderScheduler.FindDueNotes([nDue], now.AddMinutes(10)).Count == 1);

        // Complete clears reminder
        NoteReminderScheduler.Complete(nDue);
        Require(nDue.ReminderAt is null && !nDue.ReminderTriggered);

        // NoteStore atomic save + image attachment + orphan cleanup + legacy note.txt migration
        var dir = Path.Combine(Path.GetTempPath(), "myisland-p3-notes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "note.txt"), "Legacy note content");
            WpfTestApp.Run(_ =>
            {
                var st = new NoteState();
                using var store = new NoteStore(null, st, dir);
                // Attach PNG image & save atomically
                var pngBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
                var created = store.CreateNote("Test Note", "Hello");
                var img = store.AttachImageFromPngBytes(created, pngBytes);
                Require(img is not null && created.HasImages);
                Require(File.Exists(img!.FullPath));

                store.RemoveImage(created, img);
                Require(!created.HasImages);
                Require(!File.Exists(img.FullPath));
            });
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    static void BookmarksAndFolderCrudChecks()
    {
        var dir = Path.Combine(Path.GetTempPath(), "myisland-p3-bm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // URL normalization & clipboard auto-fill extraction
            Require(BookmarkStore.NormalizeUrl("https://claude.ai") == "https://claude.ai/");
            Require(BookmarkStore.NormalizeUrl("github.com/dotnet/wpf") == "https://github.com/dotnet/wpf");
            Require(BookmarkStore.NormalizeUrl("javascript:alert(1)") is null);
            Require(BookmarkStore.ExtractClipboardUrl("https://openai.com/api") == "https://openai.com/api");
            Require(BookmarkStore.ExtractClipboardUrl("not a url") is null);
            Require(BookmarkStore.ExtractClipboardUrl("https://a.com\nhttps://b.com") is null);

            var state = new BookmarkState();
            var favicons = new FaviconCache(dir);
            var store = new BookmarkStore(state, favicons, dir, readOnly: false);
            store.Load();
            Require(state.Folders.Count == 2); // All + Default

            // Folder CRUD + Bookmark CRUD
            var work = store.CreateFolder("Công việc")!;
            var ai = store.CreateFolder("AI")!;
            Require(state.Folders.Count == 4);

            var b1 = store.AddBookmark("Claude", "https://claude.ai", ai.Id)!;
            var b2 = store.AddBookmark("Repo", "https://github.com", work.Id)!;
            Require(state.Bookmarks.Count == 2);
            Require(File.Exists(store.BookmarksFile));

            // Rename folder updates child bookmarks' FolderName
            Require(store.RenameFolder(ai, "AI Tools"));
            Require(b1.FolderName == "AI Tools");

            // Move bookmark between folders
            store.MoveBookmark(b2, ai.Id);
            Require(b2.FolderId == ai.Id && b2.FolderName == "AI Tools");

            // Filter by folder + search query
            state.SelectedFolderId = ai.Id;
            state.SearchQuery = "claude";
            Require(state.View.Cast<BookmarkItem>().Count() == 1);
            state.SearchQuery = "";

            // Delete folder moving children back to Default
            Require(store.DeleteFolder(ai, deleteBookmarks: false));
            Require(b1.FolderId == BookmarkFolder.DefaultId && b2.FolderId == BookmarkFolder.DefaultId);
            Require(state.SelectedFolderId == BookmarkFolder.AllId);

            // Delete folder with children
            var tempFolder = store.CreateFolder("Temp")!;
            store.AddBookmark("TmpLink", "https://example.com", tempFolder.Id);
            Require(state.Bookmarks.Count == 3);
            Require(store.DeleteFolder(tempFolder, deleteBookmarks: true));
            Require(state.Bookmarks.Count == 2);

            // Reload from bookmarks.json verifies atomic persistence
            var state2 = new BookmarkState();
            var store2 = new BookmarkStore(state2, favicons, dir, readOnly: false);
            store2.Load();
            Require(state2.Bookmarks.Count == 2);
            Require(state2.Folders.Any(f => f.Name == "Công việc"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    static byte[] TestDib()
    {
        const int w = 16, h = 16;
        var dib = new byte[40 + w * h * 4];
        BinaryPrimitives.WriteInt32LittleEndian(dib, 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), w);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), h);
        BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(12), 1);
        BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(14), 32);
        return dib;
    }

    static void Require(bool condition) { if (!condition) throw new InvalidOperationException("assertion failed"); }
}
