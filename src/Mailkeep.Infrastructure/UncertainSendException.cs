namespace Mailkeep.Infrastructure;

/// <summary>The transport failed once the message may already have been transmitted, so the delivery
/// outcome is unknown: the recipient may already have the message, and retrying could deliver it twice.</summary>
public sealed class UncertainSendException : Exception
{
    public UncertainSendException(string message, Exception inner) : base(message, inner) { }
}
