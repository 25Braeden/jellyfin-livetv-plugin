using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace Jellyfin.Plugin.LiveTvAccess.Configuration;

/// <summary>
/// One user's tuners in the plugin configuration.
/// Access is granted by <see cref="UserId"/> only. <see cref="UserName"/> is input/display: when the
/// configuration is saved without an id, the plugin resolves the name to an id once and stores it.
/// </summary>
public class UserTunerConfig
{
    /// <summary>
    /// Gets or sets the Jellyfin user id. This is what grants access.
    /// </summary>
    public Guid UserId { get; set; }

    /// <summary>
    /// Gets or sets the Jellyfin username (resolved to <see cref="UserId"/> on save; refreshed for display).
    /// </summary>
    public string UserName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the user's single tuner key, as stored before 0.1.2. Still read, and kept equal to the first of
    /// <see cref="TunerKeys"/> on save so an older version of the plugin can load the configuration.
    /// </summary>
    public string TunerKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the keys of the tuners the user may use.
    /// </summary>
    [SuppressMessage("Performance", "CA1819:Properties should not return arrays", Justification = "XML/JSON config serialization, same as Jellyfin's own options.")]
    public string[] TunerKeys { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Gets the tuner keys that apply: <see cref="TunerKeys"/>, or <see cref="TunerKey"/> for an entry that only has
    /// that, or whose <see cref="TunerKey"/> was changed by a client that doesn't know the list.
    /// </summary>
    /// <returns>The tuner keys.</returns>
    public string[] EffectiveTunerKeys()
    {
        var keys = TunerKeys ?? [];
        return string.IsNullOrWhiteSpace(TunerKey) || keys.Contains(TunerKey, StringComparer.OrdinalIgnoreCase) ? keys : [TunerKey];
    }
}
