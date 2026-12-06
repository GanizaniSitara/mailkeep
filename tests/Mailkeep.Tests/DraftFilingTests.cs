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
    public void FilingSavesAnOrdinaryMessageWithRecipientsBodiesAndSnapshottedAttachments()
    {
        var attachment = Path.Combine(_root, "note.txt");
        File.WriteAllText(attachment, "attachment bytes");
        var draft = _services.Send.SaveDraft("fixture", ["to@example.invalid"], "Subject", "plain text",
            ["cc@example.invalid"], ["bcc@example.invalid"], attachmentPaths: [attachment], bodyHtml: "<p>formatted</p>");
        File.Delete(attachment);
        Assert.Equal(1, _services.Send.FileDrafts([draft.Id], LocalFolderKinds.Inbox));
        Assert.Throws<InvalidOperationException>(() => _services.Send.FileDrafts([draft.Id], LocalFolderKinds.Inbox));
        var row = Assert.Single(_services.Database.ListMessages());
        Assert.True(row.IsLocalStoredCopy);
        Assert.Equal(LocalFolderKinds.Inbox, row.Folder);
        using var mime = MimeKit.MimeMessage.Load(_services.Database.GetMessage(row.Id)!.RawPath!);
        Assert.Equal("Subject", mime.Subject);
        Assert.Equal("sender@example.invalid", mime.From.Mailboxes.Single().Address);
        Assert.Equal("to@example.invalid", mime.To.Mailboxes.Single().Address);
        Assert.Equal("cc@example.invalid", mime.Cc.Mailboxes.Single().Address);
        Assert.Equal("bcc@example.invalid", mime.Bcc.Mailboxes.Single().Address);
        Assert.Equal("plain text", mime.TextBody!.TrimEnd());
        Assert.Equal("<p>formatted</p>", mime.HtmlBody!.TrimEnd());
        var part = Assert.IsAssignableFrom<MimeKit.MimePart>(Assert.Single(mime.Attachments));
        Assert.Equal("note.txt", part.FileName);
        using var bytes = new MemoryStream();
        part.Content!.DecodeTo(bytes);
        Assert.Equal("attachment bytes", System.Text.Encoding.UTF8.GetString(bytes.ToArray()));
        Assert.Null(_services.Database.GetOutgoing(draft.Id));
        Assert.Empty(_services.Database.ListOutbox(10));
    }

    [Fact]
    public void APersonalNoteCanBeFiledWithoutRecipientsOrAReadySender()
    {
        var draft = _services.Send.SaveDraft("fixture", [], "Personal note", "Remember this");
        _services.Identities.Update("fixture", identity => identity with { Status = SendingIdentityStates.NeedsAuthorization });
        Assert.Equal(1, _services.Send.FileDrafts([draft.Id], LocalFolderKinds.Inbox));
        var filed = Assert.Single(_services.Database.ListMessages());
        using var mime = MimeKit.MimeMessage.Load(_services.Database.GetMessage(filed.Id)!.RawPath!);
        Assert.Empty(mime.To);
        Assert.Equal("Remember this", mime.TextBody!.TrimEnd());
        Assert.Empty(_services.Database.ListOutbox(10));
    }

    [Fact]
    public async Task FilingRollsBackTheWholeSelectionAndKeepsQueuedMailIntact()
    {
        var draft = Save();
        var queued = Save();
        await _services.Send.QueueAsync(queued.Id);
        Assert.Throws<InvalidOperationException>(() => _services.Send.FileDrafts([draft.Id, queued.Id], LocalFolderKinds.Inbox));
        Assert.Throws<InvalidOperationException>(() => _services.Send.FileDrafts([draft.Id], LocalFolderKinds.Outbox));
        Assert.Throws<InvalidOperationException>(() => _services.Send.FileDrafts([draft.Id], LocalFolderKinds.Drafts));
        Assert.Throws<KeyNotFoundException>(() => _services.Send.FileDrafts([draft.Id], "missing folder"));
        Assert.Empty(_services.Database.ListMessages());
        Assert.Equal(draft.Id, Assert.Single(_services.Database.ListDraftsInFolder(LocalFolderKinds.Drafts)).Id);
        Assert.Equal(OutgoingStates.Outbox, _services.Database.GetOutgoing(queued.Id)!.Status);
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
