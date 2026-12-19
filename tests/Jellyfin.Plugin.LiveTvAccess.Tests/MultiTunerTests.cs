using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Serialization;
using Jellyfin.Plugin.LiveTvAccess.Configuration;
using LiveTvAccess.Core;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.LiveTvAccess.Tests;

/// <summary>0.1.2: several tuners per user, and one live stream per user across them.</summary>
public class MultiTunerTests
{
    /// <summary>The shape 0.1.0.1 stores (two users on one tuner, no list, no limit setting).</summary>
    private const string OldXml = """
        <?xml version="1.0" encoding="utf-8"?>
        <PluginConfiguration xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
          <Tuners><TunerConfig><Key>tuner1</Key><Url>/tuners/tuner1.m3u</Url></TunerConfig></Tuners>
          <Users>
            <UserTunerConfig><UserId>827cdb69-7c3d-42da-a92e-000000000001</UserId><UserName>Home</UserName><TunerKey>tuner1</TunerKey></UserTunerConfig>
          </Users>
          <OwnedTagHistory><string>livetv-unassigned</string><string>livetv-tuner1</string></OwnedTagHistory>
        </PluginConfiguration>
        """;

    private static T Read<T>(string xml)
    {
        using var reader = System.Xml.XmlReader.Create(new StringReader(xml));
        return (T)new XmlSerializer(typeof(T)).Deserialize(reader)!;
    }

    private static string StreamOf(MediaBrowser.Controller.LiveTv.LiveTvChannel channel)
        => JellyfinIds.LiveTvStreamId(JellyfinIds.M3uMediaSourceId(channel.ExternalId)!);

    /// <summary>User A on both tuners, B on tuner 2; and open streams that know when they were closed.</summary>
    private static World TwoTuners(bool limit = true)
    {
        var w = new World();
        var instances = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        w.MediaSourcesFake.Handlers["GetLiveStreamInfo"] = args =>
        {
            if (args[0] is not string id || !w.LiveStreams.TryGetValue(id, out var host))
            {
                instances.Remove(args[0] as string ?? string.Empty);
                return null;
            }

            if (!instances.TryGetValue(id, out var unique))
            {
                instances[id] = unique = Guid.NewGuid().ToString("N");
            }

            var (stream, fake) = Fake<ILiveStream>.Create();
            fake.Handlers["get_TunerHostId"] = _ => host;
            fake.Handlers["get_EnableStreamSharing"] = _ => true;
            fake.Handlers["get_UniqueId"] = _ => unique;
            return stream;
        };
        var config = World.DefaultConfig();
        config.LimitUsersToOneStream = limit;
        config.Users = [new UserTunerConfig { UserName = "A", TunerKeys = ["tuner1", "tuner2"] }, new UserTunerConfig { UserName = "B", TunerKey = "tuner2" }];
        w.SetConfig(config);
        return w;
    }

    /// <summary>Runs a request whose action opens <paramref name="opens"/>; returns the refusal status, or null.</summary>
    private static async Task<int?> Run(World w, Guid user, string controller, string action, Dictionary<string, object?> args, string? opens = null, string host = "host1", Func<Task>? during = null, params string[] route)
    {
        var filter = new Filters.LiveTvAccessFilter(w.Access, w.Streams, w.Signals, w.Health, NullLogger<Filters.LiveTvAccessFilter>.Instance);
        var context = World.Context(World.Principal(user), args, "GET", null, controller, action, route);
        await filter.OnActionExecutionAsync(context, async () =>
        {
            if (opens is not null)
            {
                w.LiveStreams[opens] = host;
            }

            if (during is not null)
            {
                await during();
            }

            return new Microsoft.AspNetCore.Mvc.Filters.ActionExecutedContext(context, [], context.Controller) { Result = new OkResult() };
        });
        return (context.Result as ContentResult)?.StatusCode;
    }

    private static Task<int?> Open(World w, Guid user, MediaBrowser.Controller.LiveTv.LiveTvChannel channel, Func<Task>? during = null)
        => Run(w, user, "Videos", "GetVideoStream", new() { ["itemId"] = channel.Id }, StreamOf(channel), channel == w.Tuner1Channel ? "host1" : "host2", during, "itemId");

    private static Task<int?> Stop(World w, Guid user, string stream)
        => Run(w, user, "Playstate", "ReportPlaybackStopped", new() { ["playbackStopInfo"] = new PlaybackStopInfo { LiveStreamId = stream } });

    private static SessionInfo Playing(World w, Guid user, string stream)
    {
        var session = new SessionInfo(w.SessionManager, NullLogger.Instance) { UserId = user, PlayState = new PlayerStateInfo { LiveStreamId = stream } };
        w.Sessions.Add(session);
        return session;
    }

