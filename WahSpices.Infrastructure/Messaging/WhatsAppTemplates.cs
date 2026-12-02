using System.Text.RegularExpressions;

namespace WahSpices.Infrastructure.Messaging;

/// <summary>Events that send an automatic WhatsApp message.</summary>
public static class WaEvents
{
    public const string Otp = "otp";
    public const string Welcome = "welcome";
    public const string OrderPlaced = "order_placed";
    public const string PaymentReceived = "payment_received";
    public const string PaymentFailed = "payment_failed";
    public const string OrderUpdate = "order_update";
    public const string OrderShipped = "order_shipped";
    public const string OutForDelivery = "order_out_for_delivery";
    public const string Delivered = "order_delivered";
    public const string Cancelled = "order_cancelled";
    public const string Invoice = "invoice";
    public const string Refund = "refund_issued";
    public const string ReturnUpdate = "return_update";
    /// <summary>Marketing campaigns (Admin → Marketing → Campaigns) — not an automatic notification.</summary>
    public const string Campaign = "campaign";
}

public sealed record WaButtonDef(string Type, string Text, string? Url = null, string? UrlExample = null);

/// <summary>
/// One message template: how it is created on Meta (category, header, body with {{n}} variables, footer, buttons)
/// and the example values Meta needs for approval.
/// </summary>
public sealed record WaTemplateDef(
    string Event, string Name, string Category, string Label, string Description,
    string Body, string[] Examples, string? HeaderFormat = null, string? Footer = null, WaButtonDef[]? Buttons = null)
{
    public bool IsAuthentication => Category == "AUTHENTICATION";
    /// <summary>The template has a URL button with a {{1}} suffix (order number / code) that must be filled on send.</summary>
    public bool HasDynamicUrl => Buttons?.Any(b => b.Type == "URL" && b.Url != null && b.Url.Contains("{{1}}")) == true;
    public int ParamCount => IsAuthentication ? 1 : Regex.Matches(Body, @"\{\{\d+\}\}").Count;

    /// <summary>Body with the variables filled — what the customer sees (stored in the chat log).</summary>
    public string Render(IReadOnlyList<string> values)
    {
        if (IsAuthentication) return $"*{(values.Count > 0 ? values[0] : "******")}* is your verification code. For your security, do not share this code.";
        return Regex.Replace(Body, @"\{\{(\d+)\}\}", m =>
        {
            var i = int.Parse(m.Groups[1].Value) - 1;
            return i >= 0 && i < values.Count ? values[i] : m.Value;
        });
    }
}

public static class WaTemplateCatalog
{
    public const string Site = "https://www.wahspices.in";
    private const string Footer = "Wah Spices · Pehle bite mein — WAH!";
    private static readonly WaButtonDef Track = new("URL", "Track order", Site + "/track-order?order={{1}}", Site + "/track-order?order=WAH-10482");

