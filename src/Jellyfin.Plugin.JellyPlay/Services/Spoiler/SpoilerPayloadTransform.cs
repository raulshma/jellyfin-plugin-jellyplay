using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Jellyfin.Plugin.JellyPlay.Services.Spoiler;

/// <summary>
/// The pure JSON half of Spoiler Guard (Wave 3.1): walks a Jellyfin item
/// payload and strips spoiler-bearing fields from protected, unplayed items
/// — episode/season titles become positional placeholders, descriptions
/// become "Spoiler Guard activated", ratings/dates/cast clear, chapter
/// names stay hidden until playback position passes them, and stream
/// display titles lose filename spoilers. Per-user revealed categories
/// (and advanced mode's next-episode reveal) pass their fields through.
/// The middleware owns transport; this type owns only the fold, so the
/// whole policy is unit-testable over JToken trees.
/// </summary>
public static class SpoilerPayloadTransform
{
    public const string GuardedOverview = "Spoiler Guard activated";

    /// <summary>
    /// Applies protection to <paramref name="root"/> in place.
    /// <paramref name="isProtected"/> decides per item object (the middleware
    /// backs it with the guard store over id/series/collection/provider
    /// candidates read off the object itself); <paramref name="revealed"/>
    /// is the user's revealed-category set; <paramref name="advancedMode"/>
    /// reveals the next unwatched episode per series.
    /// </summary>
    public static void Apply(
        JToken root,
        Func<JObject, bool> isProtected,
        IReadOnlySet<string> revealed,
        bool advancedMode)
    {
        var nextEpisodes = advancedMode ? NextUnwatchedEpisodeIds(root) : new HashSet<string>();
        Walk(root, item =>
        {
            if (!isProtected(item))
            {
                return;
            }

            var userData = item["UserData"] as JObject;
            var played = userData?["Played"]?.Value<bool>() == true;
            if (played)
            {
                return; // already watched: nothing left to spoil
            }

            var id = item["Id"]?.Value<string>();
            var isAdvancedReveal = id is not null && nextEpisodes.Contains(id);
            StripItem(item, userData, revealed, isAdvancedReveal);
        });
    }

    /// <summary>
    /// First-unwatched-episode ids per series over the whole tree (advanced
    /// mode's reveal scope): episodes ordered by (season, episode), the
    /// first with Played != true per SeriesId (falling back to the object id
    /// itself when the payload carries no SeriesId).
    /// </summary>
    public static IReadOnlySet<string> NextUnwatchedEpisodeIds(JToken root)
    {
        var episodes = new List<JObject>();
        Walk(root, item =>
        {
            if (IsType(item, "Episode"))
            {
                episodes.Add(item);
            }
        });

        var result = new HashSet<string>();
        foreach (var group in episodes.GroupBy(episode =>
                     episode["SeriesId"]?.Value<string>() ?? episode["Id"]?.Value<string>() ?? string.Empty))
        {
            var next = group
                .Where(episode => episode["UserData"]?["Played"]?.Value<bool>() != true)
                .OrderBy(episode => episode["ParentIndexNumber"]?.Value<int>() ?? int.MaxValue)
                .ThenBy(episode => episode["IndexNumber"]?.Value<int>() ?? int.MaxValue)
                .FirstOrDefault();
            var id = next?["Id"]?.Value<string>();
            if (!string.IsNullOrEmpty(id))
            {
                result.Add(id!);
            }
        }

        return result;
    }

