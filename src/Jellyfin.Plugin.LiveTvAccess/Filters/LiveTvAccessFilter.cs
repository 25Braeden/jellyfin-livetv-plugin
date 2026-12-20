using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LiveTvAccess.Core;
using MediaBrowser.Controller.LiveTv;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LiveTvAccess.Filters;

/// <summary>
/// Global MVC action filter that enforces per-user tuner access before Jellyfin does any work. Default-deny for
/// authenticated non-admin, non-API-key callers:
/// <list type="bullet">
/// <item>LiveTvController: only <see cref="LiveTvEndpoints.Allowlist"/> actions, and only for a user with a tuner,
/// native Live TV permission, after the first sync. Everything else there is denied.</item>
/// <item>Any action anywhere: every identifier in its arguments (route, query, header, and every nested property
/// of body objects of any type) is resolved. Live TV channels, programs and tuner streams must be on the user's
/// tuners; recordings are denied; route content identifiers and token/stream-shaped values must resolve.</item>
/// <item>LiveStreams/Open and LiveStreams/Close must name a resolvable target.</item>
/// </list>
/// This also covers the streaming endpoints, which look items up without a user and can open a tuner themselves
/// (Jellyfin.Api/Helpers/StreamingHelpers.cs:111-130, MediaBrowser.MediaEncoding/Transcoding/TranscodeManager.cs:662-669).
/// Every denial returns the same 403 text. Tuner-limit exceptions, and a second stream while users are limited to one
/// (<see cref="UserStreamLimiter"/>), become a clean 409.
/// </summary>
public class LiveTvAccessFilter : IAsyncActionFilter
{
    private const string SecondStreamMessage = "You're already watching another live channel or game. Stop it and try again.";

    private static readonly Caller AnonymousCaller = new(Guid.Empty, IsApiKey: false, IsAdministrator: false, HasLiveTvAccess: false);
    private static long _requestsChecked;

    private readonly AccessService _access;
    private readonly UserStreamLimiter _streams;
    private readonly ISyncSignals _sync;
    private readonly Health.ISelfCheck _health;
    private readonly ILogger<LiveTvAccessFilter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LiveTvAccessFilter"/> class.
    /// </summary>
    /// <param name="access">The access service.</param>
    /// <param name="streams">The per-user stream tracking.</param>
    /// <param name="sync">The tag-sync worker (readiness, re-sync requests).</param>
    /// <param name="health">The self-check (while it isn't healthy, protected operations are denied).</param>
    /// <param name="logger">Instance of the <see cref="ILogger{LiveTvAccessFilter}"/> interface.</param>
    public LiveTvAccessFilter(AccessService access, UserStreamLimiter streams, ISyncSignals sync, Health.ISelfCheck health, ILogger<LiveTvAccessFilter> logger)
    {
        _access = access;
        _streams = streams;
        _sync = sync;
        _health = health;
        _logger = logger;
    }

    /// <summary>Gets how many requests the filter has seen since the server started (shown by the self-check).</summary>
    public static long RequestsChecked => Interlocked.Read(ref _requestsChecked);

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        Interlocked.Increment(ref _requestsChecked);

        // Anonymous callers get default-deny too: Jellyfin does NOT require auth on the stream endpoints
        // (Jellyfin.Api/Controllers/VideosController.cs:312, AudioController.cs:89 have no [Authorize]), so an anonymous
        // request naming a channel would otherwise stream it. They are treated as a caller with no user and no
        // Live TV access; only image requests and the server-internal buffer URLs pass through unchecked.
        var started = Stopwatch.GetTimestamp();
        var principal = context.HttpContext.User;
        var caller = principal.Identity?.IsAuthenticated == true ? _access.GetCaller(principal) : null;
        var effective = caller ?? AnonymousCaller;
        var action = context.ActionDescriptor as ControllerActionDescriptor;

        // Opening a channel: hold the channel's and its media source's lock across the tuner check and the open
        // (final review Q4). Admins take it too: their open can race a user's check.
        var (admitted, openingLock, openingKeys) = await AcquireOpeningLockAsync(context, action, effective).ConfigureAwait(false);
        if (!admitted)
        {
            return;
        }

