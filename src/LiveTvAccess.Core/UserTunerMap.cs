using System;
using System.Collections.Generic;
using System.Linq;

namespace LiveTvAccess.Core;

/// <summary>
/// Which tuners each user is assigned to. Users not in the map have no tuner.
/// </summary>
public sealed class UserTunerMap
{
    private readonly Dictionary<Guid, IReadOnlyList<string>> _userToTuners;

    /// <summary>
    /// Initializes a new instance of the <see cref="UserTunerMap"/> class with one tuner per user.
    /// </summary>
    /// <param name="tunerKeys">All known tuner keys.</param>
    /// <param name="assignments">User id to tuner key. Every tuner key must be in <paramref name="tunerKeys"/>.</param>
    public UserTunerMap(IEnumerable<string> tunerKeys, IEnumerable<KeyValuePair<Guid, string>> assignments)
        : this(tunerKeys, (assignments ?? throw new ArgumentNullException(nameof(assignments))).Select(a => (a.Key, (IReadOnlyList<string>)[a.Value])))
    {
    }

    private UserTunerMap(IEnumerable<string> tunerKeys, IEnumerable<(Guid UserId, IReadOnlyList<string> TunerKeys)> assignments)
    {
        ArgumentNullException.ThrowIfNull(tunerKeys);

        TunerKeys = tunerKeys.Select(TunerTags.NormalizeKey).Distinct(StringComparer.Ordinal).ToArray();
        _userToTuners = new Dictionary<Guid, IReadOnlyList<string>>();
        foreach (var (userId, assigned) in assignments)
        {
            var keys = assigned.Select(TunerTags.NormalizeKey).Distinct(StringComparer.Ordinal).ToArray();
            var unknown = keys.FirstOrDefault(k => !TunerKeys.Contains(k, StringComparer.Ordinal));
            if (unknown is not null)
            {
                throw new ArgumentException($"User {userId} is assigned to unknown tuner '{unknown}'.", nameof(assignments));
            }

            if (!_userToTuners.TryAdd(userId, keys))
            {
                throw new ArgumentException($"User {userId} is assigned more than once.", nameof(assignments));
            }
        }
    }

    /// <summary>
    /// Gets all known tuner keys (normalized).
    /// </summary>
    public IReadOnlyList<string> TunerKeys { get; }

    /// <summary>
    /// Gets the number of users with a tuner.
    /// </summary>
    public int AssignedUserCount => _userToTuners.Count;

    /// <summary>
    /// Gets how many users are assigned to a tuner.
    /// </summary>
    /// <param name="tunerKey">The tuner key.</param>
    /// <returns>The user count.</returns>
    public int UserCountOf(string tunerKey) => _userToTuners.Values.Count(keys => keys.Contains(tunerKey, StringComparer.Ordinal));

    /// <summary>
    /// Gets the tuner keys assigned to a user.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <returns>The tuner keys; empty if the user has no tuner.</returns>
    public IReadOnlyList<string> GetTuners(Guid userId)
    {
        return _userToTuners.TryGetValue(userId, out var keys) ? keys : [];
    }

    /// <summary>
    /// Gets the tags to block for a user, including every tag the plugin has ever owned (history) except those of
    /// the user's own tuners.
    /// </summary>
    /// <param name="userId">The user.</param>
    /// <param name="ownedTags">The tags the plugin owns, history included.</param>
    /// <returns>The tags to block.</returns>
    public IReadOnlyList<string> GetBlockedTags(Guid userId, IReadOnlySet<string> ownedTags)
    {
        ArgumentNullException.ThrowIfNull(ownedTags);
        var own = GetTuners(userId).Select(TunerTags.ForTuner).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return GetBlockedTags(userId)
            .Concat(ownedTags)
            .Where(t => !own.Contains(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Gets the channel tags a user must not see: every tuner's tag except those of their own tuners, plus
    /// <see cref="TunerTags.Unassigned"/>. A user with no tuner gets every tuner's tag (deny by default).
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <returns>The blocked tags.</returns>
    public IReadOnlyList<string> GetBlockedTags(Guid userId)
    {
        var own = GetTuners(userId);
        return TunerKeys.Where(k => !own.Contains(k, StringComparer.Ordinal)).Select(TunerTags.ForTuner).Append(TunerTags.Unassigned).ToArray();
    }

    /// <summary>
    /// Builds a map from configured entries, skipping (with a warning) any entry that is null, has no user id,
    /// or conflicts with another entry for the same user, and any invalid or unknown tuner in an entry. A bad entry
    /// never affects other users. Several tuners for one user belong in one entry: separate entries that disagree are
    /// ambiguous (names that resolve to the same account), so that user gets none.
    /// </summary>
    /// <param name="tunerKeys">All known tuner keys.</param>
    /// <param name="entries">The configured entries (may contain nulls).</param>
    /// <param name="warn">Receives one message per skipped or merged entry.</param>
    /// <returns>The map.</returns>
    public static UserTunerMap FromEntries(IEnumerable<string> tunerKeys, IEnumerable<UserTunerEntry?> entries, Action<string> warn)
    {
        ArgumentNullException.ThrowIfNull(tunerKeys);
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(warn);

        var keys = tunerKeys.Select(TunerTags.NormalizeKey).Distinct(StringComparer.Ordinal).ToArray();
        var byUser = new Dictionary<Guid, List<(string[] Keys, string Label)>>();
        var index = 0;
        foreach (var entry in entries)
        {
            index++;
            if (entry is null)
            {
                warn($"user entry #{index} is empty; skipped");
                continue;
            }

            var label = string.IsNullOrWhiteSpace(entry.Label) ? $"#{index}" : $"'{entry.Label}'";
            if (entry.UserId == Guid.Empty)
            {
                warn($"user entry {label} has no user id (unknown user, or saved before ids were resolved); skipped");
                continue;
            }

            var valid = new List<string>();
            foreach (var configured in entry.TunerKeys.DefaultIfEmpty(null))
            {
                string key;
                try
                {
                    key = TunerTags.NormalizeKey(configured!);
                }
                catch (ArgumentException)
                {
                    warn($"user entry {label} has an invalid tuner key '{configured}'; skipped");
                    continue;
                }

                if (!keys.Contains(key, StringComparer.Ordinal))
                {
                    warn($"user entry {label} names unknown tuner '{key}'; skipped");
                    continue;
                }

                if (!valid.Contains(key, StringComparer.Ordinal))
                {
                    valid.Add(key);
                }
            }

            if (valid.Count == 0)
            {
                continue;
            }

            if (!byUser.TryGetValue(entry.UserId, out var list))
            {
                byUser[entry.UserId] = list = new List<(string[] Keys, string Label)>();
            }

            list.Add((valid.ToArray(), label));
        }

        var assignments = new List<(Guid UserId, IReadOnlyList<string> TunerKeys)>();
        foreach (var (userId, list) in byUser)
        {
            var granted = list[0].Keys;
            var labels = string.Join(", ", list.Select(e => e.Label));
            if (list.Any(e => !granted.ToHashSet(StringComparer.Ordinal).SetEquals(e.Keys)))
            {
                warn($"user {userId} ({labels}) has several entries with different tuners ({string.Join(", ", list.SelectMany(e => e.Keys).Distinct(StringComparer.Ordinal))}); no tuner granted. Put all of a user's tuners in one entry");
                continue;
            }

            if (list.Count > 1)
            {
                warn($"user {userId} ({labels}) is listed {list.Count} times for '{string.Join(", ", granted)}'; using it once");
            }

            assignments.Add((userId, granted));
        }

        return new UserTunerMap(keys, assignments);
    }
}