    [Fact]
    public void OldConfig_LoadsUnchanged_AndLimitIsOn()
    {
        var config = Read<PluginConfiguration>(OldXml);
        Assert.Equal(["tuner1"], Assert.Single(config.Users).EffectiveTunerKeys());
        Assert.True(config.LimitUsersToOneStream);
    }

    [Fact]
    public async Task OldConfig_GivesTheSameAccess()
    {
        var w = new World();
        var config = Read<PluginConfiguration>(OldXml);
        config.Users[0].UserId = w.UserA.Id;

        // Loaded from disk: not passed through UpdateConfiguration.
        w.Plugin.Configuration.Tuners = config.Tuners;
        w.Plugin.Configuration.Users = config.Users;
        w.Access.Invalidate();
        Assert.Null(await Open(w, w.UserA.Id, w.Tuner1Channel));
        Assert.Equal(403, await Open(w, w.UserA.Id, w.Tuner2Channel));
    }

    [Fact]
    public void Saving_KeepsTheListAndTheOldField_SoAnOlderVersionStillLoads()
    {
        var w = TwoTuners();
        var a = w.Plugin.Configuration.Users.Single(u => u.UserId == w.UserA.Id);
        Assert.Equal(["tuner1", "tuner2"], a.TunerKeys);
        Assert.Equal("tuner1", a.TunerKey);
        var b = w.Plugin.Configuration.Users.Single(u => u.UserId == w.UserB.Id);
        Assert.Equal(["tuner2"], b.TunerKeys);

        var text = new StringBuilder();
        using (var writer = new StringWriter(text))
        {
            new XmlSerializer(typeof(PluginConfiguration)).Serialize(writer, w.Plugin.Configuration);
        }

        var again = Read<PluginConfiguration>(text.ToString());
        Assert.Equal(["tuner1", "tuner2"], again.Users.Single(u => u.UserId == w.UserA.Id).EffectiveTunerKeys());
    }

    [Fact]
    public void ClientThatOnlyKnowsTheOldField_CanStillChangeIt()
    {
        var entry = new UserTunerConfig { TunerKey = "tuner2", TunerKeys = ["tuner1"] };
        Assert.Equal(["tuner2"], entry.EffectiveTunerKeys());
    }

    [Fact]
    public async Task UserWithTwoTuners_OpensBoth_OneTunerUserIsUnchanged()
    {
        var w = TwoTuners(limit: false);
        Assert.Null(await Open(w, w.UserA.Id, w.Tuner1Channel));
        Assert.Null(await Open(w, w.UserA.Id, w.Tuner2Channel));
        Assert.Equal(403, await Open(w, w.UserB.Id, w.Tuner1Channel));
        Assert.Equal(403, await Open(w, w.UserC.Id, w.Tuner1Channel));
    }

    [Fact]
    public async Task Limit_RefusesASecondStream_OnAnyTuner_UntilTheFirstCloses()
    {
        var w = TwoTuners();
        Assert.Null(await Open(w, w.UserA.Id, w.Tuner1Channel));
        Assert.Equal(409, await Open(w, w.UserA.Id, w.Tuner2Channel));
        Assert.Null(await Open(w, w.UserA.Id, w.Tuner1Channel)); // same channel, second device
        Assert.Null(await Open(w, w.UserB.Id, w.Tuner2Channel)); // another user

        w.LiveStreams.Remove(StreamOf(w.Tuner1Channel));
        Assert.Null(await Open(w, w.UserA.Id, w.Tuner2Channel));
    }

    [Fact]
    public async Task Limit_DoesNotApplyToAdmins()
    {
        var w = TwoTuners();
        Assert.Null(await Open(w, w.Admin.Id, w.Tuner1Channel));
        Assert.Null(await Open(w, w.Admin.Id, w.Tuner2Channel));
    }

    [Fact]
    public async Task Limit_TwoSimultaneousOpens_OnlyOnePasses()
    {
        var w = TwoTuners();
        int? second = null;
        Assert.Null(await Open(w, w.UserA.Id, w.Tuner1Channel, async () => second = await Open(w, w.UserA.Id, w.Tuner2Channel)));
        Assert.Equal(409, second);
    }

    [Fact]
    public async Task Limit_PlaybackInfo_CountsOnlyWhenItOpens()
    {
        var w = TwoTuners();
        Assert.Null(await Open(w, w.UserA.Id, w.Tuner1Channel));
        Dictionary<string, object?> Args(bool open) => new() { ["itemId"] = w.Tuner2Channel.Id, ["playbackInfoDto"] = new PlaybackBody { AutoOpenLiveStream = open } };
        Assert.Null(await Run(w, w.UserA.Id, "MediaInfo", "GetPostedPlaybackInfo", Args(false), null, "host2", null, "itemId"));
        Assert.Equal(409, await Run(w, w.UserA.Id, "MediaInfo", "GetPostedPlaybackInfo", Args(true), null, "host2", null, "itemId"));
    }

