using System.Text.Json;
using Mailkeep.Cli;
using Mailkeep.Core;
using Mailkeep.Infrastructure;

namespace Mailkeep.Tests;

public sealed class DraftDiscardCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mailkeep-tests", Guid.NewGuid().ToString("N"));
    private readonly MailkeepServices _services;

    public DraftDiscardCommandTests()
    {
        Directory.CreateDirectory(_root);
        _services = new MailkeepServices(_root);
        _services.Database.Initialize();
        _services.Identities.Save([new SendingIdentity("fixture", null, "Fixture", "sender@example.com", null, true, "custom",
            new OutgoingServerSettings("localhost", 1), null, null, "fixture", SendingIdentityStates.Ready)]);
    }

    [Fact]
    public void SingleDraftPreviewAndExecuteKeepOriginalJsonShape()
    {
        var draft = Save("One");
        var preview = Json(DiscardCommand.Run(_services, ["discard", draft.Id]));
        Assert.Contains("\"execute_required\":true", preview);
        Assert.Contains("\"draft\":", preview);
        Assert.DoesNotContain("\"drafts\":", preview);
        Assert.NotNull(_services.Database.GetOutgoing(draft.Id));

        var executed = Json(DiscardCommand.Run(_services, ["discard", draft.Id, "--execute"]));
        Assert.Contains("\"discarded\":true", executed);
        Assert.Contains($"\"id\":\"{draft.Id}\"", executed);
        Assert.DoesNotContain("\"requested_ids\"", executed);
        Assert.Null(_services.Database.GetOutgoing(draft.Id));
    }

    [Fact]
    public void MultipleDraftsPreviewThenExecuteTogether()
    {
        var first = Save("First");
        var second = Save("Second");
        var preview = Json(DiscardCommand.Run(_services, ["discard", first.Id, second.Id]));
        Assert.Contains("\"execute_required\":true", preview);
        Assert.Contains("\"drafts\":", preview);
        Assert.NotNull(_services.Database.GetOutgoing(first.Id));
        Assert.NotNull(_services.Database.GetOutgoing(second.Id));

        var executed = Json(DiscardCommand.Run(_services,
            ["discard", first.Id, second.Id, first.Id, "--execute"]));
        Assert.Contains("\"discarded\":2", executed);
        Assert.Contains("\"requested_ids\":", executed);
        Assert.Null(_services.Database.GetOutgoing(first.Id));
        Assert.Null(_services.Database.GetOutgoing(second.Id));
    }

    [Fact]
    public async Task InvalidSelectionDeletesNothing()
    {
        var draft = Save("Draft");
        var queued = Save("Queued");
        await _services.Send.QueueAsync(queued.Id);

        Assert.Throws<InvalidOperationException>(() => DiscardCommand.Run(_services,
            ["discard", draft.Id, queued.Id, "--execute"]));
        Assert.NotNull(_services.Database.GetOutgoing(draft.Id));
        Assert.Equal(OutgoingStates.Outbox, _services.Database.GetOutgoing(queued.Id)?.Status);

        Assert.Throws<KeyNotFoundException>(() => DiscardCommand.Run(_services,
            ["discard", draft.Id, "missing", "--execute"]));
        Assert.Throws<ArgumentException>(() => DiscardCommand.Run(_services,
            ["discard", draft.Id, "--bogus", "--execute"]));
        Assert.NotNull(_services.Database.GetOutgoing(draft.Id));
    }

    private OutgoingMessage Save(string subject)
        => _services.Send.SaveDraft("fixture", ["recipient@example.com"], subject, "Body");

    private static string Json(object value)
        => JsonSerializer.Serialize(value, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
