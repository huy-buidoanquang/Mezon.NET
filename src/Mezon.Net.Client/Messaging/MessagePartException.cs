using System;
using System.Collections.Generic;
using Mezon.Net.Core;
using Mezon.Net.Models;

namespace Mezon.Net.Client;

/// <summary>
/// A long message was sent in parts and one of them failed. The parts after it were not sent.
/// </summary>
public sealed class MessagePartException : MezonException
{
    internal MessagePartException(int partCount, IReadOnlyList<ChannelMessageAckResponse> sentParts, Exception innerException)
        : base($"Message part {sentParts.Count + 1} of {partCount} was not sent: {innerException.Message}", innerException)
    {
        SentParts = sentParts;
    }

    /// <summary>The parts that are in the channel, in order.</summary>
    public IReadOnlyList<ChannelMessageAckResponse> SentParts { get; }
}
