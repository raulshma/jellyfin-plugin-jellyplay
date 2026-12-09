using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.JellyPlay.Api;

namespace Jellyfin.Plugin.JellyPlay.Services.Tags;

/// <summary>
/// Pure tag folds (Wave 4.1): every classification the tag cache computes —
/// resolution, source, edition, codecs, HDR, TRaSH audio ranking, language
/// identity/coverage, status labels, people tags, custom-rule matching and
/// series quality aggregation — as host-free functions over primitives, so
/// the whole matrix is unit-testable without a Jellyfin host.
/// </summary>
public static class TagCompute
{
    // ── Resolution ────────────────────────────────────────────────────────

    /// <summary>Resolution chip label from stream dimensions (height-first, width fallback for vertical stubs).</summary>
    public static string? ResolutionLabel(int? width, int? height, bool interlaced)
    {
        var h = height ?? 0;
        var w = width ?? 0;
        var effective = h > 0 ? h : w;
        if (effective <= 0)
        {
            return null;
        }

        var label = effective switch
        {
            >= 4320 => "8K",
            >= 2160 => "4K",
            >= 1440 => "1440p",
            >= 1080 => interlaced ? "1080i" : "1080p",
            >= 720 => "720p",
            >= 576 => interlaced ? "576i" : "576p",
            >= 480 => interlaced ? "480i" : "480p",
            _ => "LOW-RES"
        };
        return label;
    }

    /// <summary>Rank for best-of aggregation and the minimum-resolution gate (unknown = -1).</summary>
    public static int ResolutionRank(string? resolution) => resolution switch
    {
        "8K" => 8,
        "4K" => 7,
        "1440p" => 6,
        "1080p" or "1080i" => 5,
        "720p" => 4,
        "576p" or "576i" => 3,
        "480p" or "480i" => 2,
        "LOW-RES" => 1,
        _ => -1
    };

    /// <summary>Whether a resolution chip survives the configured minimum gate ("off" admits everything known).</summary>
    public static bool MeetsMinimumResolution(string? resolution, string? minimum)
    {
        var rank = ResolutionRank(resolution);
        if (rank < 0)
        {
            return false;
        }

        var floor = (minimum ?? "off").Trim().ToLowerInvariant() switch
        {
            "720p" => 4,
            "1080p" => 5,
            "4k" => 7,
            _ => 0
        };
        return rank >= floor;
    }

    // ── Source & edition naming ───────────────────────────────────────────

    private static readonly Regex YearToken = new(@"\b(19|20)\d{2}\b", RegexOptions.Compiled);

