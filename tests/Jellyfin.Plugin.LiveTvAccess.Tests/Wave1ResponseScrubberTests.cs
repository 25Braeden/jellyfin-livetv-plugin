using System;
using System.Collections.Generic;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.LiveTvAccess.Filters;
using LiveTvAccess.Core;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Session;
using Xunit;

namespace Jellyfin.Plugin.LiveTvAccess.Tests;

public class Wave1ResponseScrubberTests
{
    private const string Upstream = "http://alice:secret@provider.example/live/1.ts?password=secret";

    [Fact]
    public void LiveTvItemPaths_AreScrubbedAcrossItemAndSessionShapes()
    {
        BaseItemDto LiveItem() => new() { Type = BaseItemKind.TvChannel, Path = Upstream };
        var query = new QueryResult<BaseItemDto>([
            LiveItem(),
            new BaseItemDto { Type = BaseItemKind.Movie, Path = "/media/movie.mkv" },
        ]);
        var session = new SessionInfoDto
        {
            NowPlayingItem = LiveItem(),
            NowViewingItem = LiveItem(),
            NowPlayingQueueFullItems = [LiveItem()],
        };

        var scrubbedQuery = Assert.IsType<QueryResult<BaseItemDto>>(ResponseScrubber.Scrub(query));
        var scrubbedSession = Assert.IsType<SessionInfoDto>(ResponseScrubber.Scrub(session));

        Assert.Null(scrubbedQuery.Items[0].Path);
        Assert.Equal("/media/movie.mkv", scrubbedQuery.Items[1].Path);
        Assert.Null(scrubbedSession.NowPlayingItem!.Path);
        Assert.Null(scrubbedSession.NowViewingItem!.Path);
        Assert.Null(scrubbedSession.NowPlayingQueueFullItems![0].Path);
        Assert.Equal(Upstream, query.Items[0].Path);
        Assert.Equal(Upstream, session.NowPlayingItem.Path);
        Assert.Equal(Upstream, session.NowViewingItem.Path);
        Assert.Equal(Upstream, session.NowPlayingQueueFullItems[0].Path);
    }

    [Fact]
    public void LiveTvMediaSourceMarkers_AreCaseInsensitive()
    {
        var prefix = JellyfinIds.LiveTvProviderPrefix.ToUpperInvariant();
        var response = new PlaybackInfoResponse
        {
            MediaSources =
            [
                new MediaSourceInfo { Path = Upstream, OpenToken = prefix + "_LiveTvChannel_x" },
                new MediaSourceInfo { Path = Upstream, LiveStreamId = prefix + "_service_source" },
                new MediaSourceInfo { Path = "/livetv/livestreamfiles/abc/stream.ts", EncoderPath = Upstream },
            ],
        };

        var scrubbed = Assert.IsType<PlaybackInfoResponse>(ResponseScrubber.Scrub(response));

        Assert.All(scrubbed.MediaSources, source =>
        {
            Assert.Null(source.Path);
            Assert.Null(source.EncoderPath);
            Assert.Empty(source.RequiredHttpHeaders);
        });
    }

    [Fact]
    public void PlayStateAndNonLiveItemPaths_ArePreserved()
    {
        var session = new SessionInfoDto
        {
            PlayState = new PlayerStateInfo { LiveStreamId = JellyfinIds.LiveTvProviderPrefix + "_stream" },
            NowPlayingItem = new BaseItemDto { Type = BaseItemKind.Movie, Path = "/media/movie.mkv" },
        };

        var result = ResponseScrubber.Scrub(session);

        Assert.Same(session, result);
        Assert.Equal(JellyfinIds.LiveTvProviderPrefix + "_stream", session.PlayState.LiveStreamId);
        Assert.Equal("/media/movie.mkv", session.NowPlayingItem.Path);
    }

    [Fact]
    public void LiveTvOptions_BlankAllProviderLocationsAndCredentialsOnACopy()
    {
        var options = new LiveTvOptions
        {
            TunerHosts = [new TunerHostInfo { Url = Upstream, Source = "provider-source" }],
            ListingProviders =
            [
                new ListingsProviderInfo
                {
                    Path = Upstream,
                    Username = "alice",
                    Password = "secret",
                    ListingsId = "provider-listing",
                },
            ],
        };

        var scrubbed = Assert.IsType<LiveTvOptions>(ResponseScrubber.Scrub(options));
        var host = Assert.Single(scrubbed.TunerHosts);
        var provider = Assert.Single(scrubbed.ListingProviders);

        Assert.Equal(string.Empty, host.Url);
        Assert.Equal(string.Empty, host.Source);
        Assert.Equal(string.Empty, provider.Path);
        Assert.Equal(string.Empty, provider.Username);
        Assert.Equal(string.Empty, provider.Password);
        Assert.Equal(string.Empty, provider.ListingsId);
        Assert.Equal(Upstream, options.TunerHosts[0].Url);
        Assert.Equal(Upstream, options.ListingProviders[0].Path);
    }

    [Theory]
    [InlineData("livetv", "getchannel")]
    [InlineData("LIVETV", "GETCHANNEL")]
    [InlineData("session", "getsessions")]
    [InlineData("MEDIAINFO", "getpostedplaybackinfo")]
    public void SensitiveEndpoints_AreClassifiedCaseInsensitively(string controller, string action)
    {
        Assert.True(ResponseScrubber.IsSensitive(controller, action, new Dictionary<string, object?>(), out var exact));
        Assert.Null(exact);
    }
}
