using System.Globalization;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WahSpices.Application.Interfaces.Services;
using WahSpices.Domain.Entities;
using WahSpices.Domain.Enums;
using WahSpices.Infrastructure.Data;
using WahSpices.Infrastructure.Email;

namespace WahSpices.Infrastructure.Messaging;

/// <summary>One automatic WhatsApp message, ready to send with the event's template.</summary>
public sealed class WaOutbound
{
    public string Event { get; init; } = "";
    /// <summary>WhatsApp number, international digits (919876543210).</summary>
    public string To { get; init; } = "";
    public string? Name { get; init; }
    public int? UserId { get; init; }
    public int? OrderId { get; init; }
    /// <summary>Body variables {{1}}, {{2}} … in order (OTP: the code).</summary>
    public List<string> Params { get; init; } = new();
    /// <summary>Value for the dynamic URL button suffix (order number) — OTP uses the code automatically.</summary>
    public string? ButtonParam { get; init; }
    public byte[]? Document { get; init; }
    public string? DocumentName { get; init; }
    /// <summary>Send this event only once per key (e.g. "order_shipped:42").</summary>
    public string? DedupeKey { get; init; }
    /// <summary>Send even if the customer replied STOP (OTP — they asked for it).</summary>
    public bool AllowOptedOut { get; init; }
}

public sealed class WaJob
{
    public WaJob(string label, Func<IServiceProvider, CancellationToken, Task<WaOutbound?>> compose) { Label = label; Compose = compose; }
    public string Label { get; }
    public Func<IServiceProvider, CancellationToken, Task<WaOutbound?>> Compose { get; }
    public WaOutbound? Composed { get; set; }
    public int Attempts { get; set; }
    /// <summary>WaMessage row created on the first attempt — retries update the same row.</summary>
    public int? MessageId { get; set; }
}

public interface IWhatsAppQueue
{
    bool Enqueue(WaJob job);
    ChannelReader<WaJob> Reader { get; }
}

public sealed class WhatsAppQueue : IWhatsAppQueue
{
    private readonly Channel<WaJob> _channel = Channel.CreateBounded<WaJob>(new BoundedChannelOptions(5000)
    {
        FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = false,
    });
    private readonly ILogger<WhatsAppQueue> _log;
    public WhatsAppQueue(ILogger<WhatsAppQueue> log) => _log = log;
    public ChannelReader<WaJob> Reader => _channel.Reader;

    public bool Enqueue(WaJob job)
    {
        if (_channel.Writer.TryWrite(job)) return true;
        _log.LogError("WhatsApp queue full — dropped [{Label}]", job.Label);
        return false;
    }
}

/// <summary>Automatic customer messages that are not order events (OTP, welcome).</summary>
public interface IWhatsAppNotifier
{
    /// <summary>True when WhatsApp sending is switched on in config (cheap check, no DB).</summary>
    bool Enabled { get; }
    /// <summary>Queues the OTP template. Returns false when WhatsApp is off or the number is not a valid mobile.</summary>
    bool Otp(string phone, string code);
    void Welcome(int userId);
    /// <summary>Order / payment / shipping / invoice / refund / return messages (same hooks as the order emails).</summary>
    IOrderEmails Orders { get; }
}

public sealed class WhatsAppNotifier : IWhatsAppNotifier, IOrderEmails
{
    private static readonly CultureInfo IN = CultureInfo.GetCultureInfo("en-IN");
    private readonly IWhatsAppQueue _queue;
    private readonly IConfiguration _config;

    public WhatsAppNotifier(IWhatsAppQueue queue, IConfiguration config) { _queue = queue; _config = config; }

    public bool Enabled => _config.GetValue<bool>("WhatsApp:Enabled");
    public IOrderEmails Orders => this;

    private void Q(string label, Func<IServiceProvider, CancellationToken, Task<WaOutbound?>> compose)
    {
        if (Enabled) _queue.Enqueue(new WaJob(label, compose));
    }

    public bool Otp(string phone, string code)
    {
        var to = IWhatsAppSender.NormalizeIndianMobile(phone);
        if (!Enabled || to == null) return false;
        return _queue.Enqueue(new WaJob($"otp {Mask(to)}", (_, _) => Task.FromResult<WaOutbound?>(new WaOutbound
        {
            Event = WaEvents.Otp, To = to, Params = { code }, AllowOptedOut = true,
        })));
    }

