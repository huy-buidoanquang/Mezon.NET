using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mezon.Net.Core;
using Mezon.Net.Internal.Api;
using Mezon.Net.Internal.Realtime;

namespace Mezon.Net.Client.Messaging;

/// <summary>Splits a text that does not fit in one socket frame, with the rules of the Mezon apps.</summary>
internal static class MessageSplitter
{
    internal const int MaxPartBytes = 3072;
    internal const int MinPartBytes = 256;
    private const int MaxPartChars = 4096;
    private const int MaxTextChars = 3 * MaxPartChars;
    private const int QuoteChars = 100;
    private const long MentionHereId = 1775731111020111321;

    private static readonly string[] TokenKeys = { "hg", "ej", "lk", "vk", "lky" };
    private static readonly string[] StyleKeys = { "mk", "pre", "bm" };
    private static readonly string[] UploadKeys = { "presign_finish", "presign_ingest" };
    private static readonly Regex BlankLines = new Regex(@"\n(?:[ \t\r]*\n)+", RegexOptions.CultureInvariant);

    internal static void CheckTextLength(string content)
    {
        var text = MessageContentCodec.TryReadTextProperty(content) ?? string.Empty;
        var chars = text.Length - text.Count(char.IsLowSurrogate);
        if (chars > MaxTextChars)
        {
            throw new NetworkTransportPayloadTooLargeException(
                $"Message text has {chars} characters, the limit is {MaxTextChars}. Send it as a file instead.",
                chars,
                MaxTextChars);
        }
    }

    internal static string RemoveText(string content)
    {
        if (ParseObject(content) is not { } json)
        {
            return content;
        }

        json["t"] = string.Empty;
        return MessageContentCodec.Write(json);
    }

    internal static string ShortenQuote(string content)
    {
        if (ParseObject(content) is not { } json)
        {
            return content;
        }

        var text = MessageContentCodec.TryReadTextProperty(content) ?? string.Empty;
        var end = 0;
        for (var chars = 0; end < text.Length && chars < QuoteChars; chars++)
        {
            end += char.IsSurrogatePair(text, end) ? 2 : 1;
        }

        var quote = new JsonObject { ["t"] = end < text.Length ? text.Substring(0, end) + "\u2026" : text };
        if (text.Length == 0 && json["embed"] is not null)
        {
            quote["embed"] = new JsonArray();
        }

        return MessageContentCodec.Write(quote);
    }

