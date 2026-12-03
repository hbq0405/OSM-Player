using System.Text.Json.Serialization;

namespace OsmDesktop;

internal sealed class BridgeMessage
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("sessionId")]
    public string? SessionId { get; set; }

    [JsonPropertyName("itemId")]
    public string? ItemId { get; set; }

    [JsonPropertyName("mediaSourceId")]
    public string? MediaSourceId { get; set; }

    [JsonPropertyName("apiOrigin")]
    public string? ApiOrigin { get; set; }

    [JsonPropertyName("clientId")]
    public string? ClientId { get; set; }

    [JsonPropertyName("token")]
    public string? Token { get; set; }

    [JsonPropertyName("directReport")]
    public bool DirectReport { get; set; }

    [JsonPropertyName("userAgent")]
    public string? UserAgent { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("miniTitle")]
    public string? MiniTitle { get; set; }

    [JsonPropertyName("logoUrl")]
    public string? LogoUrl { get; set; }

    [JsonPropertyName("keepTitleText")]
    public bool? KeepTitleText { get; set; }

    [JsonPropertyName("subtitle")]
    public string? Subtitle { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("previewBifUrl")]
    public string? PreviewBifUrl { get; set; }

    [JsonPropertyName("container")]
    public string? Container { get; set; }

    [JsonPropertyName("isBlurayIso")]
    public bool? IsBlurayIso { get; set; }

    [JsonPropertyName("blurayPlaylist")]
    public int? BlurayPlaylist { get; set; }

    [JsonPropertyName("headers")]
    public Dictionary<string, string>? Headers { get; set; }

    [JsonPropertyName("startTime")]
    public double StartTime { get; set; }

    [JsonPropertyName("duration")]
    public double Duration { get; set; }

    [JsonPropertyName("accentColor")]
    public string? AccentColor { get; set; }

    [JsonPropertyName("skipMode")]
    public int? SkipMode { get; set; }

    [JsonPropertyName("chapters")]
    public List<ChapterRegion>? Chapters { get; set; }

    [JsonPropertyName("danmakuAvailable")]
    public bool? DanmakuAvailable { get; set; }

    [JsonPropertyName("volume")]
    public double? Volume { get; set; }

    [JsonPropertyName("rate")]
    public double? Rate { get; set; }

    [JsonPropertyName("paused")]
    public bool? Paused { get; set; }

    [JsonPropertyName("position")]
    public double? Position { get; set; }

    [JsonPropertyName("audioStreamIndex")]
    public int? AudioStreamIndex { get; set; }

    [JsonPropertyName("subtitleStreamIndex")]
    public int? SubtitleStreamIndex { get; set; }

    [JsonPropertyName("audioOrdinal")]
    public int? AudioOrdinal { get; set; }

    [JsonPropertyName("subtitleOrdinal")]
    public int? SubtitleOrdinal { get; set; }

    [JsonPropertyName("externalSubtitles")]
    public List<ExternalSubtitleItem>? ExternalSubtitles { get; set; }

    [JsonPropertyName("hasPrev")]
    public bool HasPrev { get; set; }

    [JsonPropertyName("hasNext")]
    public bool HasNext { get; set; }

    [JsonPropertyName("fullscreen")]
    public bool? Fullscreen { get; set; }

    [JsonPropertyName("serverUrl")]
    public string? ServerUrl { get; set; }

    [JsonPropertyName("linkedAudioAvailable")]
    public bool? LinkedAudioAvailable { get; set; }

    [JsonPropertyName("linkedAudioEnabled")]
    public bool? LinkedAudioEnabled { get; set; }

    [JsonPropertyName("linkedAudioStatus")]
    public string? LinkedAudioStatus { get; set; }

    [JsonPropertyName("linkedAudioSharedTimeline")]
    public bool? LinkedAudioSharedTimeline { get; set; }

    [JsonPropertyName("linkedAudioSegments")]
    public List<double[]>? LinkedAudioSegments { get; set; }

    [JsonPropertyName("notice")]
    public string? Notice { get; set; }
}

internal sealed class ChapterRegion
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("label")]
    public string Label { get; set; } = "";

    [JsonPropertyName("start")]
    public double Start { get; set; }

    [JsonPropertyName("end")]
    public double End { get; set; }
}

internal sealed class ExternalSubtitleItem
{
    [JsonPropertyName("index")]
    public int Index { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("language")]
    public string Language { get; set; } = "";

    [JsonPropertyName("url")]
    public string Url { get; set; } = "";

    [JsonPropertyName("selected")]
    public bool Selected { get; set; }
}

internal sealed class MpvTrackInfo
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("lang")]
    public string? Lang { get; set; }

    [JsonPropertyName("codec")]
    public string? Codec { get; set; }

    [JsonPropertyName("selected")]
    public bool Selected { get; set; }

    [JsonPropertyName("external")]
    public bool External { get; set; }

    [JsonPropertyName("demux-channel-count")]
    public int? Channels { get; set; }

    public string DisplayLabel()
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(Title)) parts.Add(Title.Trim());
        if (!string.IsNullOrWhiteSpace(Lang) && !parts.Any(p => p.Contains(Lang, StringComparison.OrdinalIgnoreCase)))
            parts.Add(Lang.Trim().ToUpperInvariant());
        if (!string.IsNullOrWhiteSpace(Codec))
            parts.Add(Codec.Trim().ToUpperInvariant());
        if (Channels is > 0)
            parts.Add($"{Channels}ch");
        if (External)
            parts.Add("外挂");
        return parts.Count > 0 ? string.Join(" · ", parts) : $"轨道 #{Id}";
    }
}

internal sealed class PlayerSnapshot
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "state";

    [JsonPropertyName("sessionId")]
    public string SessionId { get; set; } = "";

    [JsonPropertyName("itemId")]
    public string ItemId { get; set; } = "";

    [JsonPropertyName("currentTime")]
    public double CurrentTime { get; set; }

    [JsonPropertyName("duration")]
    public double Duration { get; set; }

    [JsonPropertyName("accentColor")]
    public string? AccentColor { get; set; }

    [JsonPropertyName("skipMode")]
    public int? SkipMode { get; set; }

    [JsonPropertyName("chapters")]
    public List<ChapterRegion>? Chapters { get; set; }

    [JsonPropertyName("danmakuAvailable")]
    public bool? DanmakuAvailable { get; set; }

    [JsonPropertyName("paused")]
    public bool Paused { get; set; }

    [JsonPropertyName("buffering")]
    public bool Buffering { get; set; }

    [JsonPropertyName("volume")]
    public double Volume { get; set; } = 100;

    [JsonPropertyName("rate")]
    public double Rate { get; set; } = 1;

    [JsonPropertyName("fullscreen")]
    public bool Fullscreen { get; set; }

    [JsonPropertyName("pinned")]
    public bool Pinned { get; set; }

    [JsonPropertyName("hwdec")]
    public string Hwdec { get; set; } = "";

    [JsonPropertyName("videoCodec")]
    public string VideoCodec { get; set; } = "";

    [JsonPropertyName("audioCodec")]
    public string AudioCodec { get; set; } = "";

    [JsonPropertyName("linkedAudioAvailable")]
    public bool LinkedAudioAvailable { get; set; }

    [JsonPropertyName("linkedAudioEnabled")]
    public bool LinkedAudioEnabled { get; set; }

    [JsonPropertyName("linkedAudioActive")]
    public bool LinkedAudioActive { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}