    private static void StripItem(JObject item, JObject? userData, IReadOnlySet<string> revealed, bool advancedReveal)
    {
        var revealAll = advancedReveal;
        bool Reveals(string category) => revealAll || revealed.Contains(category);

        if (IsType(item, "Episode"))
        {
            if (!Reveals("episodeTitles"))
            {
                item["Name"] = EpisodePlaceholder(item);
            }

            if (!Reveals("descriptions"))
            {
                item["Overview"] = GuardedOverview;
            }
        }
        else if (IsType(item, "Season"))
        {
            if (!Reveals("seasonTitles"))
            {
                item["Name"] = SeasonPlaceholder(item);
            }

            if (!Reveals("descriptions"))
            {
                item["Overview"] = GuardedOverview;
            }
        }
        else if (IsType(item, "Movie"))
        {
            if (!Reveals("descriptions"))
            {
                item["Overview"] = GuardedOverview;
            }
        }

        // Series/BoxSet keep their names and overviews (title-level copy);
        // the spoiler surface on those objects is ratings and taglines.
        if (!Reveals("tags"))
        {
            if (item["Taglines"] is not null)
            {
                item["Taglines"] = new JArray();
            }

            if (item["Tags"] is not null)
            {
                item["Tags"] = new JArray();
            }
        }

        if (!Reveals("ratings"))
        {
            if (item["CommunityRating"] is not null)
            {
                item["CommunityRating"] = null;
            }

            if (item["CriticRating"] is not null)
            {
                item["CriticRating"] = null;
            }
        }

        if (!Reveals("airDates"))
        {
            if (item["PremiereDate"] is not null)
            {
                item["PremiereDate"] = null;
            }

            if (item["EndDate"] is not null)
            {
                item["EndDate"] = null;
            }
        }

        if (!Reveals("cast") && item["People"] is not null)
        {
            item["People"] = new JArray();
        }

        if (!Reveals("chapterTitles"))
        {
            StripChapterTitles(item, userData);
        }

        StripStreamTitles(item);
    }

    /// <summary>Chapter names stay hidden until saved position strictly passes the chapter start.</summary>
    private static void StripChapterTitles(JObject item, JObject? userData)
    {
        if (item["Chapters"] is not JArray chapters)
        {
            return;
        }

        var position = userData?["PlaybackPositionTicks"]?.Value<long>() ?? 0L;
        for (var i = 0; i < chapters.Count; i++)
        {
            if (chapters[i] is not JObject chapter)
            {
                continue;
            }

            var start = chapter["StartPositionTicks"]?.Value<long>() ?? 0L;
            if (position <= start)
            {
                chapter["Name"] = "Chapter " + (i + 1);
            }
        }
    }

    /// <summary>Stream display titles carry filename spoilers; the stream type is the safe label.</summary>
    private static void StripStreamTitles(JObject item)
    {
        if (item["MediaStreams"] is not JArray streams)
        {
            return;
        }

        foreach (var stream in streams.OfType<JObject>())
        {
            var type = stream["Type"]?.Value<string>();
            if (!string.IsNullOrEmpty(type) && stream["DisplayTitle"] is not null)
            {
                stream["DisplayTitle"] = type;
            }
        }
    }

    /// <summary>"Season X, Episode Y" (parts omitted when the payload lacks the indexes).</summary>
    public static string EpisodePlaceholder(JObject episode)
    {
        var season = episode["ParentIndexNumber"]?.Value<int?>();
        var number = episode["IndexNumber"]?.Value<int?>();
        var parts = new List<string>();
        if (season is not null)
        {
            parts.Add("Season " + season.Value);
        }

        if (number is not null)
        {
            parts.Add("Episode " + number.Value);
        }

        return parts.Count > 0 ? string.Join(", ", parts) : "Episode";
    }

    /// <summary>"Season N" positional placeholder.</summary>
    public static string SeasonPlaceholder(JObject season)
        => season["IndexNumber"]?.Value<int?>() is { } number ? "Season " + number : "Season";

    private static bool IsType(JObject item, string type)
        => string.Equals(item["Type"]?.Value<string>(), type, StringComparison.OrdinalIgnoreCase);

    /// <summary>Depth-first walk invoking <paramref name="visit"/> on every JSON object that looks like an item (carries Id + Type).</summary>
    private static void Walk(JToken token, Action<JObject> visit)
    {
        switch (token)
        {
            case JArray array:
                foreach (var child in array)
                {
                    Walk(child, visit);
                }

                break;
            case JObject obj:
                if (obj["Id"] is not null && obj["Type"] is not null)
                {
                    visit(obj);
                }

                foreach (var child in obj.Properties().Select(property => property.Value))
                {
                    Walk(child, visit);
                }

                break;
        }
    }
}
