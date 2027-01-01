using System;
using BifrostQL.Core.Modules.Cdc;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test;

/// <summary>
/// Unit coverage for the dispatcher's backoff, kept a pure function of (attempts, jitter)
/// so it is deterministic under test. Equal-jitter: the delay is uniform in
/// <c>[capped/2, capped]</c> with <c>capped = min(maxDelay, baseDelay·2^(attempts-1))</c> —
/// exponential growth, a hard ceiling, and a floor that guarantees it is never a tight retry.
/// </summary>
public sealed class OutboxBackoffTests
{
    private static readonly TimeSpan Base = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Max = TimeSpan.FromMinutes(5);

    [Theory]
    // attempts=1 → capped=1s: [0.5s, 1s]
    [InlineData(1, 0.0, 500)]
    [InlineData(1, 1.0, 1000)]
    // attempts=2 → capped=2s: [1s, 2s]
    [InlineData(2, 0.0, 1000)]
    [InlineData(2, 1.0, 2000)]
    // attempts=4 → capped=8s: [4s, 8s]
    [InlineData(4, 0.5, 6000)]
    public void GrowsExponentially_WithEqualJitter(int attempts, double jitter, int expectedMs)
    {
        var delay = OutboxDispatcher.ComputeBackoff(attempts, jitter, Base, Max);

        delay.TotalMilliseconds.Should().BeApproximately(expectedMs, 0.5);
    }

    [Fact]
    public void IsCappedAtMaxDelay()
    {
        // A large attempt count would explode the exponential; it must clamp to maxDelay.
        var delay = OutboxDispatcher.ComputeBackoff(attempts: 40, jitter: 1.0, Base, Max);

        delay.Should().Be(Max);
    }

    [Fact]
    public void NeverReturnsZero_EvenAtMinimumJitter()
    {
        // The equal-jitter floor (capped/2) guarantees a real delay — never a tight retry.
        var delay = OutboxDispatcher.ComputeBackoff(attempts: 1, jitter: 0.0, Base, Max);

        delay.Should().BeGreaterThan(TimeSpan.Zero);
    }

    // A pass that delivered a full batch leaves more rows queued: sleeping the poll interval
    // there capped drain at one batch per interval while the backlog grew.
    [Fact]
    public void FullBatchDelivered_RunsTheNextPassAtOnce()
        => OutboxDispatcher.NextDelay(new DrainOutcome(Delivered: 100, NextRetry: null), batchSize: 100)
            .Should().Be(TimeSpan.Zero);

    [Fact]
    public void ShortBatchDelivered_WaitsThePollInterval()
        => OutboxDispatcher.NextDelay(new DrainOutcome(Delivered: 99, NextRetry: null), batchSize: 100)
            .Should().Be(TimeSpan.FromSeconds(5));

    [Fact]
    public void FailedDelivery_BacksOffItsRow_NotTheQueueBehindAFullBatch()
    {
        new OutboxRetrySchedule(OutboxDeliverySettings.Default, () => 1.0, TimeProvider.System)
            .WaitAfter(attempts: 2, retryAfter: null).Should().Be(TimeSpan.FromSeconds(2));
        OutboxDispatcher.NextDelay(new DrainOutcome(Delivered: 100, NextRetry: TimeSpan.FromSeconds(2)), batchSize: 100)
            .Should().Be(TimeSpan.Zero);
    }

    [Theory]
    [InlineData(2000, 2000)]   // due before the next poll: come back for it
    [InlineData(1, 500)]       // due at once: many such rows share passes half a base back-off apart
    [InlineData(300_000, 5000)] // due later: poll for the other rows as an idle loop does, never faster
    public void ARetry_BringsTheNextPassForward_OnlyWhenItIsDueBeforeThePoll(int retryMs, int expectedMs)
        => OutboxDispatcher.NextDelay(new DrainOutcome(Delivered: 0, NextRetry: TimeSpan.FromMilliseconds(retryMs)), batchSize: 100)
            .Should().Be(TimeSpan.FromMilliseconds(expectedMs));

    [Fact]
    public void ARow_WaitsOutItsBackoff_UnlessItWasRequeuedSince()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var retries = new OutboxRetrySchedule(OutboxDeliverySettings.Default, () => 0.0, clock);
        retries.Hold("7", attempts: 3, TimeSpan.FromMinutes(4));
        clock.Advance(TimeSpan.FromMinutes(1));
        retries.Prune();

        retries.Remaining("7", attempts: 3).Should().Be(TimeSpan.FromMinutes(3));
        retries.Remaining("7", attempts: 4).Should().Be(TimeSpan.FromMinutes(3), "another host's try does not free it here");
        retries.Remaining("7", attempts: 0).Should().BeNull("a re-queue set its attempts back");
        retries.Remaining("8", attempts: 3).Should().BeNull("only the failed row waits");

        clock.Advance(TimeSpan.FromMinutes(3));
        retries.Remaining("7", attempts: 3).Should().BeNull("its back-off ended");
    }
}
