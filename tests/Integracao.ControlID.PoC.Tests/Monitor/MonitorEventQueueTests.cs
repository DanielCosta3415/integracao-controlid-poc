using System.Threading.Channels;
using Integracao.ControlID.PoC.Models.ControlIDApi;
using Integracao.ControlID.PoC.Monitor;

namespace Integracao.ControlID.PoC.Tests.Monitor;

public sealed class MonitorEventQueueTests
{
    [Fact]
    public async Task Completion_rejects_writes_and_drains_the_existing_backlog()
    {
        var queue = new MonitorEventQueue();
        var accepted = new MonitorEvent();
        queue.Enqueue(accepted);
        Assert.True(queue.TryComplete());
        Assert.False(queue.TryComplete());
        Assert.Throws<ChannelClosedException>(() => queue.Enqueue(new MonitorEvent()));
        Assert.Same(accepted, await queue.DequeueAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ChannelClosedException>(() => queue.DequeueAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public async Task Completion_releases_a_waiting_reader_without_a_sentinel_event()
    {
        var queue = new MonitorEventQueue();
        var pending = queue.DequeueAsync(TestContext.Current.CancellationToken);
        Assert.False(pending.IsCompleted);
        Assert.True(queue.TryComplete());
        await Assert.ThrowsAsync<ChannelClosedException>(() =>
            pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Clear_DiscardsQueuedItemsAndWaitsForANewEvent()
    {
        var queue = new MonitorEventQueue();
        queue.Enqueue(new MonitorEvent());
        queue.Enqueue(new MonitorEvent());
        Assert.Equal(2, queue.Count);
        queue.Clear();
        queue.Clear();
        Assert.Equal(0, queue.Count);

        var pending = queue.DequeueAsync(TestContext.Current.CancellationToken);
        Assert.False(pending.IsCompleted);
        var next = new MonitorEvent();
        queue.Enqueue(next);
        Assert.Same(next, await pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public async Task CancelledReader_DoesNotConsumeEventsOrDisturbFifo()
    {
        var queue = new MonitorEventQueue();
        using var cancellation = new CancellationTokenSource();
        var pending = queue.DequeueAsync(cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        var first = new MonitorEvent();
        var second = new MonitorEvent();
        queue.Enqueue(first);
        queue.Enqueue(second);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        Assert.Same(first, await queue.DequeueAsync(timeout.Token));
        Assert.Same(second, await queue.DequeueAsync(timeout.Token));
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public async Task ConcurrentProducers_DeliverEachEventToExactlyOneWaitingReader()
    {
        var queue = new MonitorEventQueue();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var events = Enumerable.Range(0, 32).Select(_ => new MonitorEvent()).ToArray();
        var readers = events.Select(_ => queue.DequeueAsync(timeout.Token)).ToArray();
        queue.Clear();
        await Task.WhenAll(events.Select(item => Task.Run(() => queue.Enqueue(item), timeout.Token)));
        var delivered = await Task.WhenAll(readers).WaitAsync(timeout.Token);
        Assert.True(events.ToHashSet().SetEquals(delivered));
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public async Task ClearAndCompetingReaders_DoNotLeavePhantomEvents()
    {
        var queue = new MonitorEventQueue();
        var events = Enumerable.Range(0, 32).Select(_ => new MonitorEvent()).ToArray();
        foreach (var item in events)
            queue.Enqueue(item);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var reading = Task.Run(() => queue.DequeueAsync(timeout.Token), timeout.Token);
        await Task.Run(queue.Clear, timeout.Token);
        var marker = new MonitorEvent();
        queue.Enqueue(marker);
        var received = await reading.WaitAsync(timeout.Token);
        if (!ReferenceEquals(marker, received))
        {
            Assert.Contains(received, events);
            Assert.Same(marker, await queue.DequeueAsync(timeout.Token));
        }
        Assert.Equal(0, queue.Count);
    }
}
