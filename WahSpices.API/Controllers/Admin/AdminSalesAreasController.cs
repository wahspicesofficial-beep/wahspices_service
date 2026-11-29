using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using WahSpices.API.Authorization;
using WahSpices.API.Controllers.Admin;
using WahSpices.Application.Common;
using WahSpices.Domain.Entities;
using WahSpices.Domain.Enums;
using WahSpices.Infrastructure.Data;

/// <summary>
/// Field-sales areas (beats), salesperson ↔ area assignment, the caller's own scope, and performance reports.
///  • Admin / partner (role has FieldSalesManage, or Super Admin): manage areas, see every salesperson.
///  • Salesperson (FieldSales only): sees their own areas and their own performance.
/// </summary>
[Route("api/admin/sales/areas")]
[ApiController]
[Authorize(Policy = "AdminOnly")]
[RequireModule("FieldSales")]
public class AdminSalesAreasController : AdminBaseController
{
    private readonly AppDbContext _db;
    public AdminSalesAreasController(AppDbContext db) { _db = db; }

    private ObjectResult ManagersOnly() =>
        StatusCode(403, ApiResponse<object>.Fail("FORBIDDEN", "Only an admin or partner can manage sales areas."));

    /// <summary>The caller's field-sales scope: am I a salesperson, which areas are mine.</summary>
    [HttpGet("me")]
    public async Task<IActionResult> Me()
    {
        var scope = await FieldSalesScope.GetAsync(HttpContext, _db);
        var areas = await _db.SalesAreas.Where(a => !a.IsDeleted && (scope.ManageAll || scope.AreaIds.Contains(a.Id)))
            .OrderBy(a => a.Name).Select(a => new { a.Id, a.Name, a.Code, a.City, a.IsActive }).ToListAsync();
        return Ok(ApiResponse<object>.Ok(new { scope.AdminId, scope.AdminName, scope.ManageAll, isSalesperson = scope.Restricted, areas }));
    }

