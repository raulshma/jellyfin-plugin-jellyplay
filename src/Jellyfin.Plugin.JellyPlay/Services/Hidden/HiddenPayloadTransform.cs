using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Jellyfin.Plugin.JellyPlay.Services.Hidden;

/// <summary>
/// The pure JSON half of Hidden Content (Wave 3.2): drops suppressed items
/// (direct id, series inheritance, hidden people) from item arrays —
/// root arrays (Resume/Latest/Suggestions) and `Items` arrays of query
/// results (with `TotalRecordCount` decremented to match) — and filters
/// `People` cast arrays. Emptied containers stay; clients collapse empty
/// home rows. The middleware owns transport; this type owns the fold.
/// </summary>
public static class HiddenPayloadTransform
{
    public static void Apply(
        JToken root,
        IReadOnlySet<string> itemIds,
        IReadOnlySet<string> seriesIds,
        IReadOnlySet<string> personIds)
    {
        Visit(root, itemIds, seriesIds, personIds);
    }

    private static void Visit(JToken token, IReadOnlySet<string> itemIds, IReadOnlySet<string> seriesIds, IReadOnlySet<string> personIds)
    {
        switch (token)
        {
            case JArray array:
                FilterArray(array, itemIds, seriesIds, personIds);
                foreach (var child in array)
                {
                    Visit(child, itemIds, seriesIds, personIds);
                }

                break;
            case JObject obj:
                // Query-result shape: filter the Items array + fix the total.
                if (obj["Items"] is JArray items)
                {
                    var removed = FilterArray(items, itemIds, seriesIds, personIds);
                    if (removed > 0 && obj["TotalRecordCount"]?.Value<int?>() is { } total)
                    {
                        obj["TotalRecordCount"] = Math.Max(0, total - removed);
                    }
                }

                // Cast arrays ride on every item object.
                if (obj["People"] is JArray people)
                {
                    FilterPeople(people, personIds);
                }

                foreach (var child in obj.Properties().Select(property => property.Value).ToList())
                {
                    Visit(child, itemIds, seriesIds, personIds);
                }

                break;
        }
    }

    /// <summary>Removes suppressed elements in place; returns the removal count.</summary>
    private static int FilterArray(JArray array, IReadOnlySet<string> itemIds, IReadOnlySet<string> seriesIds, IReadOnlySet<string> personIds)
    {
        var removed = 0;
        for (var i = array.Count - 1; i >= 0; i--)
        {
            if (array[i] is JObject item && IsSuppressed(item, itemIds, seriesIds, personIds))
            {
                array.RemoveAt(i);
                removed++;
            }
        }

        return removed;
    }

    private static void FilterPeople(JArray people, IReadOnlySet<string> personIds)
    {
        if (personIds.Count == 0)
        {
            return;
        }

        for (var i = people.Count - 1; i >= 0; i--)
        {
            var id = (people[i] as JObject)?["Id"]?.Value<string>();
            if (!string.IsNullOrEmpty(id) && personIds.Contains(id!))
            {
                people.RemoveAt(i);
            }
        }
    }

    /// <summary>Suppression verdict over one item object: hidden directly, by series, or (persons) by person set.</summary>
    private static bool IsSuppressed(JObject item, IReadOnlySet<string> itemIds, IReadOnlySet<string> seriesIds, IReadOnlySet<string> personIds)
    {
        var id = item["Id"]?.Value<string>();
        if (string.IsNullOrEmpty(id))
        {
            return false;
        }

        if (itemIds.Contains(id!))
        {
            return true;
        }

        var seriesId = item["SeriesId"]?.Value<string>();
        if (!string.IsNullOrEmpty(seriesId) && seriesIds.Contains(seriesId!))
        {
            return true;
        }

        var type = item["Type"]?.Value<string>();
        return string.Equals(type, "Person", StringComparison.OrdinalIgnoreCase) && personIds.Contains(id!);
    }
}
