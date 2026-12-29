using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using WahSpices.API.Hubs;
using WahSpices.Application.DTOs.Product;
using WahSpices.Infrastructure.Data;
using WahSpices.Infrastructure.Services;

namespace WahSpices.API.Services;

/// <summary>
/// The shopper-visible commercial state of every published product (price, MRP, stock, pack sizes, min / max order qty),
/// read from the database and cached for a couple of seconds. Used by
///   • GET /api/products/live-state — shop pages re-sync after a reconnect, when the tab becomes visible, and every 30 s;
///   • <see cref="CatalogWatcher"/> — pushes changes made by ANY server process / raw SQL / stock jobs to this process's
///     SignalR clients (the save-time broadcaster only sees saves made in its own process).
/// </summary>
public sealed class CatalogLiveState(IServiceScopeFactory scopes)
{
    public sealed record Snapshot(DateTime At, IReadOnlyList<ProductDto> Items, string Version, IReadOnlyDictionary<int, string> Signatures);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile Snapshot? _snap;

    /// <summary>Fingerprint of what a shopper sees for one product — changes iff a live update is needed.</summary>
    public static string Signature(ProductDto p) => JsonSerializer.Serialize(new
    {
        p.Price, p.Mrp, p.InStock, p.MinOrderQty, p.MaxOrderQty,
        v = p.Variants.Select(x => new { x.Id, x.Weight, x.Price, x.Mrp, x.InStock, x.IsDefault }),
    }, Json);

    public async Task<Snapshot> GetAsync(TimeSpan maxAge, CancellationToken ct = default)
    {
        var s = _snap;
        if (s != null && DateTime.UtcNow - s.At < maxAge) return s;
        await _gate.WaitAsync(ct);
        try
        {
            s = _snap;
            if (s != null && DateTime.UtcNow - s.At < maxAge) return s;
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var products = await db.Products.AsNoTracking()
                .Include(p => p.Variants)
                .Where(p => !p.IsDeleted && !p.IsDraft)
                .OrderBy(p => p.Id)
                .Take(5000)
                .ToListAsync(ct);
            var items = new List<ProductDto>(products.Count);
            var sigs = new Dictionary<int, string>(products.Count);
            var all = new StringBuilder();
            foreach (var p in products)
            {
                p.Variants = p.Variants.Where(v => !v.IsDeleted).ToList();
                var dto = ProductService.MapDto(p);
                var sig = Signature(dto);
                items.Add(dto);
                sigs[p.Id] = sig;
                all.Append(p.Id).Append('=').Append(sig).Append('\n');
            }
            var version = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(all.ToString())))[..20].ToLowerInvariant();
            return _snap = new Snapshot(DateTime.UtcNow, items, version, sigs);
        }
        finally { _gate.Release(); }
    }
}

/// <summary>
/// Every few seconds compares the live state with what this process last sent and pushes the difference to its
/// SignalR clients. Catches changes the save-time <see cref="CatalogBroadcaster"/> can't see: saves handled by another
/// server process (IIS recycle overlap, more than one instance), stock jobs, or data edited directly in the database.
/// </summary>
public sealed class CatalogWatcher(CatalogLiveState state, IHubContext<CatalogHub> hub, ILogger<CatalogWatcher> log) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(4);
    private readonly object _lock = new();
    private Dictionary<int, string>? _sent;

    /// <summary>Called by the broadcaster after it pushed these products, so the watcher doesn't send them again.</summary>
    public void Remember(IEnumerable<ProductDto> pushed, IEnumerable<int> removed)
    {
        lock (_lock)
        {
            if (_sent == null) return;
            foreach (var p in pushed) _sent[p.Id] = CatalogLiveState.Signature(p);
            foreach (var id in removed) _sent.Remove(id);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        await Task.Delay(TimeSpan.FromSeconds(10), stop);   // let the app finish starting
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var snap = await state.GetAsync(TimeSpan.FromSeconds(2), stop);
                var payload = new List<object>();
                var changedIds = new List<int>();
                lock (_lock)
                {
                    if (_sent == null) { _sent = new Dictionary<int, string>(snap.Signatures); }
                    else
                    {
                        foreach (var p in snap.Items)
                            if (!_sent.TryGetValue(p.Id, out var old) || old != snap.Signatures[p.Id]) { payload.Add(p); changedIds.Add(p.Id); }
                        foreach (var gone in _sent.Keys.Where(id => !snap.Signatures.ContainsKey(id)).ToList())
                        { payload.Add(new { id = gone, removed = true }); changedIds.Add(gone); }
                        _sent = new Dictionary<int, string>(snap.Signatures);
                    }
                }
                if (payload.Count > 0)
                {
                    await hub.Clients.All.SendAsync(CatalogHub.ProductsUpdated, payload, stop);
                    log.LogInformation("Catalog watcher pushed {Count} changed product(s): {Ids}", changedIds.Count, string.Join(",", changedIds.Take(20)));
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex) { log.LogWarning(ex, "Catalog watcher check failed"); }
            await Task.Delay(Interval, stop);
        }
    }
}