    public void Welcome(int userId) => Q($"welcome user {userId}", async (sp, ct) =>
    {
        var db = sp.GetRequiredService<AppDbContext>();
        var u = await db.Users.AsNoTracking().Where(x => x.Id == userId).Select(x => new { x.Name, x.Phone }).FirstOrDefaultAsync(ct);
        var to = IWhatsAppSender.NormalizeIndianMobile(u?.Phone);
        if (u == null || to == null) return null;
        return new WaOutbound { Event = WaEvents.Welcome, To = to, Name = u.Name, UserId = userId, Params = { First(u.Name) }, DedupeKey = $"welcome:{userId}" };
    });

    // ── Orders (IOrderEmails) ────────────────────────────────────────────────
    public void OrderPlaced(int orderId)
    {
        Q($"order-placed #{orderId}", async (sp, ct) =>
        {
            var o = await LoadOrder(sp, orderId, ct);
            // Online orders are confirmed by "payment received" once the payment succeeds.
            if (o == null || o.Method != PaymentMethod.CashOnDelivery) return null;
            return o.Message(WaEvents.OrderPlaced, $"order_placed:{orderId}", o.FirstName, o.Number, Money(o.Total), "Cash on Delivery");
        });
        Invoice(orderId, codOnly: true);
    }

    public void PaymentReceived(int orderId)
    {
        Q($"payment-received #{orderId}", async (sp, ct) =>
        {
            var o = await LoadOrder(sp, orderId, ct);
            return o?.Message(WaEvents.PaymentReceived, $"payment_received:{orderId}", o.FirstName, Money(o.Total), o.Number, o.PaymentRef ?? "—");
        });
        Invoice(orderId, codOnly: false);
    }

    public void PaymentFailed(int orderId) => Q($"payment-failed #{orderId}", async (sp, ct) =>
    {
        var o = await LoadOrder(sp, orderId, ct);
        return o?.Message(WaEvents.PaymentFailed, null, o.FirstName, Money(o.Total), o.Number);
    });

    public void PaidAfterCancel(int orderId) { /* rare; handled by the team personally */ }

    public void AutoCancelled(string orderNumber) => Q($"auto-cancelled {orderNumber}", async (sp, ct) =>
    {
        var db = sp.GetRequiredService<AppDbContext>();
        var id = await db.Orders.AsNoTracking().Where(o => o.OrderNumber == orderNumber).Select(o => o.Id).FirstOrDefaultAsync(ct);
        var o = id == 0 ? null : await LoadOrder(sp, id, ct);
        return o?.Message(WaEvents.Cancelled, $"order_cancelled:{id}", o.FirstName, o.Number, "The online payment was not completed in time");
    });

    public void StatusChanged(int orderId, OrderStatus status, string? note = null, CancelSource? cancelSource = null) =>
        Q($"order-status {status} #{orderId}", async (sp, ct) =>
        {
            var o = await LoadOrder(sp, orderId, ct);
            if (o == null) return null;
            switch (status)
            {
                case OrderStatus.Dispatched or OrderStatus.InTransit:
                    return o.Message(WaEvents.OrderShipped, $"order_shipped:{orderId}", o.FirstName, o.Number,
                        string.IsNullOrWhiteSpace(o.Courier) ? "Our delivery partner" : o.Courier!, string.IsNullOrWhiteSpace(o.Awb) ? "Will be shared soon" : o.Awb!);
                case OrderStatus.OutForDelivery:
                    return o.Message(WaEvents.OutForDelivery, $"order_out_for_delivery:{orderId}", o.FirstName, o.Number);
                case OrderStatus.Delivered:
                    return o.Message(WaEvents.Delivered, $"order_delivered:{orderId}", o.FirstName, o.Number);
                case OrderStatus.Cancelled:
                    var reason = !string.IsNullOrWhiteSpace(note) ? note! : !string.IsNullOrWhiteSpace(o.CancelReason) ? o.CancelReason! : cancelSource switch
                    {
                        CancelSource.Customer => "Cancelled at your request",
                        CancelSource.PaymentTimeout => "The online payment was not completed in time",
                        _ => "Cancelled by the store",
                    };
                    return o.Message(WaEvents.Cancelled, $"order_cancelled:{orderId}", o.FirstName, o.Number, reason);
                case OrderStatus.Pending:
                    return null;
                default:
                    var (label, text) = status switch
                    {
                        OrderStatus.Confirmed => ("Confirmed", "Your order is confirmed and will be packed soon."),
                        OrderStatus.Processing => ("Processing", "We are preparing your order."),
                        OrderStatus.Packed => ("Packed", "Your order is packed and will be handed to the courier soon."),
                        OrderStatus.ReturnRequested => ("Return requested", "We have received your return request."),
                        OrderStatus.Returned => ("Returned", "Your returned items have been received."),
                        OrderStatus.Refunded => ("Refunded", "Your refund has been processed."),
                        _ => (status.ToString(), "Thank you for your patience."),
                    };
                    return o.Message(WaEvents.OrderUpdate, $"order_update:{orderId}:{status}", o.FirstName, o.Number, label,
                        string.IsNullOrWhiteSpace(note) ? text : note!.Trim());
            }
        });

