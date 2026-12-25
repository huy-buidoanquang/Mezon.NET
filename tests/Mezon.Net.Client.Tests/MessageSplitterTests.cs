using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Mezon.Net.Client.Messaging;
using Mezon.Net.Core;
using Mezon.Net.Internal.Api;
using Mezon.Net.Internal.Realtime;

namespace Mezon.Net.Client.Tests;

public sealed class MessageSplitterTests
{
    private const long HereId = 1775731111020111321;

    private static string Vietnamese(int length)
        => string.Concat(Enumerable.Repeat("Tiếng Việt có dấu ở nhiều chữ, đặt lịch họp ngày mười hai. ", length / 50 + 1)).Substring(0, length);

    private static ChannelMessageSend Message(JsonObject content) => new() { ChannelId = 2, Content = MessageContentCodec.Write(content) };

    private static ChannelMessageSend Message(string text) => Message(new JsonObject { ["t"] = text });

    private static JsonObject Content(ChannelMessageSend part) => JsonNode.Parse(part.Content)!.AsObject();

    private static string Text(ChannelMessageSend part) => (string)Content(part)["t"]!;

    private static JsonObject Token(int start, int end, string? type = null)
        => type == null ? new JsonObject { ["s"] = start, ["e"] = end } : new JsonObject { ["type"] = type, ["s"] = start, ["e"] = end };

