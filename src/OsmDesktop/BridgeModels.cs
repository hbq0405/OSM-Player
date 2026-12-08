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

    [JsonPropertyName("audioLabels")]
    public List<string>? AudioLabels { get; set; }

    [JsonPropertyName("subtitleLabels")]
    public List<string>? SubtitleLabels { get; set; }

    [JsonPropertyName("externalSubtitles")]
    public List<ExternalSubtitleItem>? ExternalSubtitles { get; set; }

    [JsonPropertyName("subtitleTranslation")]
    public SubtitleTranslationPlan? SubtitleTranslation { get; set; }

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

internal sealed class SubtitleTranslationPlan
{
    [JsonPropertyName("key")]
    public string Key { get; set; } = "";

    [JsonPropertyName("sourceIndex")]
    public int SourceIndex { get; set; } = -1;

    [JsonPropertyName("sourceOrdinal")]
    public int SourceOrdinal { get; set; } = -1;

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "translate";

    [JsonPropertyName("target")]
    public string Target { get; set; } = "chs";

    [JsonPropertyName("isBitmap")]
    public bool IsBitmap { get; set; }

    [JsonPropertyName("label")]
    public string Label { get; set; } = "";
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
        var title = string.IsNullOrWhiteSpace(Title) ? null : Title.Trim();
        if (title != null) parts.Add(title);
        if (!string.IsNullOrWhiteSpace(Lang))
        {
            var rawLang = Lang.Trim();
            var friendlyLang = FormatLanguageLabel(rawLang, Type);
            if (!string.IsNullOrWhiteSpace(friendlyLang)
                && (title == null || !title.Contains(rawLang, StringComparison.OrdinalIgnoreCase)
                    && !title.Contains(friendlyLang, StringComparison.OrdinalIgnoreCase)
                    && !(friendlyLang == "未知" || (friendlyLang.StartsWith("中文", StringComparison.Ordinal) && (title.Contains("中", StringComparison.Ordinal) || title.Contains("简", StringComparison.Ordinal) || title.Contains("繁", StringComparison.Ordinal)))
                         || ((friendlyLang == "国语" || friendlyLang == "粤语") && (title.Contains("国语", StringComparison.Ordinal) || title.Contains("粤语", StringComparison.Ordinal) || title.Contains("普通话", StringComparison.Ordinal) || title.Contains("台配", StringComparison.Ordinal) || title.Contains("港配", StringComparison.Ordinal))))))
            {
                parts.Add(friendlyLang);
            }
        }
        if (!string.IsNullOrWhiteSpace(Codec))
            parts.Add(Codec.Trim().ToUpperInvariant());
        if (Channels is > 0)
            parts.Add($"{Channels}ch");
        if (External)
            parts.Add("外挂");
        return parts.Count > 0 ? string.Join(" · ", parts) : $"轨道 #{Id}";
    }

    internal static string FormatLanguageLabel(string? code, string? trackType)
    {
        if (string.IsNullOrWhiteSpace(code)) return "";
        var normalized = code.Trim().Replace('_', '-').ToLowerInvariant();
        var parts = normalized.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "";
        var primary = parts[0];
        var rest = parts.Length > 1 ? parts[1..] : Array.Empty<string>();
        var isSub = string.Equals(trackType, "sub", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trackType, "subtitle", StringComparison.OrdinalIgnoreCase);

        if (isSub)
        {
            if (primary is "yue" or "cht" or "zht")
                return "中文繁体";
            if (primary is "chs" or "zhs")
                return "中文简体";
            if (primary is "zh" or "chi" or "zho" or "cmn")
            {
                if (rest.Any(p => p is "hant" or "tw" or "hk" or "mo" or "cht" or "zht"))
                    return "中文繁体";
                if (rest.Any(p => p is "hans" or "cn" or "sg" or "chs" or "zhs"))
                    return "中文简体";
                return "中文";
            }
        }
        else
        {
            if (primary == "yue")
                return "粤语";
            if (primary == "cmn")
                return "国语";
            if (primary is "zh" or "chi" or "zho")
            {
                if (rest.Any(p => p is "yue" or "hk" or "mo"))
                    return "粤语";
                if (rest.Length == 0 || rest.Any(p => p is "tw" or "cn" or "sg" or "hans" or "cmn"))
                    return "国语";
                return "中文";
            }
        }

        var baseLabel = primary switch
        {
            "eng" or "en" => "英语",
            "jpn" or "ja" => "日语",
            "kor" or "ko" => "韩语",
            "fre" or "fra" or "fr" => "法语",
            "ger" or "deu" or "de" => "德语",
            "spa" or "es" => "西班牙语",
            "ita" or "it" => "意大利语",
            "rus" or "ru" => "俄语",
            "por" or "pt" => "葡萄牙语",
            "tha" or "th" => "泰语",
            "vie" or "vi" => "越南语",
            "ind" or "id" => "印尼语",
            "ara" or "ar" => "阿拉伯语",
            "hin" or "hi" => "印地语",
            "dut" or "nld" or "nl" => "荷兰语",
            "pol" or "pl" => "波兰语",
            "swe" or "sv" => "瑞典语",
            "tur" or "tr" => "土耳其语",
            "und" => "未知",
            _ => ""
        };
        if (!string.IsNullOrEmpty(baseLabel))
        {
            if (isSub && baseLabel.EndsWith("语", StringComparison.Ordinal))
                return baseLabel[..^1] + "文";
            return baseLabel;
        }
        return code.Trim().ToUpperInvariant();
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
