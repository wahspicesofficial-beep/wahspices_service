using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using WahSpices.Domain.Entities;

namespace WahSpices.Infrastructure.Services;

/// <summary>Receives the ids of products whose shopper-visible data (price, MRP, stock, pack sizes, visibility) changed.</summary>
public interface ICatalogChangeSink
{
    void ProductsChanged(IReadOnlyCollection<int> productIds);
}

/// <summary>
/// Watches every SaveChanges for Product / ProductVariant changes — admin price edits, pack-size edits, stock running
/// out (StockSyncInterceptor flips InStock), drafts, deletes — and, once the save has COMMITTED, hands the product ids
/// to the sink (which pushes them to shoppers in real time). Nothing is sent for a save that fails.
/// Register AFTER StockSyncInterceptor so the InStock flips it makes are included.
/// </summary>
public sealed class CatalogChangeInterceptor(ICatalogChangeSink sink) : SaveChangesInterceptor
{
    private static readonly ConditionalWeakTable<DbContext, HashSet<int>> Pending = new();

    public override InterceptionResult<int> SavingChanges(DbContextEventData e, InterceptionResult<int> result)
    { Collect(e.Context); return result; }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData e, InterceptionResult<int> result, CancellationToken ct = default)
    { Collect(e.Context); return ValueTask.FromResult(result); }

    public override int SavedChanges(SaveChangesCompletedEventData e, int result)
    { Flush(e.Context); return result; }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData e, int result, CancellationToken ct = default)
    { Flush(e.Context); return ValueTask.FromResult(result); }

    public override void SaveChangesFailed(DbContextErrorEventData e) { if (e.Context != null) Pending.Remove(e.Context); }

    public override Task SaveChangesFailedAsync(DbContextErrorEventData e, CancellationToken ct = default)
    { if (e.Context != null) Pending.Remove(e.Context); return Task.CompletedTask; }

    private static void Collect(DbContext? db)
    {
        if (db == null) return;
        HashSet<int>? ids = null;
        foreach (var entry in db.ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted)) continue;
            int id = entry.Entity switch
            {
                Product p => p.Id,
                ProductVariant v => v.ProductId,
                _ => 0,
            };
            if (id <= 0 && entry.Entity is not Product) continue;   // new products get their id on save — picked up below
            ids ??= Pending.GetOrCreateValue(db);
            if (id > 0) ids.Add(id);
            else if (entry.Entity is Product np) ids.Add(-RuntimeHelpers.GetHashCode(np));   // placeholder, resolved in Flush
        }
    }

    private void Flush(DbContext? db)
    {
        if (db == null || !Pending.TryGetValue(db, out var ids)) return;
        Pending.Remove(db);
        // a brand-new product (placeholder id) now has its real id on the tracked entity
        var real = ids.Where(i => i > 0).ToHashSet();
        if (ids.Any(i => i < 0))
            foreach (var p in db.ChangeTracker.Entries<Product>().Select(x => x.Entity))
                if (ids.Contains(-RuntimeHelpers.GetHashCode(p)) && p.Id > 0) real.Add(p.Id);
        if (real.Count > 0) sink.ProductsChanged(real);
    }
}
