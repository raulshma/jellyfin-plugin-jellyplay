using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Services.Social;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using Xunit;

namespace Jellyfin.Plugin.JellyPlay.Tests;

/// <summary>Wave 3.4 Social: review validation/visibility/average, watched fold, feed filters, favorite de-dupe.</summary>
public sealed class SocialTests : TempDatabaseFixture
{
    private readonly FakeTimeProvider _clock = new();
    private readonly SocialConfig _config = new();

    public SocialTests() : base("social")
    {
    }

    private SocialService Service() => new(_db, () => _config, clock: _clock);

    [Fact]
    public void ReviewValidation_RatingStepsBodyCapAndPresence()
    {
        Assert.True(SocialService.IsValidRatingInput(4.5, null));
        Assert.True(SocialService.IsValidRatingInput(null, "Great"));
        Assert.True(SocialService.IsValidRatingInput(1.0, "ok"));
        Assert.False(SocialService.IsValidRatingInput(4.3, null)); // off-step
        Assert.False(SocialService.IsValidRatingInput(5.5, null)); // over max
        Assert.False(SocialService.IsValidRatingInput(0.5, null)); // under min
        Assert.False(SocialService.IsValidRatingInput(null, null)); // nothing present
        Assert.False(SocialService.IsValidRatingInput(null, new string('x', 2001)));
        Assert.True(SocialService.IsValidRatingInput(null, new string('x', 2000)));
    }

    [Fact]
    public void Upsert_OnePerUserItem_AverageAndActivity()
    {
        var service = Service();
        Assert.NotNull(service.UpsertReview("user1", "item-1", 4.5, "Great"));
        Assert.NotNull(service.UpsertReview("user2", "item-1", 3.5, null));
        // Re-upsert by user1 replaces (one row per user+item).
        Assert.NotNull(service.UpsertReview("user1", "item-1", 5.0, "Even better"));

        var (reviews, average) = service.GetReviewsForItem("item-1", "viewer", viewerIsAdmin: false);
        Assert.Equal(2, reviews.Count);
        // visible mean (5.0 + 3.5) / 2 = 4.25 stars → ×2 = 8.5 on /10.
        Assert.Equal(8.5, average);

        Assert.Null(service.UpsertReview("user1", "item-1", 4.3, null));
        Assert.Null(service.UpsertReview("user1", "", 4.0, null));

        var feed = service.GetActivityForViewer("viewer", viewerIsAdmin: false, sinceTs: null, limit: 50);
        Assert.Equal(3, feed.Count(r => r.Kind == SocialService.ActivityKinds.Reviewed));
    }

    [Fact]
    public void Visibility_DisabledAuthorsHideFromOthersOnly()
    {
        // Pure fold: disabled (true) hides unless switch off; unknown (null) hides too; own rows always show.
        Assert.True(SocialService.IsAuthorVisible("a", "a", authorDisabled: true, hideDisabledAuthors: true));
        Assert.False(SocialService.IsAuthorVisible("a", "b", authorDisabled: true, hideDisabledAuthors: true));
        Assert.False(SocialService.IsAuthorVisible("a", "b", authorDisabled: null, hideDisabledAuthors: true));
        Assert.True(SocialService.IsAuthorVisible("a", "b", authorDisabled: false, hideDisabledAuthors: true));
        Assert.True(SocialService.IsAuthorVisible("a", "b", authorDisabled: true, hideDisabledAuthors: false));

        // Household average ignores rating-less rows and nulls out empty.
        Assert.Null(SocialService.HouseholdAverageOf([]));
        Assert.Null(SocialService.HouseholdAverageOf(
            [new UserReviewRow("1", "u", "i", null, "text", 0, 0)]));
        Assert.Equal(9.0, SocialService.HouseholdAverageOf(
        [
            new UserReviewRow("1", "u", "i", 5.0, "", 0, 0),
            new UserReviewRow("2", "v", "i", 4.0, "", 0, 0)
        ]));
    }

    [Fact]
    public void WatchedFold_FivePercentBar()
    {
        Assert.True(SocialService.ShouldRecordWatched(5_000, 100_000));
        Assert.True(SocialService.ShouldRecordWatched(100_000, 100_000));
        Assert.False(SocialService.ShouldRecordWatched(4_999, 100_000));
        Assert.False(SocialService.ShouldRecordWatched(50_000, null));
        Assert.False(SocialService.ShouldRecordWatched(50_000, 0));
    }

    [Fact]
    public void Activity_OwnOnlyForNonAdmins_AndFavoriteDedupe()
    {
        var service = Service();
        service.RecordWatched("user1", "item-1", "One", positionTicks: 50_000, durationTicks: 100_000);
        service.RecordWatched("user2", "item-2", "Two", positionTicks: 50_000, durationTicks: 100_000);
        service.RecordWatched("user1", "item-3", "Short", positionTicks: 100, durationTicks: 100_000); // below bar
        service.RecordFavorited("user1", "item-1", "One");
        service.RecordFavorited("user1", "item-1", "One"); // de-duped within the hour

        var all = service.GetActivityForViewer("admin", viewerIsAdmin: true, sinceTs: null, limit: 50);
        Assert.Equal(3, all.Count); // 2 watched + 1 favorited

        _config.ActivityFeedOwnOnlyForNonAdmins = true;
        var ownOnly = service.GetActivityForViewer("user1", viewerIsAdmin: false, sinceTs: null, limit: 50);
        Assert.Equal(2, ownOnly.Count);
        Assert.All(ownOnly, row => Assert.Equal("user1", row.UserId));

        // Admins still see everything under own-only.
        var adminView = service.GetActivityForViewer("admin", viewerIsAdmin: true, sinceTs: null, limit: 50);
        Assert.Equal(3, adminView.Count);
    }

    [Fact]
    public void Delete_OwnerAndAdmin()
    {
        var service = Service();
        var mine = service.UpsertReview("user1", "item-1", 4.0, "mine")!;
        var theirs = service.UpsertReview("user2", "item-1", 3.0, "theirs")!;

        Assert.False(service.DeleteReview("user2", mine.Id)); // not the owner
        Assert.True(service.DeleteReview("user1", mine.Id));
        Assert.True(service.AdminDeleteReview(theirs.Id));
        Assert.Empty(service.GetReviewsForItem("item-1", "v", false).Reviews);
    }
}