        try
        {
            await ExecuteAsync(context, next, caller, effective, action, openingKeys, started).ConfigureAwait(false);
        }
        finally
        {
            openingLock?.Dispose();
        }
    }

    private async Task ExecuteAsync(
        ActionExecutingContext context,
        ActionExecutionDelegate next,
        Caller? caller,
        Caller effective,
        ControllerActionDescriptor? action,
        IReadOnlyCollection<string> openingKeys,
        long started)
    {
        if (LiveTvEndpoints.IsBuffer(action))
        {
            if (!AdmitBuffer(context, effective, started))
            {
                return;
            }
        }
        else if (!AccessPolicy.IsExempt(effective)
            && !(caller is null && LiveTvEndpoints.IsAnonymousPassThrough(action))
            && !(IsLegacyHls(action) ? AdmitLegacyHls(context, action!, effective, caller is null, started) : Admit(context, effective, started)))
        {
            return;
        }

        if (!TryReserveStreams(context, action, effective, openingKeys, out var reservation)
            || !TryBeginLiveItem(context, action, effective, reservation is not null, out var liveItem))
        {
            return;
        }

        ActionExecutedContext? executed = null;
        try
        {
            executed = await next().ConfigureAwait(false);
        }
        finally
        {
            if (reservation is not null)
            {
                _streams.Complete(reservation, executed is not null && Succeeded(executed));
            }

            if (liveItem is { } item)
            {
                EndLiveItem(context, action!, effective.UserId, item, executed is not null && Succeeded(executed));
            }
        }

        if (LiveTvEndpoints.StoppedLiveStreamId(action, context.ActionArguments) is { } stopped)
        {
            _streams.Release(effective.UserId, stopped);
        }

        if (LiveTvEndpoints.StoppedItemId(action, context.ActionArguments) is { } stoppedItem)
        {
            _streams.ReleaseItem(effective.UserId, stoppedItem);
        }

        if (!AccessPolicy.IsExempt(effective) && !HideUpstreamUrls(context, executed, effective))
        {
            return;
        }

        if (executed.Exception is not null && !executed.ExceptionHandled && IsTunerConflict(executed.Exception))
        {
            _logger.LogInformation(
                "LiveTvAccess: tuner busy for user={UserId} {Method} {Route}",
                caller?.UserId.ToString("N") ?? "(anonymous)",
                context.HttpContext.Request.Method,
                context.ActionDescriptor.AttributeRouteInfo?.Template ?? "(unknown)");
            executed.Result = PlainText(
                StatusCodes.Status409Conflict,
                "Your tuner is busy with another live stream. Stop it and try again.");
            executed.ExceptionHandled = true;
        }

        // Jellyfin publishes no event for user policy edits (UserManager.UpdatePolicyAsync), so a successful
        // admin / API-key write to /Users/* (policy, user update) requests a users pass instead.
        if (caller is { } admin && AccessPolicy.IsExempt(admin) && IsUserWrite(context) && Succeeded(executed))
        {
            _sync.MarkUsersDirty("user write " + context.ActionDescriptor.AttributeRouteInfo?.Template);
        }
    }

    /// <summary>
    /// Takes the opening lock for a request that can open a Live TV stream: an opening action without a live stream
    /// id (with one, Jellyfin uses that open stream and opens nothing, TranscodeManager.cs:663-664), naming a channel,
    /// program or open token. Returns the lock and its keys, or not admitted after setting a 403 if the wait timed out.
    /// </summary>
    private async Task<(bool Admitted, IDisposable? Lock, IReadOnlyCollection<string> Keys)> AcquireOpeningLockAsync(ActionExecutingContext context, ControllerActionDescriptor? action, Caller caller)
    {
        if (!LiveTvEndpoints.IsOpening(action)
            || LiveTvEndpoints.UsesOpenStream(action, context.ActionArguments)
            || !TargetCollector.TryCollect(context, out var values)
            || values.Count > TargetCollector.MaxDistinctIdentifiers)
        {
            // Not an open, or the request is refused by the checks anyway.
            return (true, null, []);
        }

        var keys = _access.OpeningKeys(values);
        if (keys.Count == 0)
        {
            return (true, null, keys);
        }

        var held = await OpeningLocks.AcquireAsync(keys, context.HttpContext.RequestAborted).ConfigureAwait(false);
        if (held is not null)
        {
            return (true, held, keys);
        }

        _logger.LogWarning(
            "LiveTvAccess: timed out waiting for another open of the same channel or stream; denying user={UserId} {Action}",
            caller.UserId.ToString("N"),
            action?.ActionName ?? "(unknown)");
        context.Result = PlainText(StatusCodes.Status403Forbidden, AccessPolicy.DeniedMessage);
        return (false, null, keys);
    }

    /// <summary>
    /// Counts the stream this request opens or joins for its user. Returns <c>false</c> after setting a 409 if users are
    /// limited to one stream and this one is using another. Exempt callers are only counted (they can share a stream
    /// with a limited user), never refused.
    /// </summary>
    private bool TryReserveStreams(
        ActionExecutingContext context,
        ControllerActionDescriptor? action,
        Caller caller,
        IReadOnlyCollection<string> openingKeys,
        out StreamReservation? reservation)
    {
        reservation = null;
        IReadOnlyCollection<string> streams = LiveTvEndpoints.JoinedLiveStreamId(action, context.ActionArguments) is { } joined
            ? [joined]
            : LiveTvEndpoints.OpensNow(action, context.ActionArguments) ? AccessService.StreamIdsOf(openingKeys) : [];
        if (streams.Count == 0)
        {
            return true;
        }

        reservation = _streams.TryReserve(caller.UserId, streams, IsLimited(caller));
        return reservation is not null || RefuseSecondStream(context, action, caller);
    }

    private static bool IsLimited(Caller caller)
        => !AccessPolicy.IsExempt(caller) && (Plugin.Instance?.Configuration.LimitUsersToOneStream ?? true);

    /// <summary>
    /// Counts a request that plays a live item of a channel plugin (see <see cref="UserStreamLimiter"/>), like
    /// <see cref="TryReserveStreams"/>. Playback info opens nothing for such an item, so it is only refused early.
    /// </summary>
    private bool TryBeginLiveItem(ActionExecutingContext context, ControllerActionDescriptor? action, Caller caller, bool reserved, out Guid? liveItem)
    {
        liveItem = null;
        if (reserved
            || LiveTvEndpoints.PlayedItemId(action, context.ActionArguments) is not { } itemId
            || !LiveTvEndpoints.OpensNow(action, context.ActionArguments)
            || !_access.IsLiveChannelItem(itemId))
        {
            return true;
        }

        if (action!.ControllerName == "MediaInfo")
        {
            return !IsLimited(caller) || !_streams.IsBusyForItem(caller.UserId, itemId) || RefuseSecondStream(context, action, caller);
        }

        if (!_streams.TryBeginItem(caller.UserId, itemId, IsLimited(caller)))
        {
            return RefuseSecondStream(context, action, caller);
        }

        liveItem = itemId;
        return true;
    }

    /// <summary>
    /// An HLS request is one of many, so the item keeps counting for a while. Any other response is the stream itself:
    /// the item counts until the response has been sent or the app hangs up.
    /// </summary>
    private void EndLiveItem(ActionExecutingContext context, ControllerActionDescriptor action, Guid userId, Guid itemId, bool succeeded)
    {
        if (!succeeded || action.ControllerName == "DynamicHls")
        {
            _streams.EndItem(userId, itemId, succeeded);
            return;
        }

        context.HttpContext.Response.OnCompleted(() =>
        {
            _streams.EndItem(userId, itemId, false);
            return Task.CompletedTask;
        });
    }

    /// <summary>Sets a 409 and returns <c>false</c>.</summary>
    private bool RefuseSecondStream(ActionExecutingContext context, ControllerActionDescriptor? action, Caller caller)
    {
        _logger.LogInformation(
            "LiveTvAccess: refused a second live stream for user={UserId} {Action}",
            caller.UserId.ToString("N"),
            action?.ActionName ?? "(unknown)");
        context.Result = PlainText(StatusCodes.Status409Conflict, SecondStreamMessage);
        return false;
    }

    /// <summary>
    /// The live buffer URLs carry no auth and are only for Jellyfin's own ffmpeg, which reads them from the server
    /// itself. Anything else (other hosts, anything through the reverse proxy) is denied; admins keep access.
    /// </summary>
    private bool AdmitBuffer(ActionExecutingContext context, Caller caller, long started)
    {
        var connection = context.HttpContext.Connection;
        var isLocal = BufferAccess.IsServerLocal(connection.RemoteIpAddress, connection.LocalIpAddress, ServerAddresses.Get);
        var isForwarded = BufferAccess.HasForwardedHeaders(context.HttpContext.Request.Headers.Keys);
        var decision = BufferAccess.Decide(caller, isLocal, isForwarded);
        return decision == AccessDecision.Allow
            || Deny(context, caller, decision, "buffer", isForwarded ? "forwarded" : "not from the server", started, 0);
    }

    /// <summary>
    /// Decides a request for a non-exempt caller. Sets a 403 result and returns <c>false</c> on denial.
    /// </summary>
    private bool Admit(ActionExecutingContext context, Caller caller, long started)
    {
        // One snapshot for the whole decision: a concurrent config change can't mix catalog and map.
        var snapshot = _access.Snapshot;
        var ready = _sync.IsReady && _health.IsHealthy;
        var action = context.ActionDescriptor as ControllerActionDescriptor;

        if (string.Equals(action?.ControllerName, LiveTvEndpoints.LiveTvController, StringComparison.Ordinal))
        {
            var endpoint = AccessPolicy.DecideEndpoint(caller, snapshot.Map, LiveTvEndpoints.Allowlist.Contains(action!.ActionName), ready);
            if (endpoint != AccessDecision.Allow)
            {
                return Deny(context, caller, endpoint, "endpoint", action.ActionName, started, 0);
            }

            if (!BindUserToCaller(context, action, caller))
            {
                return Deny(context, caller, AccessDecision.DenyEndpoint, "user", action.ActionName, started, 0);
            }
        }

        if (!TargetCollector.TryCollect(context, out var values))
        {
            return Deny(context, caller, AccessDecision.DenyUnresolved, "request", "too large or deep to inspect", started, values.Count);
        }

        // Each distinct identifier can cost a library and a user lookup: cap the work one request can cause.
        if (values.Count > TargetCollector.MaxDistinctIdentifiers)
        {
            return Deny(context, caller, AccessDecision.DenyTooManyIdentifiers, "request", $"{values.Count} distinct identifiers", started, values.Count);
        }

        var resolvedTarget = false;
        var namesLiveTvItem = false;
        foreach (var value in values)
        {
            var target = _access.Classify(snapshot, value, LiveTvEndpoints.IsOpening(action));
            var decision = AccessPolicy.DecideTarget(caller, snapshot.Map, target, ready);
            if (decision != AccessDecision.Allow)
            {
                return Deny(context, caller, decision, "target", value.Guid is null ? Redact.ShortHash(value.Text) : value.Text, started, values.Count);
            }

            // A resolved Live TV target, or a resolved stream/token of another provider. A play session id isn't the
            // stream or token these actions open or close, so it never counts.
            resolvedTarget |= value.Hint != ValueHint.PlaySessionId
                && (target.Kind == TargetKind.LiveTv || (target.Kind == TargetKind.NotLiveTv && value.Guid is null));
            namesLiveTvItem |= target.Kind == TargetKind.LiveTv;
        }

        // A static stream of a channel without an open live stream: Jellyfin would proxy the provider directly,
        // never opening (or counting) a tuner stream (VideosController.cs:456-460, AudioHelper.cs:116-119). Only the
        // live stream the request actually uses (liveStreamId / params field 22) can make it tracked; its tuner was
        // checked above with every other identifier.
        var isStatic = LiveTvEndpoints.IsStaticStream(action, context.ActionArguments);
        var effectiveStream = isStatic ? LiveTvEndpoints.EffectiveLiveStreamId(action, context.ActionArguments) : null;
        var tracked = effectiveStream is not null && _access.IsTrackedLiveStream(new CollectedValue(effectiveStream, null, false));
        var staticDecision = AccessPolicy.DecideStatic(caller, isStatic, namesLiveTvItem, tracked);
        if (staticDecision != AccessDecision.Allow)
        {
            return Deny(context, caller, staticDecision, "static stream", action?.ActionName ?? "(unknown)", started, values.Count);
        }

        if (action is not null && !resolvedTarget && LiveTvEndpoints.RequireTarget.Contains((action.ControllerName, action.ActionName)))
        {
            return Deny(context, caller, AccessDecision.DenyMissingTarget, "endpoint", action.ActionName, started, values.Count);
        }

        if (values.Count > 0)
        {
            LogCheckTime(started, values.Count, denied: false);
        }

        return true;
    }

    /// <summary>
    /// The user a Live TV listing is computed for must be the caller: the listing's blocked tags hide other tuners'
    /// channels. GET listings already enforce this in Jellyfin (RequestHelpers.GetUserId, RequestHelpers.cs:67-85),
    /// but POST LiveTv/Programs takes the body's UserId as is, and no user at all when it's empty
    /// (LiveTvController.cs:656-658). A missing body UserId becomes the caller (as GetUserId does); another user's id,
    /// or a body shape without a UserId, is refused.
    /// </summary>
    private static bool BindUserToCaller(ActionExecutingContext context, ControllerActionDescriptor action, Caller caller)
    {
        foreach (var (name, value) in context.ActionArguments)
        {
            if (string.Equals(name, "userId", StringComparison.OrdinalIgnoreCase)
                && value is Guid userId && userId != Guid.Empty && userId != caller.UserId)
            {
                return false;
            }
        }

        if (!LiveTvEndpoints.UserBoundBodies.Contains(action.ActionName))
        {
            return true;
        }

        var body = context.ActionArguments.Values.FirstOrDefault(v => v?.GetType().GetProperty("UserId") is not null);
        var property = body?.GetType().GetProperty("UserId");
        if (property is null || (property.PropertyType != typeof(Guid?) && property.PropertyType != typeof(Guid)))
        {
            return false;
        }

        var bodyUser = property.GetValue(body) as Guid?;
        if (bodyUser is null || bodyUser == Guid.Empty)
        {
            if (!property.CanWrite)
            {
                return false;
            }

            property.SetValue(body, caller.UserId);
            return true;
        }

        return bodyUser == caller.UserId;
    }

    /// <summary>
    /// Replaces a response that carries Live TV upstream URLs (media source Path / EncoderPath / headers, Live TV
    /// config) with a scrubbed copy. If the copy can't be made the response is denied (fail closed).
    /// </summary>
    private bool HideUpstreamUrls(ActionExecutingContext context, ActionExecutedContext executed, Caller caller)
    {
        if (executed.Exception is not null)
        {
            return true;
        }

        // Actions whose responses can carry Live TV sources or configuration: a successful response must be a shape
        // the scrubber handles; anything else (a new wrapper, a raw JSON or content result) is refused.
        var action = context.ActionDescriptor as ControllerActionDescriptor;
        if (ResponseScrubber.IsSensitive(action?.ControllerName, action?.ActionName, context.ActionArguments, out var exact)
            && IsSuccess(executed.Result)
            && !(executed.Result is ObjectResult { Value: var body }
                && (body is null || (exact is null ? ResponseScrubber.Supports(body.GetType()) : exact.IsInstanceOfType(body)))))
        {
            _logger.LogError(
                "LiveTvAccess: unexpected response shape {Shape} from {Action}; refusing it (has Jellyfin changed?)",
                executed.Result is ObjectResult o ? o.Value?.GetType().Name : executed.Result?.GetType().Name,
                action?.ActionName ?? "(unknown)");
            executed.Result = PlainText(StatusCodes.Status403Forbidden, AccessPolicy.DeniedMessage);
            return false;
        }

        if (executed.Result is not ObjectResult { Value: { } value } result)
        {
            return true;
        }

        try
        {
            var scrubbed = ResponseScrubber.Scrub(value);
            if (!ReferenceEquals(scrubbed, value))
            {
                executed.Result = new ObjectResult(scrubbed)
                {
                    StatusCode = result.StatusCode,
                    DeclaredType = result.DeclaredType,
                    ContentTypes = result.ContentTypes,
                    Formatters = result.Formatters,
                };
            }

            return true;
        }
#pragma warning disable CA1031 // Could not scrub: don't send the original. Fail closed.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _logger.LogError(ex, "LiveTvAccess: could not hide upstream URLs in a response; denying it");
            executed.Result = PlainText(StatusCodes.Status403Forbidden, AccessPolicy.DeniedMessage);
            return false;
        }
    }

    /// <summary>A result that would send a body to the client: 2xx, or no status (the default 200).</summary>
    private static bool IsSuccess(IActionResult? result)
        => result is not null && (result is not IStatusCodeActionResult { StatusCode: { } status } || status is >= 200 and < 300)
            && result is not NoContentResult;

    private static bool IsLegacyHls(ControllerActionDescriptor? action)
        => action is not null
            && string.Equals(action.ControllerName, LiveTvEndpoints.LegacyHlsController, StringComparison.Ordinal)
            && LiveTvEndpoints.LegacyHlsActions.Contains(action.ActionName);

    /// <summary>
    /// Legacy HLS file routes serve "{transcode folder}/{name}{ext}" by name. Only a running job's own files may be
    /// served: names must be plain stems, the job is found by its exact playlist path, the segment must be exactly
    /// one of that job's segment names, and the route's item id must resolve. Logged-in non-admins also get the
    /// tuner check on the item and on the job's live stream. Anonymous requests for a running job are allowed
    /// (accepted risk A1: some browsers fetch segments without auth; the random job name is the only secret).
    /// </summary>
    private bool AdmitLegacyHls(ActionExecutingContext context, ControllerActionDescriptor action, Caller caller, bool anonymous, long started)
    {
        var snapshot = _access.Snapshot;
        var ready = _sync.IsReady && _health.IsHealthy;
        string? Arg(string name) => context.ActionArguments.TryGetValue(name, out var v) ? v as string : null;
        bool Refuse(string detail) => Deny(context, caller, AccessDecision.DenyUnresolved, "legacy-hls", detail, started, 0);

        // The route item id must be a real item (Jellyfin itself ignores it).
        if (!ProviderString.TryParseGuid(Arg("itemId"), out var itemId) || itemId == Guid.Empty)
        {
            return Refuse("item id");
        }

        var item = _access.Classify(snapshot, new CollectedValue(itemId.ToString("N"), itemId, IsRouteIdentifier: true));
        if (item.Kind is TargetKind.Unresolved or TargetKind.Recording)
        {
            return Deny(context, caller, AccessPolicy.DecideTarget(caller, snapshot.Map, item, ready), "legacy-hls", "item", started, 1);
        }

        if (!anonymous && AccessPolicy.DecideTarget(caller, snapshot.Map, item, ready) is var itemDecision && itemDecision != AccessDecision.Allow)
        {
            return Deny(context, caller, itemDecision, "legacy-hls", "item", started, 1);
        }

        // The file: exactly one of a running job's own files.
        MediaBrowser.Controller.MediaEncoding.TranscodingJob? job = null;
        switch (action.ActionName)
        {
            case "GetHlsVideoSegmentLegacy":
                var playlistId = Arg("playlistId");
                var segmentId = Arg("segmentId");
                var container = Arg("segmentContainer");
                if (!HlsNames.IsSafeName(playlistId) || !HlsNames.IsSafeName(segmentId)
                    || container is null || !HlsNames.SegmentExtensions.Contains(container)
                    || !HlsNames.IsSegmentOf(playlistId!, segmentId!))
                {
                    return Refuse("segment name");
                }

                job = _access.FindHlsJob(playlistId!);
                break;

            case "GetHlsAudioSegmentLegacy":
                var audioSegment = Arg("segmentId");
                if (!HlsNames.IsSafeName(audioSegment))
                {
                    return Refuse("segment name");
                }

                foreach (var candidate in HlsNames.CandidateJobNames(audioSegment!))
                {
                    job = _access.FindHlsJob(candidate);
                    if (job is not null)
                    {
                        break;
                    }
                }

                break;

            default: // GetHlsPlaylistLegacy
                var playlist = Arg("playlistId");
                if (!HlsNames.IsSafeName(playlist))
                {
                    return Refuse("playlist name");
                }

                job = _access.FindHlsJob(playlist!);
                break;
        }

        if (job is null)
        {
            return Refuse("no running job");
        }

        // The job's own stream: tuner check for logged-in callers; anonymous may use any running job (A1).
        var stream = _access.ClassifyJob(snapshot, job);
        if (stream.Kind is TargetKind.Unresolved or TargetKind.Recording)
        {
            return Deny(context, caller, AccessDecision.DenyUnresolved, "legacy-hls", "job stream", started, 1);
        }

        if (!anonymous && AccessPolicy.DecideTarget(caller, snapshot.Map, stream, ready) is var streamDecision && streamDecision != AccessDecision.Allow)
        {
            return Deny(context, caller, streamDecision, "legacy-hls", "job stream", started, 1);
        }

        return true;
    }

    private bool Deny(ActionExecutingContext context, Caller caller, AccessDecision decision, string what, string detail, long started, int targets)
    {
        _logger.LogInformation(
            "LiveTvAccess: denied {Decision} user={UserId} {Method} {Route} {What}={Detail}",
            decision,
            caller.UserId == Guid.Empty ? "(anonymous)" : caller.UserId.ToString("N"),
            context.HttpContext.Request.Method,
            context.ActionDescriptor.AttributeRouteInfo?.Template ?? context.ActionDescriptor.DisplayName ?? "(unknown)",
            what,
            detail);
        context.Result = PlainText(StatusCodes.Status403Forbidden, AccessPolicy.Message(decision));
        LogCheckTime(started, targets, denied: true);
        return false;
    }

    private void LogCheckTime(long started, int targets, bool denied)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "LiveTvAccess: check took {Microseconds} us for {Targets} target(s), denied={Denied}",
                (long)Stopwatch.GetElapsedTime(started).TotalMicroseconds,
                targets,
                denied);
        }
    }

    private static bool IsUserWrite(ActionExecutingContext context)
    {
        var template = context.ActionDescriptor.AttributeRouteInfo?.Template?.TrimStart('/') ?? string.Empty;
        return !HttpMethods.IsGet(context.HttpContext.Request.Method)
            && !HttpMethods.IsHead(context.HttpContext.Request.Method)
            && (template.Equals("Users", StringComparison.OrdinalIgnoreCase)
                || template.StartsWith("Users/", StringComparison.OrdinalIgnoreCase))
            && !template.Contains("Authenticate", StringComparison.OrdinalIgnoreCase);
    }

    private static bool Succeeded(ActionExecutedContext executed)
    {
        if (executed.Exception is not null && !executed.ExceptionHandled)
        {
            return false;
        }

        var status = (executed.Result as IStatusCodeActionResult)?.StatusCode;
        return status is null or < 400;
    }

    private static bool IsTunerConflict(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is LiveTvConflictException)
            {
                return true;
            }
        }

        return false;
    }

    private static ContentResult PlainText(int statusCode, string message) => new()
    {
        StatusCode = statusCode,
        Content = message,
        ContentType = "text/plain; charset=utf-8",
    };
}
