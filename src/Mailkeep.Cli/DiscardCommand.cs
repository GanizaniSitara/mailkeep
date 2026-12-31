using Mailkeep.Core;
using Mailkeep.Infrastructure;

namespace Mailkeep.Cli;

internal static class DiscardCommand
{
    public static object Run(MailkeepServices services, string[] args)
    {
        var ids = args.Skip(1)
            .Where(value => !value.Equals("--execute", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ids.Length == 0) throw new ArgumentException("discard requires a draft id.");
        if (ids.Any(value => string.IsNullOrWhiteSpace(value) || value.StartsWith('-')))
            throw new ArgumentException("discard accepts one or more draft ids and --execute.");

        var drafts = ids.Select(id => services.Database.GetOutgoing(id)
            ?? throw new KeyNotFoundException("Draft not found.")).ToArray();
        if (drafts.Any(draft => draft.Status != OutgoingStates.Draft))
            throw new InvalidOperationException("Only a draft can be discarded.");
        if (!args.Contains("--execute", StringComparer.OrdinalIgnoreCase))
        {
            if (ids.Length == 1) return new { ExecuteRequired = true, Draft = drafts[0] };
            return new { ExecuteRequired = true, Drafts = drafts };
        }

        var discarded = services.Send.DiscardDrafts(ids);
        // Keep the original single-draft JSON contract for existing scripts.
        if (ids.Length == 1) return new { Discarded = discarded == 1, Id = ids[0] };
        return new { Discarded = discarded, RequestedIds = ids };
    }
}
