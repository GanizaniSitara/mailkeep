using Mailkeep.Infrastructure;

namespace Mailkeep.WinForms;

internal sealed record SendFailureNotice(string Message, string LogPath, bool LogWritten)
{
    /// <summary>The one-line status bar summary, which must not claim an uncertain message stayed unsent.</summary>
    internal static string Status(IReadOnlyList<SendResult> failures)
    {
        var uncertain = failures.Count(result => result.MayHaveBeenSent);
        if (uncertain == 0)
            return failures.Count == 1 ? "Message not sent; kept in Outbox" : $"{failures.Count} messages not sent; kept in Outbox";
        if (uncertain < failures.Count)
            return $"{failures.Count - uncertain} not sent; {uncertain} may already have been sent; review needed";
        return failures.Count == 1 ? "Message may already have been sent; review needed"
            : $"{failures.Count} messages may already have been sent; review needed";
    }

    internal static async Task<SendFailureNotice> CreateAsync(string root, IReadOnlyList<SendResult> failures)
    {
        var logPath = Path.Combine(root, "errors.log");
        var details = string.Join(Environment.NewLine, failures.Select(result => $"{result.Id}: {result.Error}"));
        var written = false;
        try
        {
            await File.AppendAllTextAsync(logPath,
                $"{DateTimeOffset.Now:O} Sending queued messages: {failures.Count} failed{Environment.NewLine}{details}{Environment.NewLine}{Environment.NewLine}")
                .ConfigureAwait(false);
            written = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }

        var uncertain = failures.Count(result => result.MayHaveBeenSent);
        string message;
        if (uncertain == 0)
        {
            message = failures.Count == 1
                ? "1 message could not be sent.\n\nThe message is still in Outbox."
                : $"{failures.Count} messages could not be sent.\n\nThey are still in Outbox.";
            message += "\nTry Send/Receive again later.\n\n";
        }
        else
        {
            message = uncertain == failures.Count
                ? failures.Count == 1
                    ? "1 message may already have been sent."
                    : $"{failures.Count} messages may already have been sent."
                : $"{failures.Count} messages could not be sent; {uncertain} of them may already have been sent.\n\nThe rest are still in Outbox.";
            message += "\n\nDo not send again until each uncertain message is reviewed in the Outbox: Mark as sent, or Return to Outbox (which may send a duplicate).\n\n";
        }
        message += written
            ? "Technical details have been saved to:\n" + logPath
            : "Technical details could not be written to the error log.";
        return new(message, logPath, written);
    }
}
