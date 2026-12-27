using System.IO.Compression;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.ResponseCompression;
using WahSpices.Infrastructure.Data;

namespace WahSpices.API.Extensions;

/// <summary>
/// Everything that lets the API run as N identical, stateless instances behind a load balancer:
///   • Brotli / Gzip response compression for JSON, HTML, SVG, JS, CSS (images are already compressed);
///   • ISharedState — lockouts, OTP throttles, single-use tokens in SQL Server instead of process memory;
///   • IDistributedLock — background jobs run on one instance at a time;
///   • /health/live (process up, no dependencies) and /health/ready (database reachable) for LB probes;
///   • graceful shutdown so in-flight requests finish when an instance is drained.
/// Remaining per-instance things are documented in SCALING.md (uploads folder, SignalR, in-process mail queue).
/// </summary>
public static class ScaleOutExtensions
{
    public static WebApplicationBuilder AddWahScaleOut(this WebApplicationBuilder builder)
    {
        var services = builder.Services;

        // ── Compression: Brotli first (≈15–25 % smaller than gzip), gzip for older clients ──
        services.AddResponseCompression(o =>
        {
            o.EnableForHttps = true;   // responses that mix secrets with attacker-reflected input are excluded below
            o.Providers.Add<BrotliCompressionProvider>();
            o.Providers.Add<GzipCompressionProvider>();
            o.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(new[]
            {
                "application/json", "application/problem+json", "image/svg+xml", "text/csv",
            });
        });
        // "Fastest" keeps CPU low on a small host while still giving most of the size win for JSON.
        services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
        services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);

        // ── Shared state + cluster lock ──
        services.AddSingleton<SharedState>();
        services.AddSingleton<ISharedState>(sp => sp.GetRequiredService<SharedState>());
        services.AddSingleton<IDistributedLock, SqlDistributedLock>();

        // ── Drain: give in-flight requests time to finish when the LB takes this instance out ──
        services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(
            Math.Clamp(builder.Configuration.GetValue("Scale:ShutdownTimeoutSeconds", 25), 5, 120)));
        return builder;
    }

    /// <summary>Compression for API responses except token-bearing auth endpoints (BREACH-style length leaks).</summary>
    public static WebApplication UseWahCompression(this WebApplication app)
    {
        app.UseWhen(ctx => !IsAuthPath(ctx.Request.Path), b => b.UseResponseCompression());
        return app;
    }

    private static bool IsAuthPath(PathString p) =>
        p.StartsWithSegments("/api/auth") || p.StartsWithSegments("/api/admin/auth") || p.StartsWithSegments("/hubs");

    /// <summary>/health (existing, all checks), /health/live (no dependencies), /health/ready (database).</summary>
    public static WebApplication MapWahHealth(this WebApplication app)
    {
        var full = app.HealthCheckOptions();
        app.MapHealthChecks("/health", full);
        app.MapHealthChecks("/health/live", new HealthCheckOptions
        {
            Predicate = _ => false,                       // liveness: the process answers — never restart for a DB outage
            ResponseWriter = full.ResponseWriter,
            ResultStatusCodes = full.ResultStatusCodes,
        });
        app.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = c => c.Tags.Contains("ready"),    // readiness: take traffic only when the DB is reachable
            ResponseWriter = full.ResponseWriter,
            ResultStatusCodes = full.ResultStatusCodes,
        });
        return app;
    }
}