    public void Refunded(int orderId, decimal amount, bool partial, string? note = null) =>
        Q($"refund #{orderId}", async (sp, ct) =>
        {
            var o = await LoadOrder(sp, orderId, ct);
            return o?.Message(WaEvents.Refund, $"refund:{orderId}:{amount:0.##}", o.FirstName, Money(amount), o.Number);
        });

    public void ReturnUpdate(int returnId, ReturnEmailKind kind) => Q($"return-{kind} #{returnId}", async (sp, ct) =>
    {
        var db = sp.GetRequiredService<AppDbContext>();
        var r = await db.ReturnOrders.AsNoTracking().Where(x => x.Id == returnId && !x.IsDeleted).Select(x => new
        {
            x.ReturnNumber, x.OrderId, x.UserId, x.RejectionReason, x.GrandRefundAmount,
            OrderNumber = x.Order.OrderNumber, UserName = x.User.Name, UserPhone = x.User.Phone, AddrPhone = x.Order.Address != null ? x.Order.Address.Phone : null,
        }).FirstOrDefaultAsync(ct);
        var to = IWhatsAppSender.NormalizeIndianMobile(r?.AddrPhone) ?? IWhatsAppSender.NormalizeIndianMobile(r?.UserPhone);
        if (r == null || to == null) return null;
        var text = kind switch
        {
            ReturnEmailKind.Requested => "We have received your return request and will review it shortly.",
            ReturnEmailKind.Approved => "Your return has been approved. Our courier will pick it up soon.",
            ReturnEmailKind.Rejected => "Your return request could not be approved" + (string.IsNullOrWhiteSpace(r.RejectionReason) ? "." : $": {r.RejectionReason}"),
            ReturnEmailKind.PickedUp => "Your return parcel has been picked up.",
            ReturnEmailKind.Received => "We have received your returned items.",
            ReturnEmailKind.Refunded => $"Your refund of ₹{Money(r.GrandRefundAmount)} has been processed.",
            _ => "Your return has been updated.",
        };
        return new WaOutbound
        {
            Event = WaEvents.ReturnUpdate, To = to, Name = r.UserName, UserId = r.UserId, OrderId = r.OrderId,
            Params = { First(r.UserName), r.ReturnNumber, r.OrderNumber, text }, DedupeKey = $"return:{returnId}:{kind}",
        };
    });

    /// <summary>Invoice PDF as a document template, when the order has a (non-cancelled) invoice.</summary>
    private void Invoice(int orderId, bool codOnly) => Q($"invoice #{orderId}", async (sp, ct) =>
    {
        var o = await LoadOrder(sp, orderId, ct);
        if (o == null || (codOnly && o.Method != PaymentMethod.CashOnDelivery)) return null;
        var db = sp.GetRequiredService<AppDbContext>();
        var inv = await db.Invoices.AsNoTracking()
            .Where(i => i.OrderId == orderId && !i.IsDeleted && i.Status != InvoiceStatus.Cancelled)
            .Select(i => new { i.Id, i.InvoiceNumber }).FirstOrDefaultAsync(ct);
        if (inv == null) return null;
        var pdf = await sp.GetRequiredService<IInvoiceService>().GetPdfAsync(inv.Id);
        if (pdf == null) return null;
        return new WaOutbound
        {
            Event = WaEvents.Invoice, To = o.To, Name = o.Name, UserId = o.UserId, OrderId = orderId,
            Params = { o.FirstName, inv.InvoiceNumber, o.Number }, Document = pdf.Value.Pdf, DocumentName = pdf.Value.FileName,
            DedupeKey = $"invoice:{orderId}:{inv.InvoiceNumber}",
        };
    });