    [Fact]
    public void Text_that_fits_in_one_part_is_left_alone()
    {
        var message = Message(Vietnamese(2000));

        Assert.Same(message, Assert.Single(MessageSplitter.Split(message)));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"embed\":[]}")]
    public void Content_without_text_is_left_alone(string content)
    {
        var message = new ChannelMessageSend { Content = content };

        Assert.Same(message, Assert.Single(MessageSplitter.Split(message)));
    }

    [Fact]
    public void Long_text_is_cut_at_spaces_and_every_part_stays_within_the_budget()
    {
        var text = Vietnamese(9000).Trim();

        var parts = MessageSplitter.Split(Message(text));

        Assert.Equal(text, string.Join(" ", parts.Select(Text)));
        Assert.All(parts, part => Assert.True(Encoding.UTF8.GetByteCount(part.Content) <= MessageSplitter.MaxPartBytes));
        Assert.All(parts, part => Assert.Equal(2, part.ChannelId));
        Assert.Equal(5, parts.Count);
    }

    [Fact]
    public void Blank_line_comes_before_line_break_and_line_break_before_space()
    {
        var blankLine = $"{new string('a', 1500)}\n\n{new string('b', 700)}\n{new string('c', 700)} {new string('d', 700)}";
        var lineBreak = $"{new string('a', 1500)}\r\n{new string('b', 700)} {new string('c', 1500)}";

        Assert.Equal(new string('a', 1500), Text(MessageSplitter.Split(Message(blankLine))[0]));
        Assert.Equal(new string('a', 1500), Text(MessageSplitter.Split(Message(lineBreak))[0]));
    }

    [Fact]
    public void Emoji_made_of_several_characters_is_never_cut()
    {
        const string family = "👨‍👩‍👧‍👦";
        var text = string.Concat(Enumerable.Repeat(family, 500));

        var parts = MessageSplitter.Split(Message(text));

        Assert.True(parts.Count > 1);
        Assert.Equal(text, string.Concat(parts.Select(Text)));
        Assert.All(parts, part => Assert.Equal(0, Text(part).Length % family.Length));
    }

    [Fact]
    public void Tokens_and_mentions_stay_whole_and_point_to_the_same_text()
    {
        var head = Vietnamese(2140) + " ";
        const string name = "@Nguyễn Văn Anh và rất nhiều tên khác nữa";
        var link = "https://example.com/" + new string('p', 80);
        var text = $"{head}{name} {link} {Vietnamese(1500)}";
        var message = Message(new JsonObject
        {
            ["t"] = text,
            ["lk"] = new JsonArray(Token(head.Length + name.Length + 1, head.Length + name.Length + 1 + link.Length)),
        });
        message.Mentions.Add(new MessageMention { UserId = 7, S = head.Length, E = head.Length + name.Length });

        var parts = MessageSplitter.Split(message);

        var holder = Assert.Single(parts, part => part.Mentions.Count > 0);
        var mention = holder.Mentions[0];
        Assert.Equal(name, Text(holder)[mention.S..mention.E]);
        var linkHolder = Assert.Single(parts, part => Content(part)["lk"] is not null);
        var token = Content(linkHolder)["lk"]![0]!;
        Assert.Equal(link, Text(linkHolder)[(int)token["s"]!..(int)token["e"]!]);
        Assert.Equal(head.Length, message.Mentions[0].S);
    }

    [Theory]
    [InlineData("mk", "pre")]
    [InlineData("bm", null)]
    public void Styles_are_cut_together_with_the_text(string key, string? type)
    {
        var text = Vietnamese(5000).Trim();

        var parts = MessageSplitter.Split(Message(new JsonObject { ["t"] = text, [key] = new JsonArray(Token(0, text.Length, type)) }));

        Assert.True(parts.Count > 1);
        Assert.All(parts, part =>
        {
            var style = Assert.Single(Content(part)[key]!.AsArray())!;
            Assert.Equal(0, (int)style["s"]!);
            Assert.Equal(Text(part).Length, (int)style["e"]!);
            Assert.Equal(type, (string?)style["type"]);
        });
    }

    [Fact]
    public async Task Overlapping_tokens_longer_than_a_part_do_not_hang()
    {
        var link = "https://example.com/" + new string('x', 3500);
        var text = $"{link} label and the rest. {Vietnamese(1000)}";
        var message = Message(new JsonObject
        {
            ["t"] = text,
            ["lk"] = new JsonArray(Token(0, link.Length)),
            ["vk"] = new JsonArray(Token(link.Length - 10, link.Length + 6)),
        });

        var parts = await Task.Run(() => MessageSplitter.Split(message)).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(text, string.Concat(parts.Select(Text)));
        Assert.Equal(link + " label", Text(parts[0]));
    }

    [Fact]
    public void Embed_and_quote_go_first_and_files_go_last()
    {
        var message = Message(new JsonObject
        {
            ["t"] = Vietnamese(5000),
            ["embed"] = new JsonArray(new JsonObject { ["title"] = "Báo cáo" }),
            ["presign_finish"] = new JsonArray("key"),
            ["future"] = null,
        });
        message.References.Add(new MessageRef { MessageRefId = 5 });
        message.Attachments.Add(new MessageAttachment { Url = "https://example.com/a.png" });

        var parts = MessageSplitter.Split(message);

        Assert.Equal(3, parts.Count);
        Assert.Equal(new[] { true, false, false }, parts.Select(part => Content(part).ContainsKey("embed")));
        Assert.Equal(new[] { true, false, false }, parts.Select(part => Content(part).ContainsKey("future")));
        Assert.Equal(new[] { false, false, true }, parts.Select(part => Content(part).ContainsKey("presign_finish")));
        Assert.Equal(new[] { 1, 0, 0 }, parts.Select(part => part.References.Count));
        Assert.Equal(new[] { 0, 0, 1 }, parts.Select(part => part.Attachments.Count));
    }

    [Fact]
    public void Mention_everyone_follows_the_here_mention_or_the_first_part()
    {
        var text = Vietnamese(5000);
        var plain = Message(text);
        plain.MentionEveryone = true;
        var here = plain.Clone();
        here.Mentions.Add(new MessageMention { UserId = HereId, S = 4900, E = 4905 });

        Assert.Equal(new[] { true, false, false }, MessageSplitter.Split(plain).Select(part => part.MentionEveryone));
        Assert.Equal(new[] { false, false, true }, MessageSplitter.Split(here).Select(part => part.MentionEveryone));
    }

    [Fact]
    public void Text_above_12288_characters_is_refused()
    {
        Assert.NotEmpty(MessageSplitter.Split(Message(new string('a', 12288))));

        var failure = Assert.Throws<NetworkTransportPayloadTooLargeException>(() => MessageSplitter.Split(Message(new string('a', 12289))));

        Assert.Contains("12289 characters", failure.Message);
    }

    [Theory]
    [InlineData("{\"t\":\"short\",\"mk\":[]}", "{\"t\":\"short\"}")]
    [InlineData("{\"embed\":[{\"title\":\"x\"}]}", "{\"t\":\"\",\"embed\":[]}")]
    [InlineData("not json", "not json")]
    public void Quote_keeps_only_its_text(string quote, string expected)
        => Assert.Equal(expected, MessageSplitter.ShortenQuote(quote));

    [Fact]
    public void Long_quote_keeps_100_characters()
    {
        var quote = MessageSplitter.ShortenQuote(MessageContentCodec.WriteText("👍" + Vietnamese(500)));

        Assert.Equal("👍" + Vietnamese(99) + "…", (string)JsonNode.Parse(quote)!["t"]!);
    }

    [Fact]
    public void Random_messages_keep_all_text_and_never_cut_a_character()
    {
        var random = new Random(20261225);
        var words = new[] { "Tiếng", "Việt", "họp", "a", "👍", "👨‍👩‍👧‍👦", "🇻🇳", "e\u0301", "한국어", new string('x', 60), "\n", "\n\n", "\r\n", "\t" };
        for (var round = 0; round < 200; round++)
        {
            var text = new StringBuilder();
            while (text.Length < 2000 + round * 30)
            {
                text.Append(words[random.Next(words.Length)]).Append(random.Next(4) == 0 ? "" : " ");
            }

            var parts = MessageSplitter.Split(Message(text.ToString()), random.Next(2) == 0 ? MessageSplitter.MaxPartBytes : 700);

            static string WithoutSpaces(string value) => string.Concat(value.Where(character => !char.IsWhiteSpace(character)));
            Assert.Equal(WithoutSpaces(text.ToString()), WithoutSpaces(string.Concat(parts.Select(Text))));
            var characters = new StringInfo(text.ToString().Replace("\r", "").Replace("\n", " ").Replace("\t", " ")).LengthInTextElements;
            Assert.True(parts.Sum(part => new StringInfo(Text(part).Replace("\r", "").Replace("\n", " ").Replace("\t", " ")).LengthInTextElements) <= characters);
            Assert.All(parts, part => Assert.True(Encoding.UTF8.GetByteCount(part.Content) <= MessageSplitter.MaxPartBytes));
        }
    }
}
