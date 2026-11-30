using WahSpices.Domain.Common;

namespace WahSpices.Domain.Entities;

// ═══════════════════════════════════════════════════════════════════════════════
//  WhatsApp Business (Meta Cloud API): one conversation per customer number, every
//  message in / out (chat inbox + notification log), and per-event notification
//  settings (on/off + which approved template to use).
// ═══════════════════════════════════════════════════════════════════════════════

public static class WaDirections
{
    public const string In = "in";
    public const string Out = "out";
}

public static class WaStatuses
{
    /// <summary>Queued on our side, not handed to Meta yet.</summary>
    public const string Queued = "queued";
    public const string Sent = "sent";
    public const string Delivered = "delivered";
    public const string Read = "read";
    public const string Failed = "failed";
    /// <summary>Inbound message from the customer.</summary>
    public const string Received = "received";
    /// <summary>Not sent on purpose (opted out, no phone, event off …).</summary>
    public const string Skipped = "skipped";

    public static int Rank(string? s) => s switch
    {
        Queued => 0, Sent => 1, Delivered => 2, Read => 3, _ => -1,
    };
}

/// <summary>A customer's WhatsApp number = one chat thread.</summary>
public class WaContact : BaseEntity
{
    /// <summary>International digits without "+", e.g. 919876543210 (the WhatsApp ID).</summary>
    public string WaId { get; set; } = "";
    /// <summary>Name from the customer's WhatsApp profile (inbound) or from our records.</summary>
    public string? ProfileName { get; set; }
    public int? UserId { get; set; }
    public User? User { get; set; }

    /// <summary>Last message from the customer — free-form replies are allowed for 24 h after this.</summary>
    public DateTime? LastInboundAt { get; set; }
    public DateTime? LastMessageAt { get; set; }
    public string? LastMessagePreview { get; set; }
    public string? LastDirection { get; set; }
    public int UnreadCount { get; set; }
    public bool IsArchived { get; set; }
    /// <summary>Customer sent STOP — no notifications / marketing (OTP still allowed, they asked for it).</summary>
    public bool OptedOut { get; set; }
    public DateTime? OptedOutAt { get; set; }
    /// <summary>Free-text note for the team (shown in the chat side panel).</summary>
    public string? Note { get; set; }

    public ICollection<WaMessage> Messages { get; set; } = new List<WaMessage>();
}

public class WaMessage : BaseEntity
{
    public int ContactId { get; set; }
    public WaContact Contact { get; set; } = null!;

    public string Direction { get; set; } = WaDirections.Out;
    /// <summary>Meta message id (wamid.…) — null until Meta accepted it.</summary>
    public string? WaMessageId { get; set; }
    /// <summary>text, template, image, document, audio, video, sticker, location, contacts, interactive, button, reaction, unsupported …</summary>
    public string Type { get; set; } = "text";
    /// <summary>Text / caption / rendered template preview / description of the payload.</summary>
    public string? Body { get; set; }

    public string? MediaId { get; set; }
    public string? MediaMime { get; set; }
    public string? MediaFileName { get; set; }
    /// <summary>Local cached copy (App_Data/whatsapp-media) once downloaded / uploaded.</summary>
    public string? MediaPath { get; set; }

    public string? TemplateName { get; set; }
    /// <summary>Notification event (otp, order_placed, payment_received …); null for chat messages.</summary>
    public string? Event { get; set; }
    public int? OrderId { get; set; }

    public string Status { get; set; } = WaStatuses.Queued;
    public string? Error { get; set; }
    public DateTime? SentAt { get; set; }
    public DateTime? DeliveredAt { get; set; }
    public DateTime? ReadAt { get; set; }
    public DateTime? FailedAt { get; set; }

    /// <summary>wamid this message replies to (customer's quoted reply or our reply).</summary>
    public string? ReplyToWaMessageId { get; set; }
    /// <summary>Emoji reaction put on this message (by the customer or by us).</summary>
    public string? Reaction { get; set; }
    /// <summary>Admin name, "system" for automatic notifications, or null for inbound.</summary>
    public string? SentBy { get; set; }
    /// <summary>Raw JSON for unusual inbound types (location, contacts, interactive replies) — clipped.</summary>
    public string? Payload { get; set; }
}

/// <summary>One row per notification event: on/off and which approved template to send.</summary>
public class WaNotificationSetting : BaseEntity
{
    public string Event { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string TemplateName { get; set; } = "";
    public string Language { get; set; } = "en";
}

/// <summary>Auto-reply settings (single row, Id = 1): the whole config as JSON so it can grow without migrations.</summary>
public class WaAutoReplySetting : BaseEntity
{
    public string ConfigJson { get; set; } = "{}";
}
