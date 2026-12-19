using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;

namespace Jellyfin.Plugin.LiveTvAccess;

/// <summary>
/// Tracks which open Live TV streams each user is using, across all tuners, so a user can be held to one at a time.
/// Jellyfin itself only limits streams per tuner, and its open streams carry no user.
/// <para>
/// A stream counts for a user from the request that opens (or joins) it until Jellyfin closes it. When somebody else
/// uses the same stream, Jellyfin keeps it open after this user stops; then this user's stop report and sessions decide.
/// Watching one channel on two devices shares one stream, so it counts once.
/// </para>
/// <para>
/// A live item of a channel plugin (a Sports Hub game) opens no such stream: Jellyfin reads its URL directly. It counts
/// while a response for it is being sent, shortly after each HLS request, and while the user's app reports playing it.
/// </para>
/// </summary>
public class UserStreamLimiter
{
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly ISessionManager _sessionManager;
    private readonly object _lock = new();
    private readonly List<Use> _uses = [];
    private readonly List<ItemUse> _items = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="UserStreamLimiter"/> class.
    /// </summary>
    /// <param name="mediaSourceManager">Instance of the <see cref="IMediaSourceManager"/> interface.</param>
    /// <param name="sessionManager">Instance of the <see cref="ISessionManager"/> interface.</param>
    public UserStreamLimiter(IMediaSourceManager mediaSourceManager, ISessionManager sessionManager)
    {
        _mediaSourceManager = mediaSourceManager;
        _sessionManager = sessionManager;
    }

    /// <summary>
    /// Gets or sets how long a stream shared with another user counts before the user's app has reported playback.
    /// </summary>
    internal TimeSpan ReportGrace { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets how recent an app's last playback report must be for a live channel item to count. Apps report
    /// every few seconds; one that went away without a stop report should not block its user for long.
    /// </summary>
    internal TimeSpan CheckInLimit { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Reserves streams for a user before the request that opens or joins them runs. Reserving is atomic, so two
    /// simultaneous opens can't both pass. Every successful call must be followed by <see cref="Complete"/>.
    /// </summary>
    /// <param name="userId">The user (empty for an API key).</param>
    /// <param name="streamIds">The live stream ids the request can open or join.</param>
    /// <param name="enforce">Whether to refuse when the user already uses another stream.</param>
    /// <returns>The reservation, or <c>null</c> if refused.</returns>
    public StreamReservation? TryReserve(Guid userId, IReadOnlyCollection<string> streamIds, bool enforce)
    {
        ArgumentNullException.ThrowIfNull(streamIds);
        lock (_lock)
        {
            Prune();
            if (enforce && IsBusy(userId, streamIds, null))
            {
                return null;
            }

            var wasOpen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var streamId in streamIds)
            {
                if (_mediaSourceManager.GetLiveStreamInfo(streamId) is not null)
                {
                    wasOpen.Add(streamId);
                }

                var use = Find(userId, streamId);
                if (use is null)
                {
                    use = new Use(userId, streamId);
                    _uses.Add(use);
                }

                use.Pending++;
            }

            return new StreamReservation(userId, streamIds, wasOpen);
        }
    }

    /// <summary>
    /// Settles a reservation after its request ran: streams that are open now count for the user.
    /// </summary>
    /// <param name="reservation">The reservation.</param>
    /// <param name="succeeded">Whether the request succeeded. If not, only a stream it left open counts.</param>
    public void Complete(StreamReservation reservation, bool succeeded)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        lock (_lock)
        {
            foreach (var streamId in reservation.StreamIds)
            {
                if (Find(reservation.UserId, streamId) is not { } use)
                {
                    continue;
                }

                use.Pending--;
                if (_mediaSourceManager.GetLiveStreamInfo(streamId) is { } open && (succeeded || !reservation.WasOpen.Contains(streamId)))
                {
                    use.Confirmed = true;
                    use.InstanceId = open.UniqueId;
                    use.Since = Environment.TickCount64;
                }
            }

            Prune();
        }
    }

    /// <summary>
    /// Handles a user's "stopped" or "close" report. The stream stops counting unless it is still open for this user
    /// alone, or another of the user's devices is playing it.
    /// </summary>
    /// <param name="userId">The user.</param>
    /// <param name="streamId">The live stream id.</param>
    public void Release(Guid userId, string streamId)
    {
        lock (_lock)
        {
            Prune();
            if (Find(userId, streamId) is { Pending: 0 } use && UsedByOthers(use) && !ReportedBy(use))
            {
                _uses.Remove(use);
            }
        }
    }

    /// <summary>
    /// Counts a request that plays a live channel item. Checking and counting is atomic. Every successful call must be
    /// followed by <see cref="EndItem"/>.
    /// </summary>
    /// <param name="userId">The user (empty for an API key).</param>
    /// <param name="itemId">The item.</param>
    /// <param name="enforce">Whether to refuse when the user already uses another stream.</param>
    /// <returns>Whether the request may run.</returns>
    public bool TryBeginItem(Guid userId, Guid itemId, bool enforce)
    {
        lock (_lock)
        {
            Prune();
            if (enforce && IsBusy(userId, [], itemId))
            {
                return false;
            }

            var use = FindItem(userId, itemId);
            if (use is null)
            {
                use = new ItemUse(userId, itemId);
                _items.Add(use);
            }

            use.Active++;
            use.Stopped = false;
            return true;
        }
    }

