using System.Net;
using Microsoft.Extensions.Http.Resilience;
using Polly;
using Polly.CircuitBreaker;
using Polly.Retry;
using Polly.Timeout;

namespace WahSpices.API.Extensions;

/// <summary>
/// Circuit breaker + timeout (+ safe retries) for every outbound HTTP integration — Razorpay, WhatsApp Cloud API,
/// Shiprocket, Turnstile. When a partner is down, the breaker opens after a burst of failures and calls fail fast
/// for <c>BreakSeconds</c> instead of tying up request threads and background workers for the full timeout.
///
///   • retry: ONLY idempotent methods (GET / HEAD / OPTIONS) — a POST that creates a payment order or sends a
///     WhatsApp message is never sent twice;
///   • circuit breaker: opens when ≥ 50 % of at least 6 calls in 30 s fail (5xx, 408, 429, network, timeout);
///     4xx answers (bad credentials, validation) never trip it;
///   • per-attempt timeout = the client's own timeout.
/// Open circuit → <see cref="BrokenCircuitException"/>, turned into HTTP 503 SERVICE_UNAVAILABLE by ExceptionMiddleware.
/// Tune with Resilience:&lt;client&gt;:BreakSeconds / FailureRatio / MinimumThroughput.
/// </summary>
public static class ResilienceExtensions
{
    public static IHttpClientBuilder AddWahResilience(this IHttpClientBuilder builder, string name, TimeSpan attemptTimeout, IConfiguration config)
    {
        var section = config.GetSection($"Resilience:{name}");
        var breakSeconds = Math.Clamp(section.GetValue("BreakSeconds", 30), 5, 600);
        var failureRatio = Math.Clamp(section.GetValue("FailureRatio", 0.5), 0.1, 1.0);
        var minThroughput = Math.Clamp(section.GetValue("MinimumThroughput", 6), 2, 1000);

        builder.AddResilienceHandler($"wah-{name}", (pipeline, ctx) =>
        {
            var log = ctx.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Resilience");

            pipeline.AddRetry(new HttpRetryStrategyOptions
            {
                MaxRetryAttempts = 2,
                Delay = TimeSpan.FromMilliseconds(400),
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                ShouldHandle = args =>
                {
                    var method = args.Context.GetRequestMessage()?.Method;
                    var idempotent = method == HttpMethod.Get || method == HttpMethod.Head || method == HttpMethod.Options;
                    return ValueTask.FromResult(idempotent && HttpClientResiliencePredicates.IsTransient(args.Outcome));
                },
            });

            pipeline.AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions
            {
                FailureRatio = failureRatio,
                MinimumThroughput = minThroughput,
                SamplingDuration = TimeSpan.FromSeconds(30),
                BreakDuration = TimeSpan.FromSeconds(breakSeconds),
                ShouldHandle = args => ValueTask.FromResult(HttpClientResiliencePredicates.IsTransient(args.Outcome)),
                OnOpened = args =>
                {
                    log.LogWarning("Circuit OPEN for {Client} for {Seconds}s after repeated failures ({Status})",
                        name, args.BreakDuration.TotalSeconds,
                        args.Outcome.Result?.StatusCode.ToString() ?? args.Outcome.Exception?.GetType().Name);
                    return default;
                },
                OnClosed = _ => { log.LogInformation("Circuit closed for {Client} — calls flowing again", name); return default; },
            });

            pipeline.AddTimeout(new HttpTimeoutStrategyOptions { Timeout = attemptTimeout });
        });

        // The resilience pipeline owns timeouts now; keep HttpClient's own timeout as an outer safety net only.
        builder.ConfigureHttpClient(c => c.Timeout = attemptTimeout * 3 + TimeSpan.FromSeconds(5));
        return builder;
    }

    /// <summary>True for the exceptions the pipeline throws when a partner is unavailable.</summary>
    public static bool IsDependencyUnavailable(Exception ex) =>
        ex is BrokenCircuitException or TimeoutRejectedException
        || (ex is HttpRequestException h && h.StatusCode is null or HttpStatusCode.ServiceUnavailable or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout);
}