    private static IEnumerable<string> NamingSegments(string? fileName, string? parentFolder)
    {
        foreach (var candidate in new[] { fileName, parentFolder })
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var name = System.IO.Path.GetFileNameWithoutExtension(candidate.Trim());
            // Search the post-title region when a year anchors it (titles
            // containing e.g. "Web" must not false-positive); the full name is
            // only consulted when no anchor exists.
            var year = YearToken.Match(name);
            if (year.Success)
            {
                yield return name[year.Index..];
            }
            else
            {
                yield return name;
            }
        }
    }

    private static bool HasToken(string text, params string[] tokens)
    {
        foreach (var token in tokens)
        {
            if (Regex.IsMatch(text, $@"(?<![A-Za-z0-9]){Regex.Escape(token)}(?![A-Za-z0-9])", RegexOptions.IgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Release source from file/folder naming: disc structures (.disc sidecar,
    /// BDMV / VIDEO_TS folders) first, then token priority
    /// REMUX &gt; BluRay &gt; WEB &gt; HD DVD &gt; DVD &gt; VHS &gt; HDTV &gt; SDTV &gt; low-quality group.
    /// </summary>
    public static string? DetectSource(string? path, string? name)
    {
        var fileName = string.IsNullOrWhiteSpace(name) ? System.IO.Path.GetFileName(path ?? string.Empty) : name;
        var parent = string.IsNullOrWhiteSpace(path) ? null : System.IO.Path.GetDirectoryName(path);
        var parentName = string.IsNullOrWhiteSpace(parent) ? null : System.IO.Path.GetFileName(parent);
        var fullPath = path ?? string.Empty;

        if (fullPath.EndsWith(".disc", StringComparison.OrdinalIgnoreCase)
            || HasToken(parentName ?? string.Empty, "BDMV")
            || HasToken(parentName ?? string.Empty, "VIDEO_TS"))
        {
            return "BluRay";
        }

        foreach (var segment in NamingSegments(fileName, parentName).ToArray())
        {
            if (HasToken(segment, "REMUX"))
            {
                return "REMUX";
            }

            if (HasToken(segment, "BLURAY", "BDRIP", "BDMV"))
            {
                return "BluRay";
            }

            if (HasToken(segment, "WEBDL", "WEBRIP", "WEB"))
            {
                return "WEB";
            }

            if (HasToken(segment, "HDDVD", "HDDVD-RIP"))
            {
                return "HD DVD";
            }

            if (HasToken(segment, "DVDRIP", "DVD"))
            {
                return "DVD";
            }

            if (HasToken(segment, "VHS", "VHSSCR"))
            {
                return "VHS";
            }

            if (HasToken(segment, "HDTV"))
            {
                return "HDTV";
            }

            if (HasToken(segment, "SDTV"))
            {
                return "SDTV";
            }

            if (HasToken(segment, "CAM", "TS", "TC", "SCR", "SCREENER"))
            {
                return "LOW";
            }
        }

        return null;
    }

    private static readonly string[] EditionLabels =
    [
        "Director's Cut", "Despecialized", "Open Matte", "Extended", "Unrated", "Criterion",
        "Remastered", "Roadshow", "Special Edition", "Collector's Edition", "Ultimate Edition",
        "Final Cut", "Theatrical Cut", "Workprint", "Fan Edit", "Hybrid", "IMAX", "Restored",
        "Anniversary Edition", "Legacy Cut", "Assembly Cut", "Rough Cut", "Limited Edition",
        "Two in One", "4K Restoration"
    ];

    private static string NormalizeNaming(string text)
        => Regex.Replace(text.ToLowerInvariant(), @"[._\-]+", " ").Trim();

    /// <summary>Edition label from naming (25+ recognized phrases), or null. Matched on the post-title region.</summary>
    public static string? DetectEdition(string? path, string? name)
    {
        var fileName = string.IsNullOrWhiteSpace(name) ? System.IO.Path.GetFileName(path ?? string.Empty) : name;
        foreach (var segment in NamingSegments(fileName, null))
        {
            var normalized = NormalizeNaming(segment);
            foreach (var edition in EditionLabels)
            {
                if (normalized.Contains(NormalizeNaming(edition), StringComparison.Ordinal))
                {
                    return edition;
                }
            }
        }

        return null;
    }

    // ── Codecs & HDR ──────────────────────────────────────────────────────

    /// <summary>Canonical video-codec chip label (16-codec map; unknown codecs pass through upper-cased).</summary>
    public static string? VideoCodecLabel(string? codec)
    {
        if (string.IsNullOrWhiteSpace(codec))
        {
            return null;
        }

        return codec.Trim().ToLowerInvariant() switch
        {
            "hevc" or "h265" or "x265" => "HEVC",
            "h264" or "avc" or "x264" => "H264",
            "av1" => "AV1",
            "vvc" or "h266" => "VVC",
            "vp9" => "VP9",
            "vp8" => "VP8",
            "xvid" => "XVID",
            "divx" => "DIVX",
            "wmv" or "wmv3" => "WMV",
            "mpeg2video" or "mpeg2" => "MPEG2",
            "mpeg4" or "mp4v" => "MPEG4",
            "mjpeg" => "MJPEG",
            "theora" => "THEORA",
            "prores" or "apcn" or "apch" or "apcs" => "ProRes",
            var other => other.ToUpperInvariant()
        };
    }

    /// <summary>
    /// HDR format chips from VideoRangeType + profile/codecTag: Dolby Vision
    /// first (plus its base layer when separately reported), then HDR10+,
    /// HDR10, HLG; SDR only when explicitly reported.
    /// </summary>
    public static IReadOnlyList<string> HdrFormats(string? videoRangeType, string? profile, string? codecTag)
    {
        var haystack = string.Join(" ", videoRangeType, profile, codecTag).ToLowerInvariant();
        var formats = new List<string>();
        var isDolbyVision = haystack.Contains("dolbyvision") || haystack.Contains("dolby vision")
            || Regex.IsMatch(haystack, @"\bdvhe|\bdvh1|\bdv93|\bdv94\b");
        if (isDolbyVision)
        {
            formats.Add("DV");
        }

        if (haystack.Contains("hdr10+") || haystack.Contains("hdr10plus") || haystack.Contains("hdr10 plus"))
        {
            formats.Add("HDR10+");
        }
        else if (haystack.Contains("hdr10"))
        {
            formats.Add("HDR10");
        }

        if (haystack.Contains("hlg") || haystack.Contains("hybridloggamma"))
        {
            formats.Add("HLG");
        }

        if (formats.Count == 0 && Regex.IsMatch(haystack, @"\bhdr\b"))
        {
            formats.Add("HDR");
        }

        if (formats.Count == 0 && haystack.Contains("sdr"))
        {
            formats.Add("SDR");
        }

        return formats;
    }

    /// <summary>TRaSH-ranked audio label from codec + profile/title; Atmos detection rides profile and title text.</summary>
    public static string? AudioCodecLabel(string? codec, string? profile, string? title, int? channels, string? channelLayout)
    {
        if (string.IsNullOrWhiteSpace(codec) && string.IsNullOrWhiteSpace(profile))
        {
            return null;
        }

        var c = (codec ?? string.Empty).Trim().ToLowerInvariant();
        var p = string.Join(" ", profile, title).ToLowerInvariant();
        var hasAtmos = p.Contains("atmos") || p.Contains("dolby atmos");
        var isTrueHd = c is "truehd" or "mlp";
        var isDtsHdMa = (c is "dtshd" or "dts" && (p.Contains("ma") || p.Contains("master audio")))
            || p.Contains("dts-hd ma") || p.Contains("dtshd-ma");
        var isDtsX = p.Contains("dts:x") || p.Contains("dts-x") || p.Contains("dtsx");

        if (isTrueHd && hasAtmos)
        {
            return "TRUEHD ATMOS";
        }

        if (isDtsX)
        {
            return "DTS-X";
        }

        if (hasAtmos && c is "eac3" or "ddp" or "ac3" or "dd+" or "dd")
        {
            return "ATMOS";
        }

        if (hasAtmos)
        {
            return "ATMOS";
        }

        if (isTrueHd)
        {
            return "TRUEHD";
        }

        if (isDtsHdMa)
        {
            return "DTS-HD MA";
        }

        if (c is "pcm" or "pcm_s16le" or "pcm_s24le" or "pcm_s32le" || c.StartsWith("pcm_", StringComparison.Ordinal))
        {
            return "PCM";
        }

        if (c == "flac")
        {
            return "FLAC";
        }

        if (c is "dtshd" || (c == "dts" && p.Contains("high resolution")))
        {
            return p.Contains("hra") ? "DTS-HD HRA" : "DTS-HD";
        }

        if (c is "eac3" or "ddp")
        {
            return "DD+";
        }

        if (c == "dts")
        {
            return "DTS";
        }

        if (c is "ac3" or "dd")
        {
            return "DD";
        }

        // Channel-layout chips ride along in the label when the codec is plain (6ch+ only means something).
        var channelCount = channels ?? ChannelCountOf(channelLayout);
        if (channelCount is >= 6)
        {
            return $"{c.ToUpperInvariant()} {channelCount}ch";
        }

        return string.IsNullOrWhiteSpace(c) ? null : c.ToUpperInvariant();
    }

    /// <summary>TRaSH prestige rank (higher wins) for best-audio selection.</summary>
    public static int AudioRank(string? label) => label switch
    {
        "TRUEHD ATMOS" => 13,
        "DTS-X" => 12,
        "ATMOS" => 11,
        "TRUEHD" => 10,
        "DTS-HD MA" => 9,
        "PCM" => 8,
        "FLAC" => 7,
        "DTS-HD HRA" => 6,
        "DTS-HD" => 5,
        "DD+" => 4,
        "DTS" => 3,
        "DD" => 2,
        _ => label is null ? -1 : 1
    };

    private static int? ChannelCountOf(string? layout)
    {
        if (string.IsNullOrWhiteSpace(layout))
        {
            return null;
        }

        var l = layout.ToLowerInvariant();
        if (l.Contains("7.1") || l.Contains("7.1.4") || l.Contains("8"))
        {
            return 8;
        }

        if (l.Contains("5.1") || l.Contains("6"))
        {
            return 6;
        }

        if (l.Contains("2.0") || l.Contains("stereo"))
        {
            return 2;
        }

        if (l.Contains("1.0") || l.Contains("mono"))
        {
            return 1;
        }

        return null;
    }

    /// <summary>Commentary / audio-description tracks are secondary: excluded from primary-audio ranking.</summary>
    public static bool IsSecondaryAudio(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        var t = " " + title.ToLowerInvariant().Replace('.', ' ').Replace('-', ' ').Replace('_', ' ') + " ";
        return t.Contains(" commentary ") || t.Contains(" descriptive ") || t.Contains(" audio description ")
            || t.Contains(" audiodescription ") || t.Contains(" visually impaired ") || t.Contains(" ad ");
    }

    // ── Languages ─────────────────────────────────────────────────────────

    private static readonly Dictionary<string, string> Iso3To2 = new(StringComparer.OrdinalIgnoreCase)
    {
        ["eng"] = "en", ["fre"] = "fr", ["fra"] = "fr", ["ger"] = "de", ["deu"] = "de",
        ["spa"] = "es", ["ita"] = "it", ["por"] = "pt", ["jpn"] = "ja", ["kor"] = "ko",
        ["zho"] = "zh", ["chi"] = "zh", ["rus"] = "ru", ["ara"] = "ar", ["hin"] = "hi",
        ["dut"] = "nl", ["nld"] = "nl", ["swe"] = "sv", ["dan"] = "da", ["nor"] = "no",
        ["fin"] = "fi", ["pol"] = "pl", ["tur"] = "tr", ["cze"] = "cs",
        ["ces"] = "cs", ["hun"] = "hu", ["gre"] = "el", ["ell"] = "el", ["heb"] = "he",
        ["tha"] = "th", ["vie"] = "vi", ["ind"] = "id", ["ukr"] = "uk", ["rum"] = "ro",
        ["ron"] = "ro", ["bul"] = "bg", ["hrv"] = "hr", ["srp"] = "sr", ["slo"] = "sk",
        ["slk"] = "sk", ["slv"] = "sl", ["lit"] = "lt", ["lav"] = "lv", ["est"] = "et",
        ["per"] = "fa", ["fas"] = "fa", ["urd"] = "ur", ["ben"] = "bn", ["tam"] = "ta",
        ["tel"] = "te", ["mar"] = "mr", ["mal"] = "ml", ["guj"] = "gu", ["kor2"] = "ko"
    };

    /// <summary>
    /// Language identity fold: 3-letter codes collapse to their 2-letter form
    /// ("eng" ≡ "en"), regions survive ("es-ES" ≠ "es-419"), und/null drop.
    /// </summary>
    public static string? NormalizeLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return null;
        }

        var trimmed = language.Trim().ToLowerInvariant().Replace('_', '-');
        if (trimmed is "und" or "unknown" or "null" or "" || trimmed.StartsWith("unknown", StringComparison.Ordinal))
        {
            return null;
        }

        var parts = trimmed.Split('-', 2);
        var primary = Iso3To2.TryGetValue(parts[0], out var two) ? two : parts[0];
        return parts.Length > 1 && parts[1].Length > 0 ? $"{primary}-{parts[1]}" : primary;
    }

    /// <summary>Union of per-episode language sets + the partial subset (missing from at least one episode), identity-folded.</summary>
    public static (IReadOnlyList<string> All, IReadOnlyList<string> Partial) LanguageCoverage(
        IEnumerable<IEnumerable<string?>> perEpisodeLanguages)
    {
        var sets = perEpisodeLanguages
            .Select(set => set.Select(NormalizeLanguage).Where(lang => lang is not null).Cast<string>().ToHashSet(StringComparer.Ordinal))
            .Where(set => set.Count > 0)
            .ToList();
        if (sets.Count == 0)
        {
            return (Array.Empty<string>(), Array.Empty<string>());
        }

        var union = sets.SelectMany(set => set).Distinct(StringComparer.Ordinal).OrderBy(lang => lang, StringComparer.Ordinal).ToList();
        var partial = union.Where(lang => sets.Any(set => !set.Contains(lang))).ToList();
        return (union, partial);
    }

    // ── Status tier label ─────────────────────────────────────────────────

    /// <summary>Day windows for the status tiers (server defaults; clients may recompute from the raw dates).</summary>
    public const int NewWindowDays = 30;
    public const int JustAddedWindowDays = 7;

    /// <summary>Status-tag facts one label fold consumes (dates unix-ms; nulls = unknown).</summary>
    public sealed record StatusFacts(
        string Kind,
        string? SeriesStatus,
        long? PremiereDate,
        long? DateCreated,
        long? LatestEpisodeAdded,
        long? LatestEpisodeAired,
        long? NextEpisodePremiere,
        bool EpisodeIsLast,
        bool IsSeriesFinale);

    /// <summary>
    /// Priority-ordered status label (tiers 3–6; tier 1 leaving-soon and tier
    /// 2 trending are caller overlays): Coming Soon, New Movie/Series/Episode,
    /// Season Premiere (today-ish), Just Added, Airing Today/Returns,
    /// Returning/Ended, Season/Series Finale.
    /// </summary>
    public static string? StatusLabel(StatusFacts facts, long nowMs)
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(nowMs);
        bool WithinDays(long? stamp, int days)
            => stamp is { } at && at <= nowMs && nowMs - at <= (long)days * 86400000L;

        if (facts.PremiereDate is { } premiere && premiere > nowMs)
        {
            return "Coming Soon";
        }

        if (WithinDays(facts.PremiereDate, NewWindowDays))
        {
            return facts.Kind switch
            {
                "Movie" => "New Movie",
                "Episode" => "New Episode",
                _ => "New Series"
            };
        }

        if (facts.Kind is "Series" or "Season" && WithinDays(facts.LatestEpisodeAired, 7)
            && facts.LatestEpisodeAired is { } aired
            && DateTimeOffset.FromUnixTimeMilliseconds(aired).Date == now.Date
            && facts.NextEpisodePremiere is null)
        {
            return "Airing Today";
        }

        if (facts.NextEpisodePremiere is { } next && next > nowMs)
        {
            return "Returns " + DateTimeOffset.FromUnixTimeMilliseconds(next).ToString("MMM d", System.Globalization.CultureInfo.InvariantCulture);
        }

        if (facts.Kind == "Episode" && WithinDays(facts.LatestEpisodeAired, NewWindowDays))
        {
            return "New Episode";
        }

        if (WithinDays(facts.DateCreated ?? facts.LatestEpisodeAdded, JustAddedWindowDays))
        {
            return "Just Added";
        }

        if (facts.Kind == "Episode" && facts.EpisodeIsLast)
        {
            return facts.IsSeriesFinale ? "Series Finale" : "Season Finale";
        }

        return facts.Kind switch
        {
            "Series" => facts.SeriesStatus switch
            {
                "Continuing" => "Returning",
                "Ended" => "Ended",
                _ => null
            },
            _ => null
        };
    }

    // ── People tags ───────────────────────────────────────────────────────

    /// <summary>People-tag facts: current age (living), death stamp, birthplace, age at the title's release.</summary>
    public sealed record PeopleFacts(int? Age, long? DeathDate, string? BirthPlace, int? AgeAtRelease);

    /// <summary>Age folds from birth/death/release stamps (unix-ms, nullables tolerated).</summary>
    public static PeopleFacts PeopleTags(long? birthMs, long? deathMs, string? birthPlace, long? releaseMs, long nowMs)
    {
        if (birthMs is not { } birth)
        {
            return new PeopleFacts(null, deathMs, birthPlace, null);
        }

        int YearsBetween(long fromMs, long toMs)
        {
            var from = DateTimeOffset.FromUnixTimeMilliseconds(fromMs);
            var to = DateTimeOffset.FromUnixTimeMilliseconds(toMs);
            var years = to.Year - from.Year;
            if (to.Month < from.Month || (to.Month == from.Month && to.Day < from.Day))
            {
                years--;
            }

            return years;
        }

        var endMs = deathMs is { } death && death <= nowMs ? death : nowMs;
        return new PeopleFacts(
            YearsBetween(birth, endMs),
            deathMs,
            birthPlace,
            releaseMs is { } release ? YearsBetween(birth, release) : null);
    }

    // ── Custom rules ──────────────────────────────────────────────────────

    /// <summary>One admin custom-tag rule (≤20 honored): label + genre/tag/library matchers.</summary>
    public sealed record CustomTagRule(string Label, string? Icon, IReadOnlyList<string> MatchGenres, IReadOnlyList<string> MatchTags, string? LibraryId);

    public const int MaxCustomRules = 20;

    /// <summary>Parses the surrogate-JSON custom rules (invalid JSON = no rules; cap enforced).</summary>
    public static IReadOnlyList<CustomTagRule> ParseCustomRules(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<CustomTagRule>();
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<CustomTagRule>();
            }

            var rules = new List<CustomTagRule>();
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                if (rules.Count >= MaxCustomRules)
                {
                    break;
                }

                var label = element.TryGetProperty("label", out var labelProp) ? labelProp.GetString() : null;
                if (string.IsNullOrWhiteSpace(label))
                {
                    continue;
                }

                rules.Add(new CustomTagRule(
                    label.Trim(),
                    element.TryGetProperty("icon", out var icon) ? icon.GetString() : null,
                    StringArray(element, "matchGenres"),
                    StringArray(element, "matchTags"),
                    element.TryGetProperty("libraryId", out var library) ? library.GetString() : null));
            }

            return rules;
        }
        catch (JsonException)
        {
            return Array.Empty<CustomTagRule>();
        }
    }

    private static IReadOnlyList<string> StringArray(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        return prop.EnumerateArray()
            .Select(value => value.ValueKind == JsonValueKind.String ? value.GetString() : null)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Cast<string>()
            .ToList();
    }

    /// <summary>Rule match: library scope (when set) + genre OR tag hit (both empty = never matches).</summary>
    public static bool RuleMatches(CustomTagRule rule, IEnumerable<string> genres, IEnumerable<string> tags, string? libraryId)
    {
        if (!string.IsNullOrEmpty(rule.LibraryId)
            && !string.Equals(rule.LibraryId, libraryId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var genreHit = rule.MatchGenres.Count > 0
            && rule.MatchGenres.Any(want => genres.Any(got => string.Equals(want, got, StringComparison.OrdinalIgnoreCase)));
        var tagHit = rule.MatchTags.Count > 0
            && rule.MatchTags.Any(want => tags.Any(got => string.Equals(want, got, StringComparison.OrdinalIgnoreCase)));
        return genreHit || tagHit;
    }

    // ── Series aggregation ────────────────────────────────────────────────

    /// <summary>One episode's quality facts + ordering keys for aggregation.</summary>
    public sealed record EpisodeQuality(TagStreamFactsDto? Facts, long? PremiereDate, int Season, int Episode);

    /// <summary>
    /// Series/season quality aggregation over episode facts:
    /// representative (first by S/E), latest (newest premiere), best (max
    /// resolution/audio rank), shared (intersection sets), mixed (best ± indicator).
    /// </summary>
    public static TagStreamFactsDto? AggregateQuality(IReadOnlyList<EpisodeQuality> episodes, string? policy)
    {
        var usable = episodes.Where(episode => episode.Facts is not null).ToList();
        if (usable.Count == 0)
        {
            return null;
        }

        TagStreamFactsDto BestOf(IEnumerable<EpisodeQuality> pool)
            => pool.OrderByDescending(episode => ResolutionRank(episode.Facts!.Resolution))
                .ThenByDescending(episode => episode.Facts!.AudioCodecs.Select(AudioRank).DefaultIfEmpty(-1).Max())
                .ThenBy(episode => episode.Season).ThenBy(episode => episode.Episode)
                .First().Facts!;

        return (policy ?? "best").Trim().ToLowerInvariant() switch
        {
            "representative" => usable.OrderBy(episode => episode.Season).ThenBy(episode => episode.Episode).First().Facts,
            "latest" => usable.OrderByDescending(episode => episode.PremiereDate ?? long.MinValue)
                .ThenByDescending(episode => episode.Season).ThenByDescending(episode => episode.Episode).First().Facts,
            "shared" => SharedFacts(usable),
            "mixed" => MarkMixed(BestOf(usable), usable),
            _ => BestOf(usable)
        };
    }

    private static TagStreamFactsDto MarkMixed(TagStreamFactsDto best, IReadOnlyList<EpisodeQuality> episodes)
    {
        var distinct = episodes.Select(episode => episode.Facts!.Resolution).Distinct().Count() > 1
            || episodes.Select(episode => string.Join(",", episode.Facts!.VideoCodecs)).Distinct().Count() > 1;
        return best with { MixedQuality = distinct };
    }

    private static TagStreamFactsDto SharedFacts(IReadOnlyList<EpisodeQuality> episodes)
    {
        TagStreamFactsDto first = episodes[0].Facts!;
        IReadOnlyList<string> Shared(Func<TagStreamFactsDto, IEnumerable<string>> pick)
        {
            var common = new HashSet<string>(pick(first), StringComparer.Ordinal);
            foreach (var episode in episodes.Skip(1))
            {
                common.IntersectWith(pick(episode.Facts!));
            }

            return common.OrderBy(value => value, StringComparer.Ordinal).ToList();
        }

        var resolutions = episodes.Select(episode => episode.Facts!.Resolution).Distinct().ToList();
        return first with
        {
            Resolution = resolutions.Count == 1 ? resolutions[0] : null,
            VideoCodecs = Shared(facts => facts.VideoCodecs),
            HdrFormats = Shared(facts => facts.HdrFormats),
            AudioCodecs = Shared(facts => facts.AudioCodecs),
            Source = episodes.Select(episode => episode.Facts!.Source).Distinct().Count() == 1 ? first.Source : null,
            Edition = episodes.Select(episode => episode.Facts!.Edition).Distinct().Count() == 1 ? first.Edition : null
        };
    }
}
