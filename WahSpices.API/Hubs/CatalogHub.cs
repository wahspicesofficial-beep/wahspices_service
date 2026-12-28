using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace WahSpices.API.Hubs;

/// <summary>
/// Public, read-only real-time channel for the shop (/hubs/catalog). Server → client only:
///   "products-updated"  [ ProductDto | { id, removed: true } ] — same shape as GET /api/products items.
/// Anonymous on purpose (guests see prices too); clients can't invoke anything (no hub methods), and the
/// SignalR receive limit is tiny, so a connection can only listen.
/// </summary>
[AllowAnonymous]
public sealed class CatalogHub : Hub
{
    public const string Path = "/hubs/catalog";
    public const string ProductsUpdated = "products-updated";
}
