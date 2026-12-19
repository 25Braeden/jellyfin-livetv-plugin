using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.LiveTvAccess;

/// <summary>
/// Live streams reserved for one request (see <see cref="UserStreamLimiter"/>).
/// </summary>
/// <param name="UserId">The user.</param>
/// <param name="StreamIds">The reserved live stream ids.</param>
/// <param name="WasOpen">Those that were already open.</param>
public sealed record StreamReservation(Guid UserId, IReadOnlyCollection<string> StreamIds, IReadOnlySet<string> WasOpen);
