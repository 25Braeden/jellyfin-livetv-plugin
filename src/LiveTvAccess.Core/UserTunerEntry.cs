using System;
using System.Collections.Generic;

namespace LiveTvAccess.Core;

/// <summary>
/// One configured user-to-tuners entry, as read from the configuration (unvalidated).
/// </summary>
/// <param name="UserId">The user id (empty if not resolved).</param>
/// <param name="TunerKeys">The tuner keys as configured.</param>
/// <param name="Label">How to name the entry in messages (the username).</param>
public sealed record UserTunerEntry(Guid UserId, IReadOnlyList<string?> TunerKeys, string? Label)
{
    /// <summary>
    /// Initializes a new instance of the <see cref="UserTunerEntry"/> class with one tuner.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <param name="tunerKey">The tuner key as configured.</param>
    /// <param name="label">How to name the entry in messages.</param>
    public UserTunerEntry(Guid userId, string? tunerKey, string? label)
        : this(userId, [tunerKey], label)
    {
    }
}