    [Fact]
    public async Task Limit_JoiningSomeoneElsesOpenStream_Counts()
    {
        var w = TwoTuners();
        Assert.Null(await Open(w, w.UserB.Id, w.Tuner2Channel));
        Assert.Null(await Open(w, w.UserA.Id, w.Tuner1Channel));
        var join = new Dictionary<string, object?> { ["itemId"] = w.Tuner2Channel.Id, ["liveStreamId"] = StreamOf(w.Tuner2Channel) };
        Assert.Equal(409, await Run(w, w.UserA.Id, "Videos", "GetVideoStream", join, null, "host2", null, "itemId"));
    }

    [Fact]
    public async Task Limit_SharedStream_StopsCountingWhenThisUserStops()
    {
        // A and B watch the same channel. A stops; B keeps Jellyfin's stream open.
        var w = TwoTuners();
        var stream = StreamOf(w.Tuner2Channel);
        Assert.Null(await Open(w, w.UserB.Id, w.Tuner2Channel));
        Assert.Null(await Open(w, w.UserA.Id, w.Tuner2Channel));
        var session = Playing(w, w.UserA.Id, stream);
        Assert.Equal(409, await Open(w, w.UserA.Id, w.Tuner1Channel));

        session.PlayState = new PlayerStateInfo();
        Assert.Null(await Stop(w, w.UserA.Id, stream));
        Assert.Null(await Open(w, w.UserA.Id, w.Tuner1Channel));
    }

    [Fact]
    public async Task Limit_SharedStream_WithoutAStopReport_ExpiresAfterTheGrace()
    {
        var w = TwoTuners();
        w.Streams.ReportGrace = TimeSpan.FromMilliseconds(-1);
        Assert.Null(await Open(w, w.UserB.Id, w.Tuner2Channel));
        Assert.Null(await Open(w, w.UserA.Id, w.Tuner2Channel));
        Assert.Null(await Open(w, w.UserA.Id, w.Tuner1Channel));
    }

    [Fact]
    public async Task Limit_StopOnOneDevice_StillCountsForTheOther_AndForAnUnsharedOpenStream()
    {
        var w = TwoTuners();
        var stream = StreamOf(w.Tuner2Channel);
        Assert.Null(await Open(w, w.UserA.Id, w.Tuner2Channel));
        Assert.Null(await Stop(w, w.UserA.Id, stream)); // still open for A alone
        Assert.Equal(409, await Open(w, w.UserA.Id, w.Tuner1Channel));

        Assert.Null(await Open(w, w.UserB.Id, w.Tuner2Channel));
        Playing(w, w.UserA.Id, stream); // A's other device
        Assert.Null(await Stop(w, w.UserA.Id, stream));
        Assert.Equal(409, await Open(w, w.UserA.Id, w.Tuner1Channel));
    }