    public static readonly IReadOnlyList<WaTemplateDef> All =
    [
        new(WaEvents.Otp, "wah_otp", "AUTHENTICATION", "OTP / verification code",
            "Login, sign-up and verification codes (copy-code button, expires in 5 minutes).",
            "{{1}} is your verification code.", ["482913"]),

        new(WaEvents.Welcome, "wah_welcome", "UTILITY", "Registration successful",
            "Sent once when a new customer account is created.",
            "Hi {{1}}, welcome to Wah Spices! 🎉\n\nYour account has been created successfully. You can now shop freshly ground masalas, track your orders and save your addresses.\n\nThank you for joining us.",
            ["Priya"], Footer: Footer, Buttons: [new("URL", "Shop now", Site + "/products")]),

        new(WaEvents.OrderPlaced, "wah_order_placed", "UTILITY", "Order placed (Cash on Delivery)",
            "Order confirmation for COD orders. Online orders get “Payment received” instead, after the payment succeeds.",
            "Hi {{1}}, thank you for shopping with Wah Spices! 🛍️\n\nYour order *{{2}}* has been placed successfully.\nAmount: ₹{{3}}\nPayment: {{4}}\n\nWe will send you an update as soon as it is shipped.",
            ["Priya", "WAH-10482", "365", "Cash on Delivery"], Footer: Footer, Buttons: [Track]),

        new(WaEvents.PaymentReceived, "wah_payment_received", "UTILITY", "Payment received — order confirmed",
            "Online payment succeeded; the order is confirmed.",
            "Hi {{1}}, we have received your payment of ₹{{2}} for order *{{3}}*. ✅\n\nPayment reference: {{4}}\nYour order is confirmed and is being prepared.",
            ["Priya", "365", "WAH-10482", "pay_PqR12345XyZ"], Footer: Footer, Buttons: [Track]),

        new(WaEvents.PaymentFailed, "wah_payment_failed", "UTILITY", "Payment failed",
            "Online payment did not go through — asks the customer to retry.",
            "Hi {{1}}, the payment of ₹{{2}} for your order *{{3}}* could not be completed.\n\nPlease try again from My Orders or choose Cash on Delivery. Your order will be held for a short time.",
            ["Priya", "365", "WAH-10482"], Footer: Footer, Buttons: [Track]),

        new(WaEvents.OrderUpdate, "wah_order_update", "UTILITY", "Order status update",
            "Confirmed, processing, packed, return and other status changes.",
            "Hi {{1}}, there is an update on your order *{{2}}*.\n\nStatus: *{{3}}*\nNote: {{4}}\n\nThank you for shopping with Wah Spices.",
            ["Priya", "WAH-10482", "Packed", "Your order is packed and will be handed to the courier soon."], Footer: Footer, Buttons: [Track]),

        new(WaEvents.OrderShipped, "wah_order_shipped", "UTILITY", "Order shipped (tracking)",
            "Shipped / in transit — with courier name and tracking number.",
            "Hi {{1}}, good news! 🚚 Your order *{{2}}* has been shipped.\n\nCourier: {{3}}\nTracking number: {{4}}\n\nTap the button below to track your parcel.",
            ["Priya", "WAH-10482", "Delhivery", "DLV2399118842"], Footer: Footer, Buttons: [Track]),

        new(WaEvents.OutForDelivery, "wah_order_out_for_delivery", "UTILITY", "Out for delivery",
            "The parcel is out for delivery today.",
            "Hi {{1}}, your order *{{2}}* is out for delivery today. 📦\n\nPlease keep your phone reachable so our delivery partner can contact you.",
            ["Priya", "WAH-10482"], Footer: Footer, Buttons: [Track]),

        // v2: purely transactional text — Meta filed the v1 "share your feedback" wording under MARKETING (≈7× the price).
        new(WaEvents.Delivered, "wah_order_delivered_v2", "UTILITY", "Delivered",
            "Order delivered — how to report a missing or damaged item.",
            "Hi {{1}}, your order *{{2}}* has been delivered. ✅\n\nIf any item is missing or damaged, reply to this message within 48 hours and we will sort it out.",
            ["Priya", "WAH-10482"], Footer: Footer, Buttons: [Track]),

        new(WaEvents.Cancelled, "wah_order_cancelled", "UTILITY", "Order cancelled",
            "Cancelled by the customer, the store or because the online payment was not completed.",
            "Hi {{1}}, your order *{{2}}* has been cancelled.\n\nReason: {{3}}\n\nIf you already paid online, the refund will be processed to your original payment method.",
            ["Priya", "WAH-10482", "Cancelled at your request"], Footer: Footer),

        new(WaEvents.Invoice, "wah_invoice", "UTILITY", "Invoice PDF",
            "Tax invoice PDF attached — sent with the order / payment confirmation when an invoice exists.",
            "Hi {{1}}, please find attached the tax invoice *{{2}}* for your order *{{3}}*.\n\nThank you for shopping with Wah Spices.",
            ["Priya", "INV-2026-00123", "WAH-10482"], HeaderFormat: "DOCUMENT", Footer: Footer),

        new(WaEvents.Refund, "wah_refund_issued", "UTILITY", "Refund issued",
            "A full or partial refund has been processed.",
            "Hi {{1}}, a refund of ₹{{2}} for your order *{{3}}* has been processed. 💰\n\nIt usually reaches your account within 5–7 working days.",
            ["Priya", "365", "WAH-10482"], Footer: Footer),

        new(WaEvents.ReturnUpdate, "wah_return_update", "UTILITY", "Return / replacement update",
            "Return requested, approved, rejected, picked up, received.",
            "Hi {{1}}, here is an update on your return request *{{2}}* for order {{3}}:\n\n*{{4}}*\n\nThank you for your patience.",
            ["Priya", "RET-1021", "WAH-10482", "Your return has been approved. Our courier will pick it up soon."], Footer: Footer),

        new(WaEvents.Campaign, CampaignTemplate, "MARKETING", "Campaign / offer",
            "Used by Marketing → Campaigns when “WhatsApp” is ticked: {{1}} = first name, {{2}} = campaign title, {{3}} = campaign text.",
            "Hi {{1}} 👋\n\n*{{2}}*\n\n{{3}}\n\nTap below to shop freshly ground masalas from Wah Spices.",
            ["Priya", "Diwali Sale — 20% off", "Use code DIWALI20 on all blended masalas till 5 November."],
            Footer: "Wah Spices · Reply STOP to unsubscribe", Buttons: [new("URL", "Shop now", Site + "/products")]),
    ];

    /// <summary>Default template for campaigns when WhatsApp:TemplateName is not set (body: name, title, text).</summary>
    public const string CampaignTemplate = "wah_offer";
    public static readonly string[] CampaignParams = ["name", "title", "body"];

    public static WaTemplateDef? ForEvent(string evt) => All.FirstOrDefault(t => t.Event == evt);

    /// <summary>Body of a POST /{waba}/message_templates request for this template.</summary>
    public static object CreatePayload(WaTemplateDef t, string language, string? documentHandle)
    {
        var components = new List<object>();
        if (t.IsAuthentication)
        {
            components.Add(new { type = "BODY", add_security_recommendation = true });
            components.Add(new { type = "FOOTER", code_expiration_minutes = 5 });
            components.Add(new { type = "BUTTONS", buttons = new object[] { new { type = "OTP", otp_type = "COPY_CODE", text = "Copy code" } } });
            return new { name = t.Name, language, category = t.Category, components };
        }
        if (t.HeaderFormat == "DOCUMENT")
            components.Add(new { type = "HEADER", format = "DOCUMENT", example = new { header_handle = new[] { documentHandle ?? "" } } });
        components.Add(new { type = "BODY", text = t.Body, example = new { body_text = new[] { t.Examples } } });
        if (t.Footer != null) components.Add(new { type = "FOOTER", text = t.Footer });
        if (t.Buttons is { Length: > 0 })
            components.Add(new
            {
                type = "BUTTONS",
                buttons = t.Buttons.Select(b => b.Url != null && b.Url.Contains("{{1}}")
                    ? (object)new { type = "URL", text = b.Text, url = b.Url, example = new[] { b.UrlExample } }
                    : new { type = "URL", text = b.Text, url = b.Url }).ToArray(),
            });
        return new { name = t.Name, language, category = t.Category, components };
    }
}
