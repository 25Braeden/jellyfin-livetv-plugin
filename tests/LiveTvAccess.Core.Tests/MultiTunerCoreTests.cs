using System;
using System.Collections.Generic;
using System.Linq;
using LiveTvAccess.Core;
using Xunit;

namespace LiveTvAccess.Core.Tests;

public class MultiTunerCoreTests
{
    private static readonly Guid UserA = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid UserB = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private static readonly string[] Keys = ["tuner1", "tuner2", "tuner3"];

    private static (UserTunerMap Map, List<string> Warnings) Build(params UserTunerEntry?[] entries)
    {
        var warnings = new List<string>();
        return (UserTunerMap.FromEntries(Keys, entries, warnings.Add), warnings);
    }

    private static Caller User(Guid id) => new(id, IsApiKey: false, IsAdministrator: false, HasLiveTvAccess: true);

    [Fact]
    public void UserWithTwoTuners_ReachesBoth_AndOnlyThose()
    {
        var (map, warnings) = Build(new UserTunerEntry(UserA, ["tuner1", "Tuner2", "tuner1"], "A"), new(UserB, "tuner2", "B"));
        Assert.Empty(warnings);
        Assert.Equal(["tuner1", "tuner2"], map.GetTuners(UserA));
        Assert.Equal(AccessDecision.Allow, AccessPolicy.Decide(User(UserA), map, "tuner1"));
        Assert.Equal(AccessDecision.Allow, AccessPolicy.Decide(User(UserA), map, "tuner2"));
        Assert.Equal(AccessDecision.DenyOtherTuner, AccessPolicy.Decide(User(UserA), map, "tuner3"));
        Assert.Equal(AccessDecision.DenyUnknownTuner, AccessPolicy.Decide(User(UserA), map, null));
        Assert.Equal(AccessDecision.DenyOtherTuner, AccessPolicy.Decide(User(UserB), map, "tuner1"));
        Assert.Equal(1, map.UserCountOf("tuner1"));
        Assert.Equal(2, map.UserCountOf("tuner2"));
        Assert.Equal(2, map.AssignedUserCount);
    }

    [Fact]
    public void BlockedTags_AreEveryTagExceptTheUsersTuners()
    {
        var (map, _) = Build(new UserTunerEntry(UserA, ["tuner1", "tuner2"], "A"));
        var owned = new HashSet<string>(["livetv-tuner1", "livetv-tuner2", "livetv-tuner3", "livetv-old", "livetv-unassigned"], StringComparer.OrdinalIgnoreCase);
        Assert.Equal(["livetv-tuner3", "livetv-unassigned"], map.GetBlockedTags(UserA).Order());
        Assert.Equal(["livetv-old", "livetv-tuner3", "livetv-unassigned"], map.GetBlockedTags(UserA, owned).Order());
    }

    [Fact]
    public void UnknownTunerInAList_IsSkipped_TheRestStay()
    {
        var (map, warnings) = Build(new UserTunerEntry(UserA, ["gone", "tuner2"], "A"));
        Assert.Equal(["tuner2"], map.GetTuners(UserA));
        Assert.Single(warnings);
    }

    [Fact]
    public void EmptyList_GrantsNothing()
    {
        var (map, warnings) = Build(new UserTunerEntry(UserA, [], "A"));
        Assert.Empty(map.GetTuners(UserA));
        Assert.Equal(AccessDecision.DenyNoTuner, AccessPolicy.Decide(User(UserA), map, "tuner1"));
        Assert.Single(warnings);
    }
}
