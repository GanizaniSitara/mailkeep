using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Mailkeep.Core;
using Mailkeep.Infrastructure;
using Microsoft.Data.Sqlite;
using Forms = System.Windows.Forms;

internal static class DraftDiscardSmoke
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    internal static void Check(Forms.Form main, Forms.ListView list, MailkeepServices services, string scenario, string? screenshots)
    {
        if (scenario == "draft-discard-multiple")
        {
            CheckMultiple(main, list, services, screenshots);
            return;
        }
        var type = main.GetType();
        bool previewError = false;
        using var watch = new Forms.Timer { Interval = 30 };
        watch.Tick += (_, _) =>
        {
            var dialog = FindWindow("#32770", "Could not open draft");
            if (dialog == IntPtr.Zero) return;
            GetWindowThreadProcessId(dialog, out var pid);
            if (pid != Environment.ProcessId) return;
            previewError = true;
            PostMessage(dialog, 0x10, IntPtr.Zero, IntPtr.Zero); // WM_CLOSE on the one-button error dialog
        };
        watch.Start();
        var draft = services.Database.ListDraftsInFolder(LocalFolderKinds.Drafts)
            .Single(row => row.Subject == (scenario.EndsWith("-oe") ? "Converted Drafts" : "Local draft"));
        var expected = services.Database.ListDraftsInFolder(LocalFolderKinds.Drafts)
            .Where(row => row.Id != draft.Id).Select(row => row.Id).ToHashSet();
        var compose = scenario.Contains("-compose-");
        var rows = (IReadOnlyList<object>)type.GetField("_rows", Flags)!.GetValue(main)!;
        var drafts = rows.Cast<OutgoingMessage>().ToList();
        void Select(int index) { list.SelectedIndices.Clear(); list.SelectedIndices.Add(index); }
        list.Focus();
        Select(drafts.FindIndex(row => row.Id != draft.Id));
        Until(() => type.GetField("_currentOutgoing", Flags)!.GetValue(main) is OutgoingMessage preview && preview.Id != draft.Id,
            "previous draft preview");
        // Change selection and issue Delete in the same UI turn, before its asynchronous preview.
        Select(drafts.FindIndex(row => row.Id == draft.Id));
        Forms.Form? editor = null;
        Forms.TreeNode? draftNode = null;
        var afterUnlock = new Stopwatch();
        try
        {
            if (compose)
            {
                var open = (Task)type.GetMethod("OpenSelectedMessageAsync", Flags)!.Invoke(main, null)!;
                Until(() => open.IsCompleted, "composer open");
                open.GetAwaiter().GetResult();
                editor = Forms.Application.OpenForms.Cast<Forms.Form>().Single(form => form.GetType().Name == "ComposeForm");
                var subject = (Forms.TextBox)editor.GetType().GetField("_subject", Flags)!.GetValue(editor)!;
                Require(subject.Text == draft.Subject, "wrong draft opened");
                subject.AppendText(" (unsaved change)");
            }
            using var busyArchive = scenario.Contains("-busy-") ? HoldUnrelatedArchive(services) : null;
            if (scenario.Contains("-preview-"))
            {
                // Commit on another connection while the selected row's preview is still posted.
                Require(services.Send.DiscardDraft(draft.Id), "fixture discard did not commit");
            }
            else
            {
                using var connection = new SqliteConnection($"Data Source={services.Paths.DatabasePath};Pooling=False");
                connection.Open();
                using var held = connection.BeginTransaction(deferred: false);
                bool answered = false;
                using var answer = new Forms.Timer { Interval = 20 };
                answer.Tick += (_, _) =>
                {
                    var dialog = FindWindow("#32770", editor?.Text ?? "Delete draft");
                    if (dialog == IntPtr.Zero) return;
                    GetWindowThreadProcessId(dialog, out var pid);
                    if (pid != Environment.ProcessId) return;
                    answered = true;
                    answer.Stop();
                    SendMessage(GetDlgItem(dialog, compose && !scenario.Contains("-save-") ? 7 : 6), 0xF5, IntPtr.Zero, IntPtr.Zero);
                };
                answer.Start();
                if (editor is not null) editor.Close();
                else
                {
                    var key = (Action?)type.GetMethod("MainShortcut", Flags)!.Invoke(main, [Forms.Keys.Delete]);
                    (key ?? throw new InvalidOperationException("Delete shortcut unavailable"))();
                }
                Until(() => answered, "discard confirmation");
                // A held writer must leave the list painted and the UI still processing events.
                var ticks = 0;
                using var heartbeat = new Forms.Timer { Interval = 35 };
                heartbeat.Tick += (_, _) => ticks++;
                heartbeat.Start();
                Until(() => ticks >= 3, "UI heartbeat during the draft write");
                Require(list.VirtualListSize == drafts.Count, "draft list cleared during pending write");
                var tree = (Forms.TreeView)type.GetField("_localTree", Flags)!.GetValue(main)!;
                draftNode = tree.SelectedNode ?? throw new InvalidOperationException("Drafts not selected");
                afterUnlock.Start();
                held.Rollback();
            }
            Until(() => editor is null || editor.IsDisposed, "composer close");
            if (compose)
            {
                var savedSubject = draft.Subject + (scenario.Contains("-save-") ? " (unsaved change)" : "");
                var reopenedDrafts = new MailkeepServices(services.Paths.Root).Database.ListDraftsInFolder(LocalFolderKinds.Drafts);
                Require(reopenedDrafts.Single(row => row.Id == draft.Id).Subject == savedSubject, "wrong persisted draft after close");
                Until(() => ((IReadOnlyList<object>)type.GetField("_rows", Flags)!.GetValue(main)!)
                    .OfType<OutgoingMessage>().Any(row => row.Id == draft.Id && row.Subject == savedSubject), "saved row in Drafts");
                Require(list.VirtualListSize == drafts.Count && reopenedDrafts.Count == drafts.Count, "draft count changed on close");
                if (screenshots is not null)
                {
                    Directory.CreateDirectory(screenshots);
                    using var shot = new System.Drawing.Bitmap(main.Width, main.Height);
                    main.DrawToBitmap(shot, main.ClientRectangle);
                    shot.Save(Path.Combine(screenshots, scenario + ".png"));
                }
                Console.WriteLine($"PASS {scenario}: visible and persisted draft retained under the same ID.");
                return;
            }
            Until(() => previewError || list.VirtualListSize == expected.Count, "draft to leave visible list");
            if (draftNode is not null)
            {
                Console.WriteLine($"Draft disappeared {afterUnlock.ElapsedMilliseconds} ms after the fixture writer released.");
                Require(draftNode.TreeView is not null, "discard rebuilt the folder tree");
            }
            Require(!previewError, "discarded draft opened a stale preview error dialog");
            Require(expected.SetEquals(((IReadOnlyList<object>)type.GetField("_rows", Flags)!.GetValue(main)!)
                .Cast<OutgoingMessage>().Select(row => row.Id)), "different draft disappeared from the list");
            Until(() => type.GetField("_currentOutgoing", Flags)!.GetValue(main) is OutgoingMessage current
                && expected.Contains(current.Id) && type.GetMethod("Current", Flags)!.Invoke(main, null) is OutgoingMessage selected
                && current.Id == selected.Id, "preview to follow the surviving selection");
            var reopened = new MailkeepServices(services.Paths.Root);
            Require(reopened.Database.GetOutgoing(draft.Id) is null
                && expected.SetEquals(reopened.Database.ListOutgoing().Select(row => row.Id)), "incorrect persisted deletion");
            Require(new OeDraftConversionReport(services.Paths).Run().Candidates.Length == 0, "converted original resurfaced");
            if (screenshots is not null)
            {
                Directory.CreateDirectory(screenshots);
                using var bitmap = new System.Drawing.Bitmap(main.Width, main.Height);
                main.DrawToBitmap(bitmap, main.ClientRectangle);
                bitmap.Save(Path.Combine(screenshots, scenario + ".png"));
            }
            Console.WriteLine($"PASS {scenario}: selected draft removed from list and reopened store, other drafts retained, UI responsive.");
        }
        finally { editor?.Dispose(); }
    }

    private static void CheckMultiple(Forms.Form main, Forms.ListView list, MailkeepServices services, string? screenshots)
    {
        var type = main.GetType();
        var rows = (IReadOnlyList<object>)type.GetField("_rows", Flags)!.GetValue(main)!;
        var drafts = rows.Cast<OutgoingMessage>().ToArray();
        Require(drafts.Length == 3, "bulk discard fixture must contain three drafts");
        var removed = drafts.Take(2).Select(draft => draft.Id).ToHashSet();
        var survivor = drafts[2].Id;
        list.Focus();
        list.SelectedIndices.Clear();
        list.SelectedIndices.Add(0);
        list.SelectedIndices.Add(1);
        var delete = (Forms.ToolStripButton)type.GetField("_delete", Flags)!.GetValue(main)!;
        Until(() => list.SelectedIndices.Count == 2 && delete.Enabled, "two-draft delete availability");

        var confirmations = 0;
        using var answer = new Forms.Timer { Interval = 20 };
        answer.Tick += (_, _) =>
        {
            var dialog = FindWindow("#32770", "Delete drafts");
            if (dialog == IntPtr.Zero) return;
            GetWindowThreadProcessId(dialog, out var pid);
            if (pid != Environment.ProcessId) return;
            confirmations++;
            answer.Stop();
            SendMessage(GetDlgItem(dialog, 6), 0xF5, IntPtr.Zero, IntPtr.Zero);
        };
        answer.Start();
        try
        {
            var key = (Action?)type.GetMethod("MainShortcut", Flags)!.Invoke(main, [Forms.Keys.Delete]);
            (key ?? throw new InvalidOperationException("Delete shortcut unavailable"))();
            Until(() => confirmations > 0, "bulk discard confirmation");
            Until(() => list.VirtualListSize == 1, "two drafts to leave the visible list");
        }
        finally { answer.Stop(); }

        Require(confirmations == 1, "bulk discard did not use exactly one confirmation");
        var visible = ((IReadOnlyList<object>)type.GetField("_rows", Flags)!.GetValue(main)!)
            .Cast<OutgoingMessage>().Select(draft => draft.Id).ToHashSet();
        Require(visible.Count == 1 && visible.Contains(survivor), "wrong draft remains in the visible list");
        var reopened = new MailkeepServices(services.Paths.Root);
        var persisted = reopened.Database.ListOutgoing().Select(draft => draft.Id).ToHashSet();
        Require(persisted.Count == 1 && persisted.Contains(survivor), "wrong draft remains in the reopened store");
        Require(removed.All(id => reopened.Database.GetOutgoing(id) is null), "a selected draft survived in the store");
        Until(() => list.SelectedIndices.Count == 1
            && type.GetField("_currentOutgoing", Flags)!.GetValue(main) is OutgoingMessage current
            && current.Id == survivor
            && type.GetMethod("Current", Flags)!.Invoke(main, null) is OutgoingMessage selected
            && selected.Id == survivor
            && ((Forms.Label)type.GetField("_subject", Flags)!.GetValue(main)!).Text == drafts[2].Subject,
            "preview to follow the surviving draft");
        if (screenshots is not null)
        {
            Directory.CreateDirectory(screenshots);
            using var bitmap = new System.Drawing.Bitmap(main.Width, main.Height);
            main.DrawToBitmap(bitmap, main.ClientRectangle);
            bitmap.Save(Path.Combine(screenshots, "draft-discard-multiple.png"));
        }
        Console.WriteLine("PASS draft-discard-multiple: two selected drafts removed with one confirmation; unselected draft retained in list and reopened store.");
    }

    // Model a slow, unrelated archive reference check while the actual draft database is writable.
    private static SqliteConnection HoldUnrelatedArchive(MailkeepServices services)
    {
        var location = Path.Combine(services.Paths.Root, "busy-test-archive");
        var file = Path.Combine(location, "other", FolderBundle.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using (var bundle = FolderBundle.Create(file, "Other", "local"))
            bundle.Add("Subject: unrelated\r\n\r\nFixture"u8.ToArray(), false, "other");
        ArchiveManifest.Register(location, file);
        new ArchiveStore(services.Paths).Add(location);
        using (var db = new SqliteConnection($"Data Source={services.Paths.DatabasePath};Pooling=False"))
        {
            db.Open();
            using var queue = db.CreateCommand();
            queue.CommandText = "INSERT INTO blob_gc_candidates(raw_path) VALUES($path)";
            queue.Parameters.AddWithValue("$path", services.Blobs.Put("Unreferenced fixture bytes"u8.ToArray()));
            queue.ExecuteNonQuery();
        }
        var locked = new SqliteConnection($"Data Source={file};Pooling=False");
        locked.Open();
        using var hold = locked.CreateCommand();
        hold.CommandText = "PRAGMA locking_mode=EXCLUSIVE; BEGIN EXCLUSIVE;";
        hold.ExecuteNonQuery();
        return locked;
    }

    private static void Until(Func<bool> done, string description)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            Require(clock.Elapsed < TimeSpan.FromSeconds(12), "Timed out waiting for " + description);
            Forms.Application.DoEvents();
            Thread.Sleep(10);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string className, string title);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("user32.dll")] private static extern IntPtr GetDlgItem(IntPtr window, int id);
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