    private sealed record OrderInfo(int Id, string Number, string To, string Name, int UserId, decimal Total, PaymentMethod Method,
        string? PaymentRef, string? Courier, string? Awb, string? CancelReason)
    {
        public string FirstName => First(Name);
        public WaOutbound Message(string evt, string? dedupe, params string[] p) => new()
        {
            Event = evt, To = To, Name = Name, UserId = UserId, OrderId = Id, Params = p.ToList(), ButtonParam = Number, DedupeKey = dedupe,
        };
    }

    private static async Task<OrderInfo?> LoadOrder(IServiceProvider sp, int orderId, CancellationToken ct)
    {
        var db = sp.GetRequiredService<AppDbContext>();
        var o = await db.Orders.AsNoTracking().Where(x => x.Id == orderId).Select(x => new
        {
            x.Id, x.OrderNumber, x.UserId, x.GrandTotal, x.PaymentMethod, x.RazorpayPaymentId, x.Courier, x.AwbNumber, x.CancellationReason,
            UserName = x.User != null ? x.User.Name : null, UserPhone = x.User != null ? x.User.Phone : null,
            AddrName = x.Address != null ? x.Address.Name : null, AddrPhone = x.Address != null ? x.Address.Phone : null,
        }).FirstOrDefaultAsync(ct);
        if (o == null) return null;
        var to = IWhatsAppSender.NormalizeIndianMobile(o.AddrPhone) ?? IWhatsAppSender.NormalizeIndianMobile(o.UserPhone);
        if (to == null) return null;
        var payRef = await db.Payments.AsNoTracking()
            .Where(p => p.OrderId == orderId && !p.IsDeleted && p.RazorpayPaymentId != null)
            .OrderByDescending(p => p.CreatedAt).Select(p => p.RazorpayPaymentId).FirstOrDefaultAsync(ct);
        var name = !string.IsNullOrWhiteSpace(o.UserName) && o.UserName != "User" ? o.UserName! : o.AddrName ?? "there";
        return new OrderInfo(o.Id, o.OrderNumber, to, name, o.UserId, o.GrandTotal, o.PaymentMethod, payRef ?? o.RazorpayPaymentId,
            o.Courier, o.AwbNumber, o.CancellationReason);
    }

    private static string First(string? name)
    {
        var n = (name ?? "").Trim();
        if (n.Length == 0 || n == "User") return "there";
        return n.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
    }

    private static string Money(decimal v) => v.ToString(v % 1 == 0 ? "#,##0" : "#,##0.00", IN);
    private static string Mask(string to) => to.Length > 4 ? new string('•', to.Length - 4) + to[^4..] : to;
}

/// <summary>Order notifications go out by email AND WhatsApp: every existing IOrderEmails call reaches both.</summary>
public sealed class OrderNotificationsFanout : IOrderEmails
{
    private readonly IOrderEmails _email;
    private readonly IOrderEmails _whatsApp;
    private readonly ILogger<OrderNotificationsFanout> _log;

    public OrderNotificationsFanout(OrderEmails email, IWhatsAppNotifier whatsApp, ILogger<OrderNotificationsFanout> log)
    {
        _email = email; _whatsApp = whatsApp.Orders; _log = log;
    }

    private void Both(Action<IOrderEmails> a)
    {
        a(_email);
        try { a(_whatsApp); } catch (Exception ex) { _log.LogError(ex, "WhatsApp notification could not be queued"); }
    }

    public void OrderPlaced(int orderId) => Both(x => x.OrderPlaced(orderId));
    public void StatusChanged(int orderId, OrderStatus status, string? note = null, CancelSource? cancelSource = null) => Both(x => x.StatusChanged(orderId, status, note, cancelSource));
    public void PaymentReceived(int orderId) => Both(x => x.PaymentReceived(orderId));
    public void PaymentFailed(int orderId) => Both(x => x.PaymentFailed(orderId));
    public void PaidAfterCancel(int orderId) => Both(x => x.PaidAfterCancel(orderId));
    public void AutoCancelled(string orderNumber) => Both(x => x.AutoCancelled(orderNumber));
    public void Refunded(int orderId, decimal amount, bool partial, string? note = null) => Both(x => x.Refunded(orderId, amount, partial, note));
    public void ReturnUpdate(int returnId, ReturnEmailKind kind) => Both(x => x.ReturnUpdate(returnId, kind));
}
