using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using WahSpices.API.Hubs;
using WahSpices.Infrastructure.Data;
using WahSpices.Infrastructure.Services;

namespace WahSpices.API.Services;

/// <summary>
/// Pushes changed products to every open shop page (CatalogHub) so prices, MRP, stock and pack sizes update live
/// without a reload. Changes are coalesced for 300 ms (an admin save touching 5 pack sizes = one message), then
/// the products are re-read from the database — what shoppers receive is always the committed, server-side truth,
/// in exactly the GET /api/products shape. Drafts / deleted products are sent as { id, removed: true }.
/// </summary>
public sealed class CatalogBroadcaster(IServiceScopeFactory scopes, IHubContext<CatalogHub> hub, CatalogWatcher watcher, ILogger<CatalogBroadcaster> log)
    : BackgroundService, ICatalogChangeSink
{
    private readonly Channel<int> _queue = Channel.CreateBounded<int>(new BoundedChannelOptions(5000)
    { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    public void ProductsChanged(IReadOnlyCollection<int> productIds)
    {
        foreach (var id in productIds) _queue.Writer.TryWrite(id);
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (await _queue.Reader.WaitToReadAsync(stop))
        {
            await Task.Delay(300, stop);   // coalesce a burst of saves
            var ids = new HashSet<int>();
            while (_queue.Reader.TryRead(out var id) && ids.Count < 500) ids.Add(id);
            if (ids.Count == 0) continue;
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var products = await db.Products.AsNoTracking().IgnoreQueryFilters()
                    .Include(p => p.Variants)
                    .Where(p => ids.Contains(p.Id))
                    .ToListAsync(stop);
                var payload = new List<object>();
                foreach (var p in products)
                {
                    if (p.IsDeleted || p.IsDraft) { payload.Add(new { id = p.Id, removed = true }); continue; }
                    p.Variants = p.Variants.Where(v => !v.IsDeleted).ToList();
                    payload.Add(ProductService.MapDto(p));
                }
                foreach (var gone in ids.Except(products.Select(p => p.Id))) payload.Add(new { id = gone, removed = true });
                if (payload.Count == 0) continue;
                await hub.Clients.All.SendAsync(CatalogHub.ProductsUpdated, payload, stop);
                watcher.Remember(payload.OfType<WahSpices.Application.DTOs.Product.ProductDto>(),
                    ids.Where(i => !payload.OfType<WahSpices.Application.DTOs.Product.ProductDto>().Any(d => d.Id == i)));
                log.LogInformation("Live catalog update sent for {Count} product(s): {Ids}", ids.Count, string.Join(",", ids.Take(20)));
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex) { log.LogWarning(ex, "Live catalog update failed for {Ids}", string.Join(",", ids.Take(20))); }
        }
    }
}
