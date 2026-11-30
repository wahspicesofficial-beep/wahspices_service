using WahSpices.Infrastructure.Messaging;

namespace WahSpices.API.Services.WhatsApp;

/// <summary>
/// Drains the WhatsApp notification queue: composes each job (fresh DB scope), sends the event's template and logs it.
/// Temporary failures (network, Meta 5xx / rate limits) are retried with back-off: 10 s, 1 min, 5 min — then marked failed.
/// Never throws into the host; requests that queued the job never wait for it.
/// </summary>
public sealed class WhatsAppDispatcher(IWhatsAppQueue queue, IServiceScopeFactory scopes, ILogger<WhatsAppDispatcher> log) : BackgroundService
{
    private static readonly TimeSpan[] Backoff = { TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5) };

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        await foreach (var job in queue.Reader.ReadAllAsync(stop))
        {
            try { await RunAsync(job, stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogError(ex, "WhatsApp job [{Label}] crashed", job.Label); }
        }
    }

    private async Task RunAsync(WaJob job, CancellationToken stop)
    {
        using var scope = scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var messenger = sp.GetRequiredService<WhatsAppMessenger>();
        if (!messenger.Api.IsConfigured) return;   // switched off / not set up — drop silently

        job.Composed ??= await job.Compose(sp, stop);
        if (job.Composed == null) return;          // nothing to send (no phone, online order before payment …)

        job.Attempts++;
        var retry = await messenger.SendNotificationAsync(job, stop);
        if (retry == null) return;

        if (job.Attempts > Backoff.Length)
        {
            log.LogWarning("WhatsApp [{Label}] gave up after {Attempts} attempts: {Error}", job.Label, job.Attempts, retry.Error);
            if (job.MessageId.HasValue) await messenger.MarkFailedAsync(job.MessageId.Value, retry.Error, stop);
            return;
        }
        var wait = Backoff[job.Attempts - 1];
        log.LogInformation("WhatsApp [{Label}] retry in {Wait} ({Error})", job.Label, wait, retry.Error);
        _ = Task.Delay(wait, stop).ContinueWith(_ => queue.Enqueue(job), TaskContinuationOptions.OnlyOnRanToCompletion);
    }
}
