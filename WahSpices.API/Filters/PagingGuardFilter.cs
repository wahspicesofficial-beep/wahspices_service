using Microsoft.AspNetCore.Mvc.Filters;

namespace WahSpices.API.Filters;

/// <summary>
/// Safety net for every list endpoint: <c>page</c> is at least 1 and <c>limit</c> / <c>pageSize</c> is between 1 and
/// <see cref="MaxLimit"/>, whatever the client sends. Stops "?limit=10000000" table dumps (memory / DB DoS) and
/// "?page=0" (negative Skip → 500). Endpoints keep their own, stricter clamps; this only bounds the extremes.
/// </summary>
public sealed class PagingGuardFilter : IActionFilter
{
    public const int MaxLimit = 2000;   // the largest page any admin screen asks for (a month of expenses)
    private static readonly string[] PageNames = { "page", "pageNumber" };
    private static readonly string[] LimitNames = { "limit", "pageSize", "take" };

    public void OnActionExecuting(ActionExecutingContext context)
    {
        var args = context.ActionArguments;
        foreach (var n in PageNames)
            if (args.TryGetValue(n, out var v)) args[n] = v switch { int i => Math.Max(1, i), null => null, _ => v };
        foreach (var n in LimitNames)
            if (args.TryGetValue(n, out var v)) args[n] = v switch { int i => Math.Clamp(i, 1, MaxLimit), null => null, _ => v };

        // filter/DTO objects bound from the query string (e.g. InvoiceFilterParams { Page, Limit })
        foreach (var arg in args.Values)
        {
            if (arg == null || arg is string || arg.GetType().IsPrimitive) continue;
            var t = arg.GetType();
            if (!t.IsClass || t.Namespace?.StartsWith("WahSpices") != true) continue;
            Clamp(arg, t.GetProperty("Page"), 1, int.MaxValue);
            Clamp(arg, t.GetProperty("Limit"), 1, MaxLimit);
            Clamp(arg, t.GetProperty("PageSize"), 1, MaxLimit);
        }
    }

    private static void Clamp(object target, System.Reflection.PropertyInfo? p, int min, int max)
    {
        if (p == null || !p.CanWrite || !p.CanRead) return;
        if (p.PropertyType == typeof(int)) p.SetValue(target, Math.Clamp((int)p.GetValue(target)!, min, max));
        else if (p.PropertyType == typeof(int?) && p.GetValue(target) is int v) p.SetValue(target, Math.Clamp(v, min, max));
    }

    public void OnActionExecuted(ActionExecutedContext context) { }
}
