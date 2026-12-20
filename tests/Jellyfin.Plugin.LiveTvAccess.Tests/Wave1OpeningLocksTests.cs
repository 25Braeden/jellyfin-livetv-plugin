using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.LiveTvAccess.Filters;
using Xunit;

namespace Jellyfin.Plugin.LiveTvAccess.Tests;

public sealed class Wave1OpeningLocksTests : IDisposable
{
    public Wave1OpeningLocksTests() => OpeningLocks.Timeout = TimeSpan.FromSeconds(5);

    public void Dispose() => OpeningLocks.Timeout = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData("channel")]
    [InlineData("stream")]
    public async Task SameChannelOrStreamWaiter_CannotAcquireUntilHolderIsReleased(string sharedTarget)
    {
        var firstKeys = sharedTarget == "channel"
            ? new[] { "channel:shared", "stream:first" }
            : new[] { "channel:first", "stream:shared" };
        var secondKeys = sharedTarget == "channel"
            ? new[] { "channel:shared", "stream:second" }
            : new[] { "channel:second", "stream:shared" };
        using var first = await OpeningLocks.AcquireAsync(firstKeys, CancellationToken.None);
        Assert.NotNull(first);

        var pending = OpeningLocks.AcquireAsync(secondKeys, CancellationToken.None);

        Assert.False(pending.IsCompleted);
        first.Dispose();
        using var second = await pending;
        Assert.NotNull(second);
        second.Dispose();
        Assert.Equal(0, OpeningLocks.ActiveKeys);
    }

    [Fact]
    public async Task DifferentTargets_AcquireInParallelAndCleanUpIndependently()
    {
        using var first = await OpeningLocks.AcquireAsync(
            new[] { "channel:parallel-a", "stream:parallel-a" }, CancellationToken.None);
        using var second = await OpeningLocks.AcquireAsync(
            new[] { "channel:parallel-b", "stream:parallel-b" }, CancellationToken.None);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(4, OpeningLocks.ActiveKeys);
        first.Dispose();
        Assert.Equal(2, OpeningLocks.ActiveKeys);
        second.Dispose();
        Assert.Equal(0, OpeningLocks.ActiveKeys);
    }

    [Fact]
    public async Task ConcurrentSameTargetAcquisitions_NeverOverlapAndLeaveNoEntries()
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workers = new List<Task>();
        var active = 0;
        var maximumActive = 0;
        var sync = new object();

        for (var i = 0; i < 32; i++)
        {
            workers.Add(OpenOne());
        }

        start.SetResult();
        await Task.WhenAll(workers);

        Assert.Equal(0, active);
        Assert.Equal(1, maximumActive);
        Assert.Equal(0, OpeningLocks.ActiveKeys);

        async Task OpenOne()
        {
            await start.Task;
            using var held = await OpeningLocks.AcquireAsync(
                new[] { "channel:stress", "stream:stress" }, CancellationToken.None);
            Assert.NotNull(held);
            var current = Interlocked.Increment(ref active);
            lock (sync)
            {
                maximumActive = Math.Max(maximumActive, current);
            }

            await Task.Yield();
            Interlocked.Decrement(ref active);
        }
    }

    [Fact]
    public async Task CancellingMultiKeyWaiter_ReleasesEarlierKeysAndRetainsBlocker()
    {
        using var blocker = await OpeningLocks.AcquireAsync(
            new[] { "stream:cancel-partial" }, CancellationToken.None);
        Assert.NotNull(blocker);
        using var cancellation = new CancellationTokenSource();
        var waiting = OpeningLocks.AcquireAsync(
            new[] { "channel:cancel-partial", "stream:cancel-partial" }, cancellation.Token);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(2, OpeningLocks.ActiveKeys);

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(1, OpeningLocks.ActiveKeys);
        var earlierKey = await OpeningLocks.AcquireAsync(
            new[] { "channel:cancel-partial" }, CancellationToken.None);
        Assert.NotNull(earlierKey);
        earlierKey.Dispose();
        Assert.Equal(1, OpeningLocks.ActiveKeys);
        blocker.Dispose();
        Assert.Equal(0, OpeningLocks.ActiveKeys);
    }

    [Fact]
    public async Task PreCancelledAcquisition_ThrowsWithoutLeavingAnEntry()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OpeningLocks.AcquireAsync(
            new[] { "channel:pre-cancelled" }, cancellation.Token));

        Assert.Equal(0, OpeningLocks.ActiveKeys);
    }

    [Fact]
    public async Task CancellationAfterAcquisition_DoesNotReleaseHandleAndDoubleDisposeIsSafe()
    {
        using var cancellation = new CancellationTokenSource();
        var first = await OpeningLocks.AcquireAsync(new[] { "stream:cancel-after" }, cancellation.Token);
        Assert.NotNull(first);
        cancellation.Cancel();
        var pending = OpeningLocks.AcquireAsync(new[] { "stream:cancel-after" }, CancellationToken.None);

        Assert.False(pending.IsCompleted);
        first.Dispose();
        first.Dispose();
        using var second = await pending;
        Assert.NotNull(second);
        second.Dispose();
        Assert.Equal(0, OpeningLocks.ActiveKeys);
    }

    [Fact]
    public async Task TimedOutWaiter_RemovesItsReferenceWithoutReleasingHolder()
    {
        OpeningLocks.Timeout = TimeSpan.FromMilliseconds(100);
        using var blocker = await OpeningLocks.AcquireAsync(
            new[] { "stream:timeout-cleanup" }, CancellationToken.None);
        Assert.NotNull(blocker);

        var timedOut = await OpeningLocks.AcquireAsync(
            new[] { "stream:timeout-cleanup" }, CancellationToken.None);

        Assert.Null(timedOut);
        Assert.Equal(1, OpeningLocks.ActiveKeys);
        blocker.Dispose();
        Assert.Equal(0, OpeningLocks.ActiveKeys);
    }

    [Fact]
    public async Task KeyEnumerationException_LeavesNoEntries()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => OpeningLocks.AcquireAsync(
            ThrowingKeys(), CancellationToken.None));

        Assert.Equal(0, OpeningLocks.ActiveKeys);
    }

    private static IEnumerable<string> ThrowingKeys()
    {
        yield return "channel:enumeration-exception";
        throw new InvalidOperationException("enumeration failed");
    }
}
