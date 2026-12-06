using System.Diagnostics;
using System.Reflection;
using Mailkeep.Core;
using Mailkeep.Infrastructure;
using Forms = System.Windows.Forms;

/// <summary>File a saved draft while a writer holds the store and verify the ordinary message after commit.</summary>
internal static class DraftDragSmoke
{
    internal static void Run(string app, string root, MailkeepServices services, string? screenshots, bool physical = false, bool converted = false)
    {
        var folder = services.Database.CreateLocalFolder("My Stuff", null);
        var attachment = Path.Combine(root, "retained-draft.txt");
        File.WriteAllText(attachment, "retained draft attachment");
        var draft = services.Send.SaveDraft("fixture-3", ["recipient@example.invalid"], "Filed editable draft", "Unsent retained body",
            attachmentPaths: [attachment], bodyHtml: "<p>Unsent retained body</p>");
        if (converted)
        {
            using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={services.Paths.DatabasePath};Pooling=False");
            c.Open();
            object[] Read(string table)
            {
                using var q = c.CreateCommand(); q.CommandText = "SELECT * FROM " + table;
                using var rows = q.ExecuteReader();
                var values = new List<object>();
                while (rows.Read()) values.Add(Enumerable.Range(0, rows.FieldCount).ToDictionary(rows.GetName, i => rows.IsDBNull(i) ? null : rows.GetValue(i)));
                return values.ToArray();
            }
            var hierarchy = System.Text.Json.JsonSerializer.Serialize(new { local_folders = Read("local_folders"), archive_folders = Read("archive_folders") });
            var uuid = Guid.NewGuid().ToString("N");
            FolderBundle.WriteBulk(Path.Combine(root, "bound-folders", uuid, FolderBundle.FileName), uuid,
                new("live", "", folder.Key, hierarchy, Logical: true), []);
            services.Database.FolderStorage.RebuildProjection();
        }
        services.Database.SetSetting("sync.auto", "off");
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                Forms.Application.SetUnhandledExceptionMode(Forms.UnhandledExceptionMode.ThrowException);
                Forms.WindowsFormsSynchronizationContext.AutoInstall = false;
                SynchronizationContext.SetSynchronizationContext(new Forms.WindowsFormsSynchronizationContext());
                var directory = Path.GetDirectoryName(Path.GetFullPath(app))!;
                var loader = Path.Combine(directory, "WebView2Loader.dll");
                if (!File.Exists(loader)) loader = Path.Combine(directory, "runtimes", "win-x64", "native", "WebView2Loader.dll");
                System.Runtime.InteropServices.NativeLibrary.Load(loader);
                var assembly = Assembly.LoadFrom(Path.Combine(directory, "Mailkeep.WinForms.dll"));
                var type = assembly.GetType("Mailkeep.WinForms.MainForm", true)!;
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                using var main = (Forms.Form)Activator.CreateInstance(type, [root])!;
                main.Show();
                Until(() => (bool)type.GetField("_ready", flags)!.GetValue(main)!);
                Forms.Form? find = null;
                if (converted)
                {
                    find = (Forms.Form)type.GetMethod("FindForm", flags)!.Invoke(main, [])!;
                    find.Show();
                }
                var tree = (Forms.TreeView)type.GetField("_localTree", flags)!.GetValue(main)!;
                var list = (Forms.ListView)type.GetField("_messages", flags)!.GetValue(main)!;
                Forms.TreeNode Node(string key) => Walk(tree.Nodes).Single(node => node.Name == "LocalFolder:" + key);
                tree.SelectedNode = Node(LocalFolderKinds.Drafts);
                Until(() => list.VirtualListSize == 1 && ((IEnumerable<object>)type.GetField("_rows", flags)!.GetValue(main)!)
                    .SingleOrDefault() is OutgoingMessage { Status: OutgoingStates.Draft });
                list.Items[0].Selected = true;
                Until(() => ((Forms.ToolStripItem)type.GetField("_move", flags)!.GetValue(main)!).Enabled);
                Drop(LocalFolderKinds.Drafts, false);
                Drop(LocalFolderKinds.Outbox, false);
                var destination = converted ? folder.Key : LocalFolderKinds.Inbox;
                var edit = (Task)type.GetMethod("EditDraftAsync", flags)!.Invoke(main, [draft])!;
                Until(() => edit.IsCompleted);
                edit.GetAwaiter().GetResult();
                var editor = Forms.Application.OpenForms.Cast<Forms.Form>().Single(form => form.GetType().Name == "ComposeForm");
                Drop(destination, true);
                var status = (Forms.ToolStripStatusLabel)type.GetField("_status", flags)!.GetValue(main)!;
                Until(() => status.Text == "Close the open draft editor before filing.");
                Check(services.Database.GetOutgoing(draft.Id)?.Status == OutgoingStates.Draft, "Filing consumed an open draft.");
                // Close the unmodified fixture editor without saving a new revision.
                editor.DialogResult = Forms.DialogResult.OK;
                editor.Close();
                Until(() => editor.IsDisposed);
                Until(() => list.VirtualListSize == 1);
                list.Items[0].Selected = true;
                var node = Node(destination);
                using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={services.Paths.DatabasePath};Pooling=False"))
                {
                    db.Open();
                    using var writer = db.BeginTransaction();
                    if (physical)
                    {
                        Check(Mailkeep.WinForms.UiSmokeAccess.IsInsidersFixture(app), "Physical drag requires the disposable VM.");
                        var area = Forms.Screen.PrimaryScreen!.WorkingArea;
                        var width = Math.Min(1000, area.Width);
                        main.Bounds = new System.Drawing.Rectangle(area.Right - width, area.Top, width, Math.Min(800, area.Height));
                        tree.TopNode = tree.Nodes[0];
                        node.EnsureVisible();
                        Forms.Application.DoEvents();
                        var start = list.PointToScreen(new System.Drawing.Point(25, list.Items[0].Bounds.Top + list.Items[0].Bounds.Height / 2));
                        var end = tree.PointToScreen(new System.Drawing.Point(node.Bounds.Left + 10, node.Bounds.Top + node.Bounds.Height / 2));
                        var gesture = DragEventSmoke.DragBetween(main, start, end);
                        Until(() => gesture.IsCompleted);
                        gesture.GetAwaiter().GetResult();
                    }
                    else Drop(destination, true);
                    var filing = (Task)type.GetField("_filing", flags)!.GetValue(main)!;
                    Check(!filing.IsCompleted, "Drop did not start filing against the held writer.");
                    var opening = (Task)type.GetMethod("EditDraftAsync", flags)!.Invoke(main, [draft])!;
                    Check(opening.IsCompletedSuccessfully && !Forms.Application.OpenForms.Cast<Forms.Form>().Any(f => f.GetType().Name == "ComposeForm"),
                        "Opened a stale editor while the draft was being filed.");
                    var ticks = 0;
                    using var timer = new Forms.Timer { Interval = 30 };
                    timer.Tick += (_, _) => ticks++;
                    timer.Start();
                    Until(() => ticks >= 4);
                    Check(list.VirtualListSize == 1 && !filing.IsCompleted, "Draft disappeared before the write committed.");
                    writer.Rollback();
                }
                Until(() => list.VirtualListSize == 0);
                tree.SelectedNode = Node(destination);
                Until(() => ((IEnumerable<object>)type.GetField("_rows", flags)!.GetValue(main)!)
                    .OfType<MessageSummary>().Any(message => message.Subject == draft.Subject && message.IsLocalStoredCopy));
                var row = services.Database.ListMessages().Single(message => message.Subject == draft.Subject);
                var content = services.Database.GetMessage(row.Id)!;
                Check(content.BodyText.TrimEnd() == draft.BodyText && content.BodyHtml?.TrimEnd() == draft.BodyHtml,
                    "Filed message lost its saved text or HTML.");
                var index = Enumerable.Range(0, list.VirtualListSize).Single(i => list.Items[i].Tag is MessageSummary m && m.Id == row.Id);
                list.Items[index].Selected = true;
                Until(() => ((Forms.Label)type.GetField("_subject", flags)!.GetValue(main)!).Text == draft.Subject);
                Check(row.Folder == destination && row.AttachmentCount == 1 && services.Database.GetOutgoing(draft.Id) is null
                    && services.Database.ClaimNextOutgoing() is null, "Filed message, draft or queue state incorrect.");
                find?.Close();
                main.BringToFront();
                main.Refresh();
                Forms.Application.DoEvents();
                if (screenshots is not null)
                {
                    Directory.CreateDirectory(screenshots);
                    using var bitmap = new System.Drawing.Bitmap(main.Width, main.Height);
                    using (var graphics = System.Drawing.Graphics.FromImage(bitmap)) graphics.CopyFromScreen(main.Location, System.Drawing.Point.Empty, bitmap.Size);
                    bitmap.Save(Path.Combine(screenshots, converted ? "filed-draft-folder.png" : "filed-draft-inbox.png"));
                }
                Console.WriteLine("PASS draft filing, responsive while held, attachment retained, Outbox empty, physical=" + physical + " converted=" + converted);

                void Drop(string key, bool accepted)
                {
                    var node = Node(key); node.EnsureVisible();
                    var point = tree.PointToScreen(new System.Drawing.Point(node.Bounds.Left + 8, node.Bounds.Top + node.Bounds.Height / 2));
                    var data = new Forms.DataObject(); data.SetData(typeof(OutgoingMessage[]), new[] { draft });
                    var args = new Forms.DragEventArgs(data, 1, point.X, point.Y, Forms.DragDropEffects.Move, Forms.DragDropEffects.None);
                    typeof(Forms.Control).GetMethod("OnDragOver", flags)!.Invoke(tree, [args]);
                    Check(args.Effect == (accepted ? Forms.DragDropEffects.Move : Forms.DragDropEffects.None), "unexpected draft drop effect for " + key);
                    typeof(Forms.Control).GetMethod("OnDragDrop", flags)!.Invoke(tree, [args]);
                    Forms.Application.DoEvents();
                }
                void Until(Func<bool> condition)
                {
                    var clock = Stopwatch.StartNew();
                    while (!condition()) { Check(clock.ElapsedMilliseconds < (physical ? 120000 : 20000), "draft drag fixture timed out"); Forms.Application.DoEvents(); Thread.Sleep(10); }
                }
            }
            catch (Exception error) { failure = error; }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        Check(thread.Join(TimeSpan.FromSeconds(physical ? 180 : 75)), "draft drag fixture timed out");
        if (failure is not null) throw new InvalidOperationException("Draft drag UI failed", failure);
    }
    private static IEnumerable<Forms.TreeNode> Walk(Forms.TreeNodeCollection nodes)
    {
        foreach (Forms.TreeNode node in nodes) { yield return node; foreach (var child in Walk(node.Nodes)) yield return child; }
    }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
