using System.Collections.Generic;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace Jellyfin.Plugin.LiveTvAccess.Tests;

public class Wave1AccessTests
{
    [Fact]
    public async Task JsonBody_LegacyParamsLiveStreamId_IsCheckedAgainstTheCaller()
    {
        var w = new World();
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new { Params = World.Params(22, World.Tuner2StreamId) }));
        var args = new Dictionary<string, object?>
        {
            ["itemId"] = w.Movie.Id,
            ["body"] = json.RootElement.Clone(),
        };

        var result = await w.RunAt(World.Principal(w.UserA.Id), args, "Videos", "GetVideoStream", "GET", null, "itemId");

        Assert.Equal(403, result.Status);
    }

    [Fact]
    public async Task JsonBody_PlaySessionId_IsCheckedAgainstTheCaller()
    {
        var w = new World();
        var otherTunerJob = w.AddJob(World.Tuner2StreamId);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new { PlaySessionId = otherTunerJob }));
        var args = new Dictionary<string, object?>
        {
            ["itemId"] = w.Movie.Id,
            ["body"] = json.RootElement.Clone(),
        };

        var result = await w.RunAt(World.Principal(w.UserA.Id), args, "Videos", "GetVideoStream", "GET", null, "itemId");

        Assert.Equal(403, result.Status);
    }

    [Theory]
    [InlineData("user")]
    [InlineData("admin")]
    [InlineData("api-key")]
    public async Task UnauthenticatedPrincipal_WithAuthenticationClaims_IsStillAnonymous(string kind)
    {
        var w = new World();
        ClaimsPrincipal principal = kind switch
        {
            "user" => World.Principal(w.UserA.Id, authenticated: false),
            "admin" => World.Principal(w.Admin.Id, authenticated: false),
            _ => World.Principal(null, isApiKey: true, authenticated: false),
        };
        var args = new Dictionary<string, object?> { ["itemId"] = w.Tuner1Channel.Id };

        var result = await w.RunAt(principal, args, "Videos", "GetVideoStream", "GET", null, "itemId");

        Assert.Equal(403, result.Status);
    }
}