    [HttpGet]
    public async Task<IActionResult> GetAll([FromQuery] bool? active = null)
    {
        var scope = await FieldSalesScope.GetAsync(HttpContext, _db);
        var q = _db.SalesAreas.Where(a => !a.IsDeleted);
        if (scope.Restricted) q = q.Where(a => scope.AreaIds.Contains(a.Id));
        if (active.HasValue) q = q.Where(a => a.IsActive == active.Value);
        var areas = await q.OrderBy(a => a.Name).Select(a => new
        {
            a.Id, a.Name, a.Code, a.City, a.Description, a.IsActive, a.CreatedAt,
            MemberIds = a.Members.Where(m => !m.IsDeleted).Select(m => m.AdminUserId).ToList(),
            ShopCount = a.Clients.Count(c => !c.IsDeleted),
        }).ToListAsync();
        var ids = areas.SelectMany(a => a.MemberIds).Distinct().ToList();
        var names = await _db.AdminUsers.Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Name);
        var orderStats = await _db.SalesOrders.Where(o => !o.IsDeleted && o.SalesAreaId != null && o.Status != nameof(SalesOrderStatus.Cancelled))
            .GroupBy(o => o.SalesAreaId!.Value).Select(g => new { AreaId = g.Key, Orders = g.Count(), Value = g.Sum(o => o.TotalAmount) }).ToListAsync();
        var items = areas.Select(a =>
        {
            var st = orderStats.FirstOrDefault(s => s.AreaId == a.Id);
            return new
            {
                a.Id, a.Name, a.Code, a.City, a.Description, a.IsActive, a.CreatedAt, a.ShopCount,
                SalespersonIds = a.MemberIds,
                Salespeople = a.MemberIds.Where(names.ContainsKey).Select(id => new { Id = id, Name = names[id] }),
                OrderCount = st?.Orders ?? 0, OrderValue = st?.Value ?? 0,
            };
        });
        return Ok(ApiResponse<object>.Ok(new { items, total = areas.Count }));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] SalesAreaRequest req)
    {
        var scope = await FieldSalesScope.GetAsync(HttpContext, _db);
        if (scope.Restricted) return ManagersOnly();
        var err = await Validate(req, null);
        if (err != null) return err;
        var area = new SalesArea { Name = req.Name!.Trim(), Code = Clean(req.Code), City = Clean(req.City), Description = Clean(req.Description), IsActive = req.IsActive ?? true, CreatedBy = AdminName };
        _db.SalesAreas.Add(area);
        await _db.SaveChangesAsync();
        await SetMembers(area.Id, req.SalespersonIds);
        return Ok(ApiResponse<object>.Ok(new { area.Id, area.Name }, $"Area {area.Name} created"));
    }

    [HttpPut("{id:int}")]
    public async Task<IActionResult> Update(int id, [FromBody] SalesAreaRequest req)
    {
        var scope = await FieldSalesScope.GetAsync(HttpContext, _db);
        if (scope.Restricted) return ManagersOnly();
        var area = await _db.SalesAreas.FirstOrDefaultAsync(a => a.Id == id && !a.IsDeleted);
        if (area == null) return NotFound(ApiResponse<object>.Fail("NOT_FOUND", "Area not found"));
        var err = await Validate(req, id);
        if (err != null) return err;
        area.Name = req.Name!.Trim(); area.Code = Clean(req.Code); area.City = Clean(req.City); area.Description = Clean(req.Description);
        area.IsActive = req.IsActive ?? area.IsActive; area.UpdatedBy = AdminName; area.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        if (req.SalespersonIds != null) await SetMembers(area.Id, req.SalespersonIds);
        return Ok(ApiResponse<object>.Ok(new { area.Id, area.Name }, "Area updated"));
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id)
    {
        var scope = await FieldSalesScope.GetAsync(HttpContext, _db);
        if (scope.Restricted) return ManagersOnly();
        var area = await _db.SalesAreas.FirstOrDefaultAsync(a => a.Id == id && !a.IsDeleted);
        if (area == null) return NotFound(ApiResponse<object>.Fail("NOT_FOUND", "Area not found"));
        var shops = await _db.RetailClients.CountAsync(c => c.SalesAreaId == id && !c.IsDeleted);
        if (shops > 0) return BadRequest(ApiResponse<object>.Fail("HAS_SHOPS", $"{shops} shop(s) are in {area.Name}. Move them to another area first (or mark the area inactive)."));
        area.IsDeleted = true; area.UpdatedBy = AdminName; area.UpdatedAt = DateTime.UtcNow;
        foreach (var m in await _db.SalesAreaMembers.Where(m => m.SalesAreaId == id && !m.IsDeleted).ToListAsync()) m.IsDeleted = true;
        await _db.SaveChangesAsync();
        return Ok(ApiResponse<object>.Ok(new { deleted = true }, "Area deleted"));
    }

    /// <summary>Admin users who can use Field Sales (pick list for areas / orders), with their areas.</summary>
    [HttpGet("salespeople")]
    public async Task<IActionResult> Salespeople()
    {
        var scope = await FieldSalesScope.GetAsync(HttpContext, _db);
        var users = await _db.AdminUsers.Include(u => u.AdminRole).Where(u => !u.IsDeleted && u.IsActive).ToListAsync();
        var list = users.Where(u => scope.ManageAll || u.Id == scope.AdminId)
            .Where(u => AdminPermissions.IsSuperAdmin(u) || AdminPermissions.Effective(u).GetValueOrDefault("FieldSales"))
            .Select(u => new
            {
                u.Id, u.Name, u.Email, RoleName = u.AdminRole?.Name ?? u.Role,
                IsManager = AdminPermissions.IsSuperAdmin(u) || AdminPermissions.Effective(u).GetValueOrDefault(FieldSalesModules.Manage),
            }).ToList();
        var ids = list.Select(u => u.Id).ToList();
        var memberships = await _db.SalesAreaMembers.Where(m => !m.IsDeleted && ids.Contains(m.AdminUserId) && !m.SalesArea.IsDeleted)
            .Select(m => new { m.AdminUserId, m.SalesAreaId, AreaName = m.SalesArea.Name }).ToListAsync();
        return Ok(ApiResponse<object>.Ok(list.Select(u => new
        {
            u.Id, u.Name, u.Email, u.RoleName, u.IsManager,
            Areas = memberships.Where(m => m.AdminUserId == u.Id).Select(m => new { Id = m.SalesAreaId, Name = m.AreaName }),
        }).OrderBy(u => u.IsManager).ThenBy(u => u.Name)));
    }

    /// <summary>
    /// Who sold what: totals, by salesperson, by area, top shops and day-by-day for a date range
    /// (cancelled orders excluded). A salesperson only gets their own figures.
    /// </summary>
    [HttpGet("performance")]
    public async Task<IActionResult> Performance([FromQuery] DateTime? from, [FromQuery] DateTime? to, [FromQuery] int? salespersonId, [FromQuery] int? areaId)
    {
        var scope = await FieldSalesScope.GetAsync(HttpContext, _db);
        var f = (from ?? DateTime.UtcNow.Date.AddDays(-29)).Date;
        var t = (to ?? DateTime.UtcNow.Date).Date.AddDays(1);
        var q = _db.SalesOrders.Where(o => !o.IsDeleted && o.Status != nameof(SalesOrderStatus.Cancelled) && o.OrderDate >= f && o.OrderDate < t);
        if (scope.Restricted) q = q.Where(o => o.SalespersonId == scope.AdminId);
        else if (salespersonId.HasValue) q = q.Where(o => o.SalespersonId == salespersonId.Value);
        if (areaId.HasValue) q = q.Where(o => o.SalesAreaId == areaId.Value);

        var rows = await q.Select(o => new
        {
            o.SalespersonId, o.SalespersonName, o.SalesAreaId, AreaName = o.SalesArea != null ? o.SalesArea.Name : null,
            o.ClientId, ClientName = o.Client.Name, o.OrderDate, o.TotalAmount, o.Status, o.IsBilled,
        }).ToListAsync();

        var bySalesperson = rows.GroupBy(r => new { r.SalespersonId, Name = r.SalespersonId == null ? r.SalespersonName : null })
            .Select(g => new
            {
                SalespersonId = g.Key.SalespersonId,
                Name = g.Select(r => r.SalespersonName).FirstOrDefault() ?? "—",
                Orders = g.Count(), Value = g.Sum(r => r.TotalAmount),
                Delivered = g.Count(r => r.Status == nameof(SalesOrderStatus.Delivered) || r.Status == nameof(SalesOrderStatus.Billed)),
                BilledValue = g.Where(r => r.IsBilled).Sum(r => r.TotalAmount),
                Shops = g.Select(r => r.ClientId).Distinct().Count(),
                LastOrderAt = g.Max(r => r.OrderDate),
            }).OrderByDescending(x => x.Value).ToList();
        var byArea = rows.GroupBy(r => new { r.SalesAreaId, r.AreaName })
            .Select(g => new { AreaId = g.Key.SalesAreaId, Name = g.Key.AreaName ?? "No area", Orders = g.Count(), Value = g.Sum(r => r.TotalAmount), Shops = g.Select(r => r.ClientId).Distinct().Count() })
            .OrderByDescending(x => x.Value).ToList();
        var topShops = rows.GroupBy(r => new { r.ClientId, r.ClientName, r.AreaName })
            .Select(g => new { ClientId = g.Key.ClientId, Name = g.Key.ClientName, Area = g.Key.AreaName, Orders = g.Count(), Value = g.Sum(r => r.TotalAmount), LastOrderAt = g.Max(r => r.OrderDate) })
            .OrderByDescending(x => x.Value).Take(20).ToList();
        var byDay = rows.GroupBy(r => r.OrderDate.Date).OrderBy(g => g.Key)
            .Select(g => new { Date = g.Key, Orders = g.Count(), Value = g.Sum(r => r.TotalAmount) }).ToList();

        return Ok(ApiResponse<object>.Ok(new
        {
            From = f, To = t.AddDays(-1), scope.ManageAll,
            Totals = new
            {
                Orders = rows.Count, Value = rows.Sum(r => r.TotalAmount),
                Shops = rows.Select(r => r.ClientId).Distinct().Count(),
                Salespeople = rows.Select(r => r.SalespersonId).Distinct().Count(),
                AvgOrder = rows.Count == 0 ? 0 : Math.Round(rows.Sum(r => r.TotalAmount) / rows.Count, 2),
            },
            BySalesperson = bySalesperson, ByArea = byArea, TopShops = topShops, ByDay = byDay,
        }));
    }

    private async Task<IActionResult?> Validate(SalesAreaRequest req, int? id)
    {
        if (string.IsNullOrWhiteSpace(req.Name)) return BadRequest(ApiResponse<object>.Fail("VALIDATION", "Area name is required.", "name"));
        if (req.Name.Trim().Length > 100) return BadRequest(ApiResponse<object>.Fail("VALIDATION", "Area name is too long (max 100).", "name"));
        var name = req.Name.Trim();
        if (await _db.SalesAreas.AnyAsync(a => !a.IsDeleted && a.Name == name && a.Id != id))
            return BadRequest(ApiResponse<object>.Fail("DUPLICATE", $"An area called {name} already exists.", "name"));
        if (req.SalespersonIds is { Count: > 0 })
        {
            var ids = req.SalespersonIds.Distinct().ToList();
            var found = await _db.AdminUsers.CountAsync(u => ids.Contains(u.Id) && !u.IsDeleted);
            if (found != ids.Count) return BadRequest(ApiResponse<object>.Fail("VALIDATION", "One of the salespeople was not found.", "salespersonIds"));
        }
        return null;
    }

    private async Task SetMembers(int areaId, List<int>? salespersonIds)
    {
        var want = (salespersonIds ?? new List<int>()).Distinct().ToHashSet();
        var current = await _db.SalesAreaMembers.Where(m => m.SalesAreaId == areaId && !m.IsDeleted).ToListAsync();
        foreach (var m in current.Where(m => !want.Contains(m.AdminUserId))) { m.IsDeleted = true; m.UpdatedBy = AdminName; m.UpdatedAt = DateTime.UtcNow; }
        foreach (var uid in want.Where(u => current.All(m => m.AdminUserId != u)))
            _db.SalesAreaMembers.Add(new SalesAreaMember { SalesAreaId = areaId, AdminUserId = uid, CreatedBy = AdminName });
        await _db.SaveChangesAsync();
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

public record SalesAreaRequest(string? Name, string? Code, string? City, string? Description, bool? IsActive, List<int>? SalespersonIds);
