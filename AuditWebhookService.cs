using System.Threading.Channels;

namespace EmqxMonitor;

internal sealed class AuditWebhookService(
    AuditNotificationSettings settings, Database db, ILogger<AuditWebhookService> logger,
    TimeProvider? clock = null) : BackgroundService
{
    private const int Capacity = 32;
    private static readonly TimeSpan AttemptInterval = TimeSpan.FromSeconds(1);
    private readonly TimeProvider _time = clock ?? TimeProvider.System;
    private readonly AuditDeliveryHistory _history = new(db, "webhook", logger);
    private readonly SemaphoreSlim _slots = new(Capacity, Capacity);
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly Channel<Pending> _queue = Channel.CreateBounded<Pending>(new BoundedChannelOptions(Capacity)
    {
        SingleReader = true,
    });
    private long? _lastStarted;

    internal bool TryQueue(AuditNotificationEvent report)
    {
        lock (settings.Gate)
        {
            var (options, changed) = settings.Webhook;
            if (options == null || !options.Roots.Contains(report.RootFingerprint)) return false;
            if (!_slots.Wait(0))
            {
                _history.Record(new(_time.GetUtcNow(), "queue_full", 0), test: false, persist: false);
                return false;
            }
            if (_queue.Writer.TryWrite(new Pending(report, changed))) return true;
            _slots.Release();
            return false;
        }
    }

    internal AuditDeliveryResult? GetResult(bool test) => _history.Get(test);
    internal void ClearResults() => _history.Clear();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var active = new List<Task>(Capacity);
        try
        {
            await foreach (var pending in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                active.RemoveAll(task => task.IsCompleted);
                active.Add(DeliverAsync(pending, stoppingToken));
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            await Task.WhenAll(active);
        }
    }

    private async Task DeliverAsync(Pending pending, CancellationToken stoppingToken)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, pending.Changed);
        try
        {
            var result = await AuditWebhookDelivery.RetryAsync(
                token => SendAttemptAsync(pending, token),
                (delay, token) => Task.Delay(delay, _time, token), _time, cancellation.Token);
            lock (settings.Gate)
            {
                if (!pending.Changed.IsCancellationRequested && !cancellation.IsCancellationRequested)
                    _history.Record(result, test: false);
            }
        }
        catch (OperationCanceledException) when (pending.Changed.IsCancellationRequested || cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning("Audit webhook delivery failed ({Failure}).", ex.GetType().Name);
            lock (settings.Gate)
            {
                if (!pending.Changed.IsCancellationRequested && !cancellation.IsCancellationRequested)
                    _history.Record(new(_time.GetUtcNow(), "failed", 0), test: false);
            }
        }
        finally
        {
            _slots.Release();
        }
    }

    private async Task<string> SendAttemptAsync(Pending pending, CancellationToken cancellationToken)
    {
        await _sending.WaitAsync(cancellationToken);
        try
        {
            if (_lastStarted is { } last)
            {
                var remaining = AttemptInterval - _time.GetElapsedTime(last);
                if (remaining > TimeSpan.Zero)
                    await Task.Delay(remaining, _time, cancellationToken);
            }

            Task<string> sending;
            lock (settings.Gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (options, changed) = settings.Webhook;
                if (options == null || changed != pending.Changed || !options.Roots.Contains(pending.Event.RootFingerprint))
                    throw new OperationCanceledException(cancellationToken);

                _lastStarted = _time.GetTimestamp();
                sending = AuditWebhookDelivery.SendAsync(options, pending.Event, _time, test: false, cancellationToken);
            }
            return await sending;
        }
        finally
        {
            _sending.Release();
        }
    }

    internal async Task<AuditDeliveryResult> TestAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        CancellationTokenSource cancellation;
        CancellationToken revision;
        Task<string> sending;
        lock (settings.Gate)
        {
            var (options, changed) = settings.WebhookTest;
            if (options == null) return new(now, "disabled", 0);
            if (!_history.TryStartTest(now)) return new(now, "rate_limited", 0);

            revision = changed;
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, revision);
            sending = AuditWebhookDelivery.SendAsync(options, AuditNotificationEvent.Test(now), _time, test: true, cancellation.Token);
        }

        using (cancellation)
        {
            try
            {
                var status = await sending;
                lock (settings.Gate)
                {
                    if (!revision.IsCancellationRequested && !cancellation.IsCancellationRequested)
                        return _history.Record(new(_time.GetUtcNow(), status, 1), test: true);
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        return new(_time.GetUtcNow(), "configuration_changed", 0);
    }

    private sealed record Pending(AuditNotificationEvent Event, CancellationToken Changed);
}