    /// <summary>
    /// Ends a request counted by <see cref="TryBeginItem"/>.
    /// </summary>
    /// <param name="userId">The user.</param>
    /// <param name="itemId">The item.</param>
    /// <param name="moreExpected">Whether the app will ask again soon (HLS), so the item counts a little longer.</param>
    public void EndItem(Guid userId, Guid itemId, bool moreExpected)
    {
        lock (_lock)
        {
            if (FindItem(userId, itemId) is { } use)
            {
                use.Active--;
                if (moreExpected && !use.Stopped)
                {
                    use.LastRequest = Environment.TickCount64;
                }
            }

            Prune();
        }
    }

    /// <summary>
    /// Gets whether a user could not start a live channel item now, without counting anything.
    /// </summary>
    /// <param name="userId">The user.</param>
    /// <param name="itemId">The item.</param>
    /// <returns>Whether the user already uses another stream.</returns>
    public bool IsBusyForItem(Guid userId, Guid itemId)
    {
        lock (_lock)
        {
            Prune();
            return IsBusy(userId, [], itemId);
        }
    }

    /// <summary>
    /// Handles a user's "stopped" report for an item: it stops counting once its running responses end, unless another
    /// of the user's devices is playing it.
    /// </summary>
    /// <param name="userId">The user.</param>
    /// <param name="itemId">The item.</param>
    public void ReleaseItem(Guid userId, Guid itemId)
    {
        lock (_lock)
        {
            if (FindItem(userId, itemId) is { } use)
            {
                use.Stopped = true;
                use.LastRequest = null;
            }

            Prune();
        }
    }

    private bool IsBusy(Guid userId, IReadOnlyCollection<string> exceptStreams, Guid? exceptItem)
        => _uses.Any(u => u.UserId == userId && !exceptStreams.Contains(u.StreamId, StringComparer.OrdinalIgnoreCase) && InUse(u))
            || _items.Any(u => u.UserId == userId && u.ItemId != exceptItem && InUse(u));

    private ItemUse? FindItem(Guid userId, Guid itemId)
        => _items.Find(u => u.UserId == userId && u.ItemId == itemId);

    private bool InUse(ItemUse use)
        => use.Active > 0
            || (use.LastRequest is { } last && Environment.TickCount64 - last < (long)ReportGrace.TotalMilliseconds)
            || _sessionManager.Sessions.Any(s => s.UserId == use.UserId
                && s.NowPlayingItem?.Id == use.ItemId
                && DateTime.UtcNow - s.LastPlaybackCheckIn < CheckInLimit);

    private Use? Find(Guid userId, string streamId)
        => _uses.Find(u => u.UserId == userId && string.Equals(u.StreamId, streamId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Drops uses whose stream Jellyfin has closed (or closed and opened again).</summary>
    private void Prune()
    {
        _items.RemoveAll(u => !InUse(u));
        _uses.RemoveAll(u =>
        {
            if (u.Confirmed
                && (_mediaSourceManager.GetLiveStreamInfo(u.StreamId) is not { } open || !string.Equals(open.UniqueId, u.InstanceId, StringComparison.Ordinal)))
            {
                u.Confirmed = false;
            }

            return !u.Confirmed && u.Pending == 0;
        });
    }

    private bool InUse(Use use)
        => use.Pending > 0
            || !UsedByOthers(use)
            || ReportedBy(use)
            || Environment.TickCount64 - use.Since < (long)ReportGrace.TotalMilliseconds;

    private bool UsedByOthers(Use use)
        => _uses.Any(u => u.UserId != use.UserId && string.Equals(u.StreamId, use.StreamId, StringComparison.OrdinalIgnoreCase))
            || _sessionManager.Sessions.Any(s => s.UserId != use.UserId && Plays(s, use.StreamId));

    private bool ReportedBy(Use use)
        => _sessionManager.Sessions.Any(s => s.UserId == use.UserId && Plays(s, use.StreamId));

    private static bool Plays(SessionInfo session, string streamId)
        => string.Equals(session.PlayState?.LiveStreamId, streamId, StringComparison.OrdinalIgnoreCase);

    private sealed class ItemUse(Guid userId, Guid itemId)
    {
        public Guid UserId { get; } = userId;

        public Guid ItemId { get; } = itemId;

        public int Active { get; set; }

        public bool Stopped { get; set; }

        public long? LastRequest { get; set; }
    }

    private sealed class Use(Guid userId, string streamId)
    {
        public Guid UserId { get; } = userId;

        public string StreamId { get; } = streamId;

        public int Pending { get; set; }

        public bool Confirmed { get; set; }

        public string? InstanceId { get; set; }

        public long Since { get; set; }
    }
}