    [Fact]
    public async Task Limit_FailedOpen_DoesNotCount()
    {
        var w = TwoTuners();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(w, w.UserA.Id, "Videos", "GetVideoStream", new() { ["itemId"] = w.Tuner1Channel.Id }, null, "host1", () => throw new InvalidOperationException(), "itemId"));
        Assert.Null(await Open(w, w.UserA.Id, w.Tuner2Channel));
    }

    /// <summary>A game of a channel plugin such as Sports Hub, as Jellyfin stores it.</summary>
    private static Video Game(World w, string name, bool live = true)
        => w.AddItem(new Video { Id = Guid.NewGuid(), Name = name, ChannelId = Guid.NewGuid(), Tags = live ? ["livestream"] : [] });

    private static Task<int?> Play(World w, Guid user, Video game, string controller = "DynamicHls", string action = "GetLiveHlsStream", Func<Task>? during = null)
        => Run(w, user, controller, action, new() { ["itemId"] = game.Id }, null, "host1", during, "itemId");

    private static Task<int?> StopItem(World w, Guid user, Video game)
        => Run(w, user, "Playstate", "ReportPlaybackStopped", new() { ["playbackStopInfo"] = new PlaybackStopInfo { ItemId = game.Id } });

    [Fact]
    public async Task Limit_LiveChannelItem_CountsLikeAChannel_BothWays()
    {
        var w = TwoTuners();
        var game = Game(w, "Game 1");
        Assert.Null(await Play(w, w.UserA.Id, game));
        Assert.Null(await Play(w, w.UserA.Id, game)); // the next HLS request, or a second device
        Assert.Equal(409, await Open(w, w.UserA.Id, w.Tuner1Channel));
        Assert.Equal(409, await Play(w, w.UserA.Id, Game(w, "Game 2")));
        Assert.Null(await Open(w, w.UserB.Id, w.Tuner2Channel));

        Assert.Null(await StopItem(w, w.UserA.Id, game));
        Assert.Null(await Open(w, w.UserA.Id, w.Tuner1Channel));
        Assert.Equal(409, await Play(w, w.UserA.Id, game));
    }

    [Fact]
    public async Task Limit_LiveChannelItem_DoesNotApplyToAdmins_OrWhenOff_OrToOtherVideos()
    {
        var w = TwoTuners();
        Assert.Null(await Open(w, w.Admin.Id, w.Tuner1Channel));
        Assert.Null(await Play(w, w.Admin.Id, Game(w, "Game 1")));

        Assert.Null(await Open(w, w.UserA.Id, w.Tuner1Channel));
        Assert.Null(await Play(w, w.UserA.Id, Game(w, "A podcast episode", live: false)));

        w = TwoTuners(limit: false);
        Assert.Null(await Open(w, w.UserA.Id, w.Tuner1Channel));
        Assert.Null(await Play(w, w.UserA.Id, Game(w, "Game 1")));
    }

    [Fact]
    public async Task Limit_LiveChannelItem_PlaybackInfo_IsRefusedEarly_AndDoesNotCount()
    {
        var w = TwoTuners();
        var game = Game(w, "Game 1");
        Dictionary<string, object?> Args() => new() { ["itemId"] = game.Id, ["playbackInfoDto"] = new PlaybackBody { AutoOpenLiveStream = true } };
        Task<int?> Info() => Run(w, w.UserA.Id, "MediaInfo", "GetPostedPlaybackInfo", Args(), null, "host1", null, "itemId");
        Assert.Null(await Info());
        Assert.Null(await Open(w, w.UserA.Id, w.Tuner1Channel));
        Assert.Equal(409, await Info());
    }

    [Fact]
    public async Task Limit_LiveChannelItem_TwoSimultaneousStarts_OnlyOnePasses()
    {
        var w = TwoTuners();
        int? second = null;
        Assert.Null(await Play(w, w.UserA.Id, Game(w, "Game 1"), during: async () => second = await Open(w, w.UserA.Id, w.Tuner1Channel)));
        Assert.Equal(409, second);
    }

    [Fact]
    public async Task Limit_LiveChannelItem_FailedRequest_DoesNotCount()
    {
        var w = TwoTuners();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Play(w, w.UserA.Id, Game(w, "Game 1"), during: () => throw new InvalidOperationException()));
        Assert.Null(await Open(w, w.UserA.Id, w.Tuner1Channel));
    }

    [Fact]
    public async Task Limit_LiveChannelItem_CountsWhileTheAppReportsPlayingIt_ThenExpires()
    {
        var w = TwoTuners();
        w.Streams.ReportGrace = TimeSpan.FromMilliseconds(-1);
        var game = Game(w, "Game 1");
        var session = new SessionInfo(w.SessionManager, NullLogger.Instance)
        {
            UserId = w.UserA.Id,
            NowPlayingItem = new MediaBrowser.Model.Dto.BaseItemDto { Id = game.Id },
            LastPlaybackCheckIn = DateTime.UtcNow,
        };
        w.Sessions.Add(session);
        Assert.Null(await Play(w, w.UserA.Id, game));
        Assert.Equal(409, await Open(w, w.UserA.Id, w.Tuner1Channel));

        session.LastPlaybackCheckIn = DateTime.UtcNow.AddMinutes(-3); // the app went away without a stop report
        Assert.Null(await Open(w, w.UserA.Id, w.Tuner1Channel));
    }

    [Fact]
    public void Limit_LiveChannelItem_DirectStream_CountsUntilTheResponseEnds()
    {
        var w = TwoTuners();
        var (a, game, other) = (w.UserA.Id, Guid.NewGuid(), Guid.NewGuid());
        Assert.True(w.Streams.TryBeginItem(a, game, true));
        w.Streams.ReleaseItem(a, game); // the stop report can arrive before the connection closes
        Assert.True(w.Streams.IsBusyForItem(a, other));
        w.Streams.EndItem(a, game, false);
        Assert.False(w.Streams.IsBusyForItem(a, other));
    }

    private sealed class PlaybackBody
    {
        public bool? AutoOpenLiveStream { get; set; }
    }
}
