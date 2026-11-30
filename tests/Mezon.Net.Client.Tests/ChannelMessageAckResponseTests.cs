using Mezon.Net.Client.Messaging;
using Mezon.Net.Internal.Api;
using Mezon.Net.Internal.Realtime;
using Mezon.Net.Models;
using Xunit;

namespace Mezon.Net.Client.Tests;

public sealed class ChannelMessageAckResponseTests
{
    [Fact]
    public void Default_response_has_safe_scalar_values()
    {
        var response = default(ChannelMessageAckResponse);

        Assert.Equal(0L, response.ChannelId);
        Assert.Equal(0L, response.MessageId);
        Assert.Equal(0, response.Code);
        Assert.Equal(string.Empty, response.Username);
        Assert.Equal(0U, response.CreateTimeSeconds);
        Assert.Equal(0U, response.UpdateTimeSeconds);
        Assert.False(response.Persistent);
        Assert.Equal(string.Empty, response.ClanLogo);
        Assert.Equal(string.Empty, response.CategoryName);
    }

    [Fact]
    public void ToChannelMessageAckResponse_reads_channel_message_ack()
    {
        var envelope = new Envelope
        {
            ChannelMessageAck = new ChannelMessageAck
            {
                ChannelId = 10,
                MessageId = 20,
                Code = 12,
                Username = "bot",
                CreateTimeSeconds = 100,
                UpdateTimeSeconds = 101,
                Persistent = true,
                ClanLogo = "logo",
                CategoryName = "cat",
            },
        };

        var response = MessageSendHelper.ToChannelMessageAckResponse(envelope);

        Assert.Equal(10L, response.ChannelId);
        Assert.Equal(20L, response.MessageId);
        Assert.Equal(12, response.Code);
        Assert.Equal("bot", response.Username);
        Assert.Equal(100U, response.CreateTimeSeconds);
        Assert.Equal(101U, response.UpdateTimeSeconds);
        Assert.True(response.Persistent);
        Assert.Equal("logo", response.ClanLogo);
        Assert.Equal("cat", response.CategoryName);
    }

    [Fact]
    public void ToChannelMessageAckResponse_falls_back_to_channel_message_echo()
    {
        var envelope = new Envelope
        {
            ChannelMessage = new ChannelMessage
            {
                ChannelId = 11,
                MessageId = 22,
                Code = 12,
                Username = "bot",
                CreateTimeSeconds = 200,
                UpdateTimeSeconds = 201,
                ClanLogo = "logo2",
                CategoryName = "cat2",
            },
        };

        var response = MessageSendHelper.ToChannelMessageAckResponse(envelope);

        Assert.Equal(11L, response.ChannelId);
        Assert.Equal(22L, response.MessageId);
        Assert.Equal(12, response.Code);
        Assert.Equal("bot", response.Username);
        Assert.Equal(200U, response.CreateTimeSeconds);
        Assert.Equal(201U, response.UpdateTimeSeconds);
        Assert.False(response.Persistent);
        Assert.Equal("logo2", response.ClanLogo);
        Assert.Equal("cat2", response.CategoryName);
    }

    [Fact]
    public void ToChannelMessageAckResponse_returns_default_for_empty_or_null_envelope()
    {
        Assert.Equal(0L, MessageSendHelper.ToChannelMessageAckResponse(null).MessageId);
        Assert.Equal(0L, MessageSendHelper.ToChannelMessageAckResponse(new Envelope()).MessageId);
    }
}