    internal static IReadOnlyList<ChannelMessageSend> Split(ChannelMessageSend message, int maxPartBytes = MaxPartBytes)
    {
        CheckTextLength(message.Content);
        var text = MessageContentCodec.TryReadTextProperty(message.Content);
        if (text is null || ParseObject(message.Content) is not { } content)
        {
            return new[] { message };
        }

        var markers = ReadMarkers(content, text.Length);
        var keepWhole = MergeOverlaps(markers
            .Where(marker => marker.HasPosition && !marker.CanClip)
            .Select(marker => (marker.Start, marker.End))
            .Concat(message.Mentions
                .Where(mention => HasPosition(mention.S, mention.E, text.Length))
                .Select(mention => (Start: mention.S, End: Math.Min(mention.E, text.Length)))));

        HashSet<int>? edges = null;
        (int End, int Next) CutWithin(int start, int maxBytes)
            => FindCut(text, start, maxBytes, keepWhole, () => edges ??= new HashSet<int>(StringInfo.ParseCombiningCharacters(text)));

        bool Fits(int start, int end)
        {
            var probe = new ChannelMessageSend { Content = MessageContentCodec.Write(CutContent(text, markers, start, end, start == 0)) };
            probe.Mentions.AddRange(CutMentions(message, text.Length, start, end, start == 0));
            return probe.CalculateSize() <= maxPartBytes;
        }

        var ranges = new List<(int Start, int End)>();
        for (var start = 0; start < text.Length;)
        {
            var cut = CutWithin(start, maxPartBytes);
            if (!Fits(start, cut.End))
            {
                var low = Math.Min(MinPartBytes, maxPartBytes);
                var high = maxPartBytes;
                cut = CutWithin(start, low);
                while (high - low > 1)
                {
                    var middle = (low + high) / 2;
                    var longer = CutWithin(start, middle);
                    if (Fits(start, longer.End))
                    {
                        low = middle;
                        cut = longer;
                    }
                    else
                    {
                        high = middle;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(text.Substring(start, cut.End - start)))
            {
                ranges.Add((start, cut.End));
            }

            start = cut.Next;
        }

        if (ranges.Count < 2)
        {
            return new[] { message };
        }

        var parts = new List<ChannelMessageSend>(ranges.Count);
        for (var index = 0; index < ranges.Count; index++)
        {
            var (start, end) = ranges[index];
            var first = index == 0;
            var last = index == ranges.Count - 1;
            var partContent = CutContent(text, markers, start, end, first);
            foreach (var pair in content)
            {
                var goesHere = UploadKeys.Contains(pair.Key) ? last : first && pair.Key != "t" && !IsMarkerList(pair.Key, pair.Value);
                if (goesHere)
                {
                    partContent[pair.Key] = pair.Value?.DeepClone();
                }
            }

            var part = message.Clone();
            part.Content = MessageContentCodec.Write(partContent);
            part.Mentions.Clear();
            part.Mentions.AddRange(CutMentions(message, text.Length, start, end, first));
            if (!first)
            {
                part.References.Clear();
            }

            if (!last)
            {
                part.Attachments.Clear();
            }

            parts.Add(part);
        }

        if (message.MentionEveryone)
        {
            var anyHere = parts.Any(MentionsHere);
            for (var index = 0; index < parts.Count; index++)
            {
                parts[index].MentionEveryone = anyHere ? MentionsHere(parts[index]) : index == 0;
            }
        }

        return parts;
    }

    private static bool MentionsHere(ChannelMessageSend part) => part.Mentions.Any(mention => mention.UserId == MentionHereId);

    private static JsonObject? ParseObject(string content)
    {
        try
        {
            return JsonNode.Parse(content) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsMarkerList(string key, JsonNode? value)
        => value is JsonArray && (TokenKeys.Contains(key) || StyleKeys.Contains(key));

    private static bool HasPosition(int start, int end, int textLength) => start >= 0 && start < textLength && end > start;

    private static List<Marker> ReadMarkers(JsonObject content, int textLength)
    {
        var markers = new List<Marker>();
        foreach (var pair in content)
        {
            if (!IsMarkerList(pair.Key, pair.Value))
            {
                continue;
            }

            foreach (var item in (JsonArray)pair.Value!)
            {
                var start = ReadPosition(item, "s");
                var end = ReadPosition(item, "e");
                markers.Add(new Marker(
                    pair.Key,
                    item,
                    start,
                    Math.Min(end, textLength),
                    HasPosition(start, end, textLength),
                    StyleKeys.Contains(pair.Key) && !IsLink(item)));
            }
        }

        return markers;
    }

    private static int ReadPosition(JsonNode? item, string key)
        => item is JsonObject marker && marker[key] is JsonValue value && value.TryGetValue<int>(out var position) ? position : -1;

    private static bool IsLink(JsonNode? item)
        => item is JsonObject marker
            && marker["type"] is JsonValue value
            && value.TryGetValue<string>(out var type)
            && (type == "vk" || type.StartsWith("lk", StringComparison.Ordinal));

    private static JsonObject CutContent(string text, List<Marker> markers, int start, int end, bool first)
    {
        var content = new JsonObject { ["t"] = text.Substring(start, end - start) };
        foreach (var marker in markers)
        {
            var item = marker.Item?.DeepClone();
            if (marker.HasPosition)
            {
                if (!TryCut(marker.Start, marker.End, marker.CanClip, start, end, out var s, out var e))
                {
                    continue;
                }

                item!["s"] = s;
                item["e"] = e;
            }
            else if (!first)
            {
                continue;
            }

            if (content[marker.Key] is not JsonArray items)
            {
                content[marker.Key] = items = new JsonArray();
            }

            items.Add(item);
        }

        return content;
    }

    private static IEnumerable<MessageMention> CutMentions(ChannelMessageSend message, int textLength, int start, int end, bool first)
    {
        foreach (var mention in message.Mentions)
        {
            if (!HasPosition(mention.S, mention.E, textLength))
            {
                if (first)
                {
                    yield return mention;
                }
            }
            else if (TryCut(mention.S, Math.Min(mention.E, textLength), canClip: false, start, end, out var s, out var e))
            {
                var moved = mention.Clone();
                moved.S = s;
                moved.E = e;
                yield return moved;
            }
        }
    }

    private static List<(int Start, int End)> MergeOverlaps(IEnumerable<(int Start, int End)> ranges)
    {
        var merged = new List<(int Start, int End)>();
        foreach (var range in ranges.OrderBy(range => range.Start))
        {
            if (merged.Count > 0 && range.Start < merged[merged.Count - 1].End)
            {
                merged[merged.Count - 1] = (merged[merged.Count - 1].Start, Math.Max(merged[merged.Count - 1].End, range.End));
            }
            else
            {
                merged.Add(range);
            }
        }

        return merged;
    }

    private static bool TryCut(int itemStart, int itemEnd, bool canClip, int start, int end, out int s, out int e)
    {
        s = (canClip ? Math.Max(itemStart, start) : itemStart) - start;
        e = Math.Min(itemEnd, end) - start;
        return s >= 0 && s < e;
    }

    private static int Reach(string text, int start, int maxBytes)
    {
        var index = start;
        var bytes = 0;
        for (var chars = 0; index < text.Length && chars < MaxPartChars; chars++)
        {
            var length = char.IsSurrogatePair(text, index) ? 2 : 1;
            bytes += length == 2 ? 4 : text[index] <= 0x7f ? 1 : text[index] <= 0x7ff ? 2 : 3;
            if (bytes > maxBytes && index > start)
            {
                break;
            }

            index += length;
        }

        return index;
    }

    private static int LastCharacterEdge(HashSet<int> edges, int start, int limit)
    {
        var edge = limit;
        while (edge > start && !edges.Contains(edge))
        {
            edge--;
        }

        return edge > start ? edge : limit;
    }

    private static (int End, int Next) FindCut(string text, int start, int maxBytes, List<(int Start, int End)> keepWhole, Func<HashSet<int>> edges)
    {
        var limit = Reach(text, start, maxBytes);
        if (limit >= text.Length)
        {
            return (text.Length, text.Length);
        }

        var end = -1;
        var next = -1;
        for (var match = BlankLines.Match(text, start + 1); match.Success && match.Index <= limit; match = match.NextMatch())
        {
            end = match.Index;
            next = match.Index + match.Length;
        }

        if (end < 0)
        {
            end = text.LastIndexOf('\n', limit);
            if (end <= start)
            {
                end = Math.Max(text.LastIndexOf(' ', limit), text.LastIndexOf('\t', limit));
            }

            next = end + 1;
            if (end <= start)
            {
                end = next = LastCharacterEdge(edges(), start, limit);
            }
        }

        foreach (var range in keepWhole)
        {
            if (range.Start < end && range.End > end)
            {
                end = next = range.Start > start ? range.Start : range.End;
                break;
            }

            if (range.Start >= end)
            {
                next = Math.Min(next, range.Start);
                break;
            }
        }

        while (end > start && end < text.Length && text[end] == '\n' && text[end - 1] == '\r')
        {
            end--;
        }

        return (end, next);
    }

    private readonly struct Marker
    {
        public Marker(string key, JsonNode? item, int start, int end, bool hasPosition, bool canClip)
        {
            Key = key;
            Item = item;
            Start = start;
            End = end;
            HasPosition = hasPosition;
            CanClip = canClip;
        }

        public string Key { get; }
        public JsonNode? Item { get; }
        public int Start { get; }
        public int End { get; }
        public bool HasPosition { get; }
        public bool CanClip { get; }
    }
}
