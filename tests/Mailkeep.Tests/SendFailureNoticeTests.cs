using Mailkeep.Infrastructure;
using Mailkeep.WinForms;

namespace Mailkeep.Tests;

public sealed class SendFailureNoticeTests
{
    [Fact]
    public async Task MultipleFailuresKeepRawTechnicalDetailsInLogOnly()
    {
        var root = Path.Combine(Path.GetTempPath(), "mailkeep-send-notice-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var raw = "An existing connection was forcibly closed by the remote host.\nSSL/TLS certificate checklist";
            var notice = await SendFailureNotice.CreateAsync(root,
                [new SendResult("first", false, raw), new SendResult("second", false, raw)]);
            Assert.Contains("2 messages could not be sent", notice.Message);
            Assert.Contains("still in Outbox", notice.Message);
            Assert.Contains("Send/Receive", notice.Message);
            Assert.DoesNotContain(raw, notice.Message);
            Assert.DoesNotContain("certificate", notice.Message);
            Assert.True(notice.LogWritten);
            Assert.Contains(notice.LogPath, notice.Message);
            var log = await File.ReadAllTextAsync(notice.LogPath);
            Assert.Contains("first: " + raw, log);
            Assert.Contains("second: " + raw, log);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task UnwritableLogDoesNotHideSendFailureOrClaimDetailsWereSaved()
    {
        var root = Path.GetTempFileName();
        try
        {
            var notice = await SendFailureNotice.CreateAsync(root, [new SendResult("first", false, "535 Authentication failed")]);
            Assert.False(notice.LogWritten);
            Assert.Contains("1 message could not be sent", notice.Message);
            Assert.Contains("still in Outbox", notice.Message);
            Assert.Contains("could not be written", notice.Message);
            Assert.DoesNotContain("have been saved", notice.Message);
            Assert.DoesNotContain("535", notice.Message);
        }
        finally { File.Delete(root); }
    }

    [Fact]
    public async Task UncertainFailureSaysItMayAlreadyHaveBeenSentAndWarnsAgainstResending()
    {
        var root = Path.Combine(Path.GetTempPath(), "mailkeep-send-notice-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var notice = await SendFailureNotice.CreateAsync(root,
                [new SendResult("first", false, "The connection failed while the message was being transmitted.", MayHaveBeenSent: true)]);
            Assert.Contains("may already have been sent", notice.Message);
            Assert.Contains("Mark as sent", notice.Message);
            Assert.Contains("Return to Outbox", notice.Message);
            Assert.DoesNotContain("Try Send/Receive again later", notice.Message);
            Assert.DoesNotContain("could not be sent", notice.Message);
            Assert.True(notice.LogWritten);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(1, 0, "Message not sent; kept in Outbox")]
    [InlineData(2, 0, "2 messages not sent; kept in Outbox")]
    [InlineData(0, 1, "Message may already have been sent; review needed")]
    [InlineData(0, 2, "2 messages may already have been sent; review needed")]
    [InlineData(2, 1, "2 not sent; 1 may already have been sent; review needed")]
    public void StatusLineSeparatesUnsentFromUncertain(int unsent, int uncertain, string status)
        => Assert.Equal(status, SendFailureNotice.Status(
        [
            .. Enumerable.Range(0, unsent).Select(i => new SendResult("u" + i, false, "refused")),
            .. Enumerable.Range(0, uncertain).Select(i => new SendResult("m" + i, false, "dropped", MayHaveBeenSent: true))
        ]));

    [Fact]
    public async Task MixedFailuresKeepTheDefiniteOnesInOutboxAndFlagTheUncertainOnes()
    {
        var root = Path.Combine(Path.GetTempPath(), "mailkeep-send-notice-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var notice = await SendFailureNotice.CreateAsync(root,
            [
                new SendResult("first", false, "535 Authentication failed"),
                new SendResult("second", false, "connection dropped", MayHaveBeenSent: true)
            ]);
            Assert.Contains("2 messages could not be sent; 1 of them may already have been sent", notice.Message);
            Assert.Contains("The rest are still in Outbox", notice.Message);
            Assert.Contains("Mark as sent", notice.Message);
            Assert.DoesNotContain("Try Send/Receive again later", notice.Message);
        }
        finally { Directory.Delete(root, true); }
    }
}
