using Mailkeep.Core;
using Mailkeep.Infrastructure;

namespace Mailkeep.Tests;

public sealed class DraftFilingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mailkeep-draft-filing-" + Guid.NewGuid().ToString("N"));
    private readonly MailkeepServices _services;
    public DraftFilingTests()
    {
        _services = new MailkeepServices(_root);
        _services.Database.Initialize();
        _services.Identities.Save([new SendingIdentity("fixture", null, "Fixture", "sender@example.invalid", null, true, "custom",
            new OutgoingServerSettings("127.0.0.1", 1), null, null, "fixture", SendingIdentityStates.Ready)]);
    }

    [Fact]
    public void UpgradeReturnsLegacyDraftToDraftsAndPreservesExactContents()
    {
        var attachment = Path.Combine(_root, "retained.txt");
        File.WriteAllText(attachment, "attachment bytes");
        var draft = _services.Send.SaveDraft("fixture", ["to@example.invalid"], "Draft", "Body", ["cc@example.invalid"], ["bcc@example.invalid"],
            attachmentPaths: [attachment], bodyHtml: "<p>HTML body</p>");
        var folder = _services.Database.CreateLocalFolder("My Stuff", null);
        // Simulate the placement table written by a previous Mailkeep version.
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + _services.Paths.DatabasePath))
        {
            c.Open();
            using var q = c.CreateCommand();
            q.CommandText = "DROP TRIGGER IF EXISTS native_draft_placement_guard; INSERT INTO draft_folders VALUES($id,$folder)";
            q.Parameters.AddWithValue("$id", draft.Id);
            q.Parameters.AddWithValue("$folder", folder.Key);
            q.ExecuteNonQuery();
        }
        var restarted = new MailkeepServices(_root);
        restarted.Database.Initialize();
        restarted.Database.Initialize(); // Repeat the upgrade.
        Assert.Empty(restarted.Database.ListDraftsInFolder(folder.Key));
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(draft),
            System.Text.Json.JsonSerializer.Serialize(Assert.Single(restarted.Database.ListDraftsInFolder(LocalFolderKinds.Drafts))));
        var edited = restarted.Send.SaveDraft("fixture", draft.To, "Edited", draft.BodyText, draft.Cc, draft.Bcc, draft.Id, bodyHtml: draft.BodyHtml);
        Assert.Equal(LocalFolderKinds.Drafts, restarted.Database.DraftFolder(draft.Id));
        Assert.Equal(draft.RawPath, edited.RawPath);
        Assert.Equal(draft.To, edited.To); Assert.Equal(draft.Cc, edited.Cc); Assert.Equal(draft.Bcc, edited.Bcc);
        Assert.Equal(draft.BodyHtml, edited.BodyHtml);
        Assert.Equal("attachment bytes", File.ReadAllText(restarted.Database.ExtractOutgoingAttachment(draft.Id, 0)));
        Assert.Null(restarted.Database.ClaimNextOutgoing());
        Assert.Empty(restarted.Database.ListOutgoing(OutgoingStates.Outbox));
        Assert.Equal(0, restarted.Database.MoveDrafts([draft.Id], LocalFolderKinds.Drafts));
        Assert.Empty(restarted.Database.ListDraftsInFolder(folder.Key));
        Assert.Single(restarted.Database.ListDraftsInFolder(LocalFolderKinds.Drafts));
    }

    [Fact]
    public async Task InvalidMixedSelectionRollsBackAndDraggingCannotQueueOrStealQueuedMail()
    {
        var first = Save(); var queued = Save();
        await _services.Send.QueueAsync(queued.Id);
        var folder = _services.Database.CreateLocalFolder("Filed", null);
        Assert.Throws<InvalidOperationException>(() => _services.Database.MoveDrafts([first.Id, queued.Id], folder.Key));
        Assert.Equal(LocalFolderKinds.Drafts, _services.Database.DraftFolder(first.Id));
        Assert.Throws<InvalidOperationException>(() => _services.Database.MoveDrafts([first.Id], LocalFolderKinds.Outbox));
        Assert.Throws<InvalidOperationException>(() => _services.Database.MoveDrafts([first.Id], "missing"));
        Assert.Equal(OutgoingStates.Draft, _services.Database.GetOutgoing(first.Id)!.Status);
        Assert.Equal(OutgoingStates.Outbox, _services.Database.GetOutgoing(queued.Id)!.Status);
    }

    [Fact]
    public async Task ExplicitQueueAndReturnToDraftResetPlacementWithoutSending()
    {
        var draft = Save(); var folder = _services.Database.CreateLocalFolder("Filed", null);
        Assert.Throws<InvalidOperationException>(() => _services.Database.MoveDrafts([draft.Id], folder.Key));
        await _services.Send.QueueAsync(draft.Id);
        Assert.Empty(_services.Database.ListDraftsInFolder(folder.Key));
        var returned = _services.Send.ReturnToDraft(draft.Id);
        Assert.Equal(OutgoingStates.Draft, returned.Status);
        Assert.Single(_services.Database.ListDraftsInFolder(LocalFolderKinds.Drafts));
        Assert.Null(_services.Database.ClaimNextOutgoing());
    }

    [Fact]
    public void RejectsPlacementEvenFromOlderClientsAndFolderDeletionPreservesDraft()
    {
        var draft = Save(); var folder = _services.Database.CreateLocalFolder("Filed", null);
        using var c = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + _services.Paths.DatabasePath);
        c.Open();
        using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO draft_folders VALUES($id,$folder)";
        q.Parameters.AddWithValue("$id", draft.Id);
        q.Parameters.AddWithValue("$folder", folder.Key);
        Assert.Contains("Drafts", Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => q.ExecuteNonQuery()).Message);
        _services.Database.DeleteLocalFolder(folder.Key);
        Assert.Equal(draft.Id, Assert.Single(_services.Database.ListDraftsInFolder(LocalFolderKinds.Drafts)).Id);
        Assert.DoesNotContain(_services.Database.ListLocalFolders(), row => row.Key == folder.Key);
    }

    private OutgoingMessage Save() => _services.Send.SaveDraft("fixture", ["to@example.invalid"], "Draft", "Body");
    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(_root, true); }
}
