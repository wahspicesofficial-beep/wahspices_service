using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using WahSpices.Domain.Entities;
using WahSpices.Infrastructure.Data;

namespace WahSpices.Infrastructure.Messaging;

/// <summary>Local copies of WhatsApp media (inbound photos / PDFs / voice notes, outbound attachments) under App_Data.</summary>
public sealed class WaMediaStore
{
    private const string Prefix = "whatsapp-media";
    private readonly string _root;

    public WaMediaStore(string appDataRoot)
    {
        _root = Path.GetFullPath(appDataRoot);
        Directory.CreateDirectory(Path.Combine(_root, Prefix));
    }

    public async Task<string> SaveAsync(byte[] data, string mime, CancellationToken ct = default)
    {
        var month = DateTime.UtcNow.ToString("yyyy-MM");
        Directory.CreateDirectory(Path.Combine(_root, Prefix, month));
        var rel = Path.Combine(Prefix, month, Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant() + Ext(mime));
        await File.WriteAllBytesAsync(Path.Combine(_root, rel), data, ct);
        return rel.Replace('\\', '/');
    }

    /// <summary>Full path of a stored file, or null if the path is not one of ours / the file is gone.</summary>
    public string? Resolve(string? rel)
    {
        if (string.IsNullOrWhiteSpace(rel) || !rel.StartsWith(Prefix + "/", StringComparison.Ordinal) || rel.Contains("..")) return null;
        var full = Path.GetFullPath(Path.Combine(_root, rel));
        return full.StartsWith(_root, StringComparison.Ordinal) && File.Exists(full) ? full : null;
    }

    public static string Ext(string mime) => mime.Split(';')[0].Trim().ToLowerInvariant() switch
    {
        "image/jpeg" => ".jpg", "image/png" => ".png", "image/webp" => ".webp", "image/gif" => ".gif",
        "application/pdf" => ".pdf", "audio/ogg" => ".ogg", "audio/mpeg" => ".mp3", "audio/mp4" => ".m4a", "audio/aac" => ".aac", "audio/amr" => ".amr",
        "video/mp4" => ".mp4", "video/3gpp" => ".3gp", "text/plain" => ".txt",
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => ".xlsx", "application/vnd.ms-excel" => ".xls",
        "application/msword" => ".doc", "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => ".docx",
        _ => ".bin",
    };
}

/// <summary>
/// Everything that writes WhatsApp messages: automatic notifications (from the queue), chat replies from the admin
/// inbox, and webhook processing (customer messages in, delivery / read receipts). Every message is logged in WaMessages.
/// </summary>
public sealed class WhatsAppMessenger
{
    /// <summary>Free-form (non-template) messages are allowed only this long after the customer's last message.</summary>
    public static readonly TimeSpan ServiceWindow = TimeSpan.FromHours(24);

    private readonly AppDbContext _db;
    private readonly IWhatsAppCloudApi _api;
    private readonly WaMediaStore _media;
    private readonly ILogger<WhatsAppMessenger> _log;

    public WhatsAppMessenger(AppDbContext db, IWhatsAppCloudApi api, WaMediaStore media, ILogger<WhatsAppMessenger> log)
    {
        _db = db; _api = api; _media = media; _log = log;
    }

    public IWhatsAppCloudApi Api => _api;

    public static bool WindowOpen(WaContact c) => c.LastInboundAt.HasValue && DateTime.UtcNow - c.LastInboundAt.Value < ServiceWindow;

    public async Task<WaContact> EnsureContactAsync(string waId, string? name = null, int? userId = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim() == "User" || name.Trim() == "there") name = null;
        var c = await _db.WaContacts.FirstOrDefaultAsync(x => x.WaId == waId, ct);
        if (c == null)
        {
            userId ??= await FindUserAsync(waId, ct);
            c = new WaContact { WaId = waId, ProfileName = Clip(name, 150), UserId = userId };
            _db.WaContacts.Add(c);
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException)
            {
                // two messages for a new number at the same moment — the other insert won
                _db.Entry(c).State = EntityState.Detached;
                c = await _db.WaContacts.FirstAsync(x => x.WaId == waId, ct);
            }
        }
        else
        {
            if ((string.IsNullOrWhiteSpace(c.ProfileName) || c.ProfileName == "User") && name != null) c.ProfileName = Clip(name, 150);
            if (c.UserId == null) c.UserId = userId ?? await FindUserAsync(waId, ct);
        }
        return c;
    }

    private async Task<int?> FindUserAsync(string waId, CancellationToken ct)
    {
        var ten = waId.Length >= 10 ? waId[^10..] : waId;
        var id = await _db.Users.AsNoTracking().Where(u => u.Phone != null && u.Phone.EndsWith(ten)).OrderByDescending(u => u.LastLoginAt).Select(u => (int?)u.Id).FirstOrDefaultAsync(ct);
        return id;
    }

    public async Task<WaNotificationSetting> SettingAsync(string evt, CancellationToken ct = default)
    {
        var s = await _db.WaNotificationSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Event == evt && !x.IsDeleted, ct);
        if (s != null) return s;
        var def = WaTemplateCatalog.ForEvent(evt);
        return new WaNotificationSetting { Event = evt, Enabled = def != null, TemplateName = def?.Name ?? "", Language = "en" };
    }

    // ── Automatic notifications ──────────────────────────────────────────────
    /// <summary>Sends one queued notification. Returns null when there is nothing to retry (sent, skipped, permanent failure).</summary>
    public async Task<WaApiResult?> SendNotificationAsync(WaJob job, CancellationToken ct)
    {
        var o = job.Composed!;
        var def = WaTemplateCatalog.ForEvent(o.Event);
        var setting = await SettingAsync(o.Event, ct);
        if (def == null || !setting.Enabled || string.IsNullOrWhiteSpace(setting.TemplateName)) return null;

        WaMessage? msg = job.MessageId.HasValue ? await _db.WaMessages.Include(m => m.Contact).FirstOrDefaultAsync(m => m.Id == job.MessageId, ct) : null;
        if (msg == null)
        {
            if (o.DedupeKey != null && await _db.WaMessages.AnyAsync(m => m.Payload == "key:" + o.DedupeKey && m.Status != WaStatuses.Failed && m.Status != WaStatuses.Skipped, ct))
                return null;
            var contact = await EnsureContactAsync(o.To, o.Name, o.UserId, ct);
            msg = new WaMessage
            {
                Contact = contact, Direction = WaDirections.Out, Type = "template", TemplateName = setting.TemplateName, Event = o.Event,
                OrderId = o.OrderId, Body = Clip(def.Render(o.Event == WaEvents.Otp ? new[] { "••••••" } : o.Params), 4096),
                SentBy = "system", Status = WaStatuses.Queued, Payload = o.DedupeKey == null ? null : "key:" + o.DedupeKey,
            };
            if (contact.OptedOut && !o.AllowOptedOut)
            {
                msg.Status = WaStatuses.Skipped;
                msg.Error = "Customer opted out (sent STOP)";
                _db.WaMessages.Add(msg);
                await _db.SaveChangesAsync(ct);
                return null;
            }
            if (o.Document != null)
            {
                msg.Type = "document";
                msg.MediaMime = "application/pdf";
                msg.MediaFileName = o.DocumentName;
                msg.MediaPath = await _media.SaveAsync(o.Document, "application/pdf", ct);
            }
            _db.WaMessages.Add(msg);
            await _db.SaveChangesAsync(ct);
            job.MessageId = msg.Id;
        }

        var components = new List<object>();
        if (o.Document != null)
        {
            if (msg.MediaId == null)
            {
                var up = await _api.UploadMediaAsync(o.Document, "application/pdf", o.DocumentName ?? "invoice.pdf", ct);
                if (!up.Ok) return await Fail(msg, up, ct);
                msg.MediaId = up.Id;
            }
            components.Add(new { type = "header", parameters = new object[] { new { type = "document", document = new { id = msg.MediaId, filename = o.DocumentName } } } });
        }
        if (def.IsAuthentication)
        {
            var code = o.Params.FirstOrDefault() ?? "";
            components.Add(new { type = "body", parameters = new object[] { new { type = "text", text = code } } });
            components.Add(new { type = "button", sub_type = "url", index = "0", parameters = new object[] { new { type = "text", text = code } } });
        }
        else
        {
            if (o.Params.Count > 0)
                components.Add(new { type = "body", parameters = o.Params.Select(p => (object)new { type = "text", text = Param(p) }).ToArray() });
            if (def.HasDynamicUrl && !string.IsNullOrWhiteSpace(o.ButtonParam))
                components.Add(new { type = "button", sub_type = "url", index = "0", parameters = new object[] { new { type = "text", text = o.ButtonParam } } });
        }

        var res = await _api.SendTemplateAsync(o.To, setting.TemplateName, setting.Language, components, ct);
        if (!res.Ok) return await Fail(msg, res, ct);
        await Sent(msg, res, ct);
        return null;
    }

    private async Task<WaApiResult?> Fail(WaMessage msg, WaApiResult res, CancellationToken ct)
    {
        msg.Error = res.Error;
        // transient errors are retried by the dispatcher; the row stays "queued" until the last attempt
        if (res.Outcome != SendOutcomeKind.Transient)
        {
            msg.Status = WaStatuses.Failed;
            msg.FailedAt = DateTime.UtcNow;
        }
        await _db.SaveChangesAsync(ct);
        return res.Outcome == SendOutcomeKind.Transient ? res : null;
    }

    public async Task MarkFailedAsync(int messageId, string? error, CancellationToken ct)
    {
        var m = await _db.WaMessages.FirstOrDefaultAsync(x => x.Id == messageId, ct);
        if (m == null || m.Status != WaStatuses.Queued) return;
        m.Status = WaStatuses.Failed; m.FailedAt = DateTime.UtcNow; m.Error = Clip(error, 1000);
        await _db.SaveChangesAsync(ct);
    }

    private async Task Sent(WaMessage msg, WaApiResult res, CancellationToken ct)
    {
        msg.WaMessageId = res.MessageId;
        msg.Status = WaStatuses.Sent;
        msg.SentAt = DateTime.UtcNow;
        msg.Error = null;
        var c = msg.Contact ?? await _db.WaContacts.FirstAsync(x => x.Id == msg.ContactId, ct);
        Touch(c, msg);
        await _db.SaveChangesAsync(ct);
    }

    private static void Touch(WaContact c, WaMessage m)
    {
        c.LastMessageAt = DateTime.UtcNow;
        c.LastDirection = m.Direction;
        c.LastMessagePreview = Clip(Preview(m), 200);
        c.UpdatedAt = DateTime.UtcNow;
    }

    public static string Preview(WaMessage m) => m.Type switch
    {
        "text" or "template" or "button" or "interactive" => m.Body ?? "",
        "image" => "📷 " + (string.IsNullOrWhiteSpace(m.Body) ? "Photo" : m.Body),
        "document" => "📄 " + (m.MediaFileName ?? m.Body ?? "Document"),
        "audio" => "🎤 Voice message",
        "video" => "🎬 " + (string.IsNullOrWhiteSpace(m.Body) ? "Video" : m.Body),
        "sticker" => "Sticker",
        "location" => "📍 " + (m.Body ?? "Location"),
        "contacts" => "👤 " + (m.Body ?? "Contact"),
        "reaction" => m.Body ?? "Reaction",
        _ => m.Body ?? m.Type,
    };

    // ── Chat (admin inbox) ───────────────────────────────────────────────────
    public async Task<(WaMessage? Msg, string? Error)> SendChatTextAsync(WaContact c, string text, string admin, string? replyTo, CancellationToken ct)
    {
        if (!WindowOpen(c)) return (null, "The 24-hour chat window is closed. Send an approved template to restart the conversation.");
        var msg = NewOut(c, "text", text, admin, replyTo);
        var res = await _api.SendTextAsync(c.WaId, text, true, replyTo, ct);
        return await Finish(msg, res, ct);
    }

    public async Task<(WaMessage? Msg, string? Error)> SendChatMediaAsync(WaContact c, byte[] data, string mime, string fileName, string? caption, string admin, CancellationToken ct)
    {
        if (!WindowOpen(c)) return (null, "The 24-hour chat window is closed. Send an approved template to restart the conversation.");
        var type = mime.StartsWith("image/") ? "image" : mime.StartsWith("video/") ? "video" : mime.StartsWith("audio/") ? "audio" : "document";
        var msg = NewOut(c, type, caption, admin, null);
        msg.MediaMime = mime; msg.MediaFileName = Clip(fileName, 255);
        msg.MediaPath = await _media.SaveAsync(data, mime, ct);
        var up = await _api.UploadMediaAsync(data, mime, fileName, ct);
        if (!up.Ok) return await Finish(msg, up, ct);
        msg.MediaId = up.Id;
        var res = await _api.SendMediaAsync(c.WaId, type, up.Id, null, caption, fileName, null, ct);
        return await Finish(msg, res, ct);
    }

    public async Task<(WaMessage? Msg, string? Error)> SendChatTemplateAsync(WaContact c, string name, string language, IReadOnlyList<string> bodyParams,
        string? buttonParam, string preview, string admin, CancellationToken ct)
    {
        var msg = NewOut(c, "template", preview, admin, null);
        msg.TemplateName = Clip(name, 512);
        var components = new List<object>();
        if (bodyParams.Count > 0) components.Add(new { type = "body", parameters = bodyParams.Select(p => (object)new { type = "text", text = Param(p) }).ToArray() });
        if (!string.IsNullOrWhiteSpace(buttonParam))
            components.Add(new { type = "button", sub_type = "url", index = "0", parameters = new object[] { new { type = "text", text = buttonParam } } });
        var res = await _api.SendTemplateAsync(c.WaId, name, language, components, ct);
        return await Finish(msg, res, ct);
    }

    public async Task<(WaMessage? Msg, string? Error)> SendChatInteractiveAsync(WaContact c, string kind, string body, IReadOnlyList<string> options, string? url, string admin, CancellationToken ct)
    {
        if (!WindowOpen(c)) return (null, "The 24-hour chat window is closed. Send an approved template to restart the conversation.");
        var preview = kind == "cta" ? $"{body}\n🔗 {options.FirstOrDefault()} → {url}" : body + "\n" + string.Join("\n", options.Select(o => "▫️ " + o));
        var msg = NewOut(c, "interactive", preview, admin, null);
        WaApiResult res = kind switch
        {
            "cta" => await _api.SendCtaUrlAsync(c.WaId, body, options.FirstOrDefault() ?? "Open", url ?? WaTemplateCatalog.Site, null, null, ct),
            "list" => await _api.SendListAsync(c.WaId, body, "Choose", new[] { ("Options", options.Select((o, i) => ($"opt_{i + 1}", o, (string?)null))) }, null, null, ct),
            _ => await _api.SendButtonsAsync(c.WaId, body, options.Select((o, i) => ($"btn_{i + 1}", o)), null, null, ct),
        };
        return await Finish(msg, res, ct);
    }

    public async Task<(WaMessage? Msg, string? Error)> SendChatLocationAsync(WaContact c, double lat, double lng, string? name, string? address, string admin, CancellationToken ct)
    {
        if (!WindowOpen(c)) return (null, "The 24-hour chat window is closed. Send an approved template to restart the conversation.");
        var msg = NewOut(c, "location", string.Join(" · ", new[] { name, address }.Where(x => !string.IsNullOrWhiteSpace(x))) is { Length: > 0 } t ? t : $"{lat}, {lng}", admin, null);
        msg.Payload = JsonSerializer.Serialize(new { latitude = lat, longitude = lng, name, address });
        var res = await _api.SendLocationAsync(c.WaId, lat, lng, name, address, ct);
        return await Finish(msg, res, ct);
    }

    public async Task<string?> ReactAsync(WaContact c, WaMessage target, string emoji, CancellationToken ct)
    {
        if (target.WaMessageId == null) return "This message has no WhatsApp id yet.";
        if (!WindowOpen(c)) return "The 24-hour chat window is closed.";
        var res = await _api.SendReactionAsync(c.WaId, target.WaMessageId, emoji, ct);
        if (!res.Ok) return res.Error;
        target.Reaction = string.IsNullOrEmpty(emoji) ? null : emoji;
        await _db.SaveChangesAsync(ct);
        return null;
    }

    /// <summary>Clears the unread badge and sends blue ticks for the latest customer message.</summary>
    public async Task MarkReadAsync(WaContact c, CancellationToken ct)
    {
        var last = await _db.WaMessages.Where(m => m.ContactId == c.Id && m.Direction == WaDirections.In && m.WaMessageId != null)
            .OrderByDescending(m => m.CreatedAt).FirstOrDefaultAsync(ct);
        c.UnreadCount = 0;
        await _db.SaveChangesAsync(ct);
        if (last != null && last.ReadAt == null && _api.IsConfigured)
        {
            var res = await _api.MarkReadAsync(last.WaMessageId!, false, ct);
            if (res.Ok) { last.ReadAt = DateTime.UtcNow; await _db.SaveChangesAsync(ct); }
        }
    }

    private WaMessage NewOut(WaContact c, string type, string? body, string admin, string? replyTo)
    {
        var m = new WaMessage
        {
            ContactId = c.Id, Contact = c, Direction = WaDirections.Out, Type = type, Body = Clip(body, 4096), SentBy = Clip(admin, 100),
            Status = WaStatuses.Queued, ReplyToWaMessageId = replyTo,
        };
        _db.WaMessages.Add(m);
        return m;
    }

    private async Task<(WaMessage? Msg, string? Error)> Finish(WaMessage msg, WaApiResult res, CancellationToken ct)
    {
        if (res.Ok) { await Sent(msg, res, ct); return (msg, null); }
        msg.Status = WaStatuses.Failed; msg.FailedAt = DateTime.UtcNow; msg.Error = res.Error;
        Touch(msg.Contact, msg);
        await _db.SaveChangesAsync(ct);
        return (msg, res.Error);
    }

    // ── Webhook ──────────────────────────────────────────────────────────────
    /// <summary>Processes one webhook body (entry[].changes[].value). Returns the number of messages + statuses applied.</summary>
    public async Task<int> ProcessWebhookAsync(JsonNode root, CancellationToken ct)
    {
        var applied = 0;
        foreach (var entry in root["entry"]?.AsArray() ?? new JsonArray())
        foreach (var change in entry?["changes"]?.AsArray() ?? new JsonArray())
        {
            var field = change?["field"]?.GetValue<string>();
            var value = change?["value"];
            if (value == null) continue;
            if (field == "message_template_status_update")
            {
                _log.LogInformation("WhatsApp template {Name} is now {Status} {Reason}", value["message_template_name"]?.ToString(), value["event"]?.ToString(), value["reason"]?.ToString());
                applied++;
                continue;
            }
            if (field != "messages") continue;

            var names = new Dictionary<string, string>();
            foreach (var ctc in value["contacts"]?.AsArray() ?? new JsonArray())
            {
                var id = ctc?["wa_id"]?.GetValue<string>();
                var nm = ctc?["profile"]?["name"]?.GetValue<string>();
                if (id != null && nm != null) names[id] = nm;
            }
            foreach (var m in value["messages"]?.AsArray() ?? new JsonArray())
                if (m != null && await InboundAsync(m, names, ct)) applied++;
            foreach (var s in value["statuses"]?.AsArray() ?? new JsonArray())
                if (s != null && await StatusAsync(s, ct)) applied++;
        }
        return applied;
    }

    private async Task<bool> InboundAsync(JsonNode m, Dictionary<string, string> names, CancellationToken ct)
    {
        var from = m["from"]?.GetValue<string>();
        var wamid = m["id"]?.GetValue<string>();
        var type = m["type"]?.GetValue<string>() ?? "unsupported";
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(wamid)) return false;
        if (await _db.WaMessages.AnyAsync(x => x.WaMessageId == wamid, ct)) return false;   // Meta retries webhooks

        var contact = await EnsureContactAsync(from, names.GetValueOrDefault(from), null, ct);
        var at = long.TryParse(m["timestamp"]?.GetValue<string>(), out var ts) ? DateTimeOffset.FromUnixTimeSeconds(ts).UtcDateTime : DateTime.UtcNow;

        if (type == "reaction")
        {
            var target = m["reaction"]?["message_id"]?.GetValue<string>();
            var emoji = m["reaction"]?["emoji"]?.GetValue<string>();
            var t = target == null ? null : await _db.WaMessages.FirstOrDefaultAsync(x => x.WaMessageId == target, ct);
            if (t != null) { t.Reaction = string.IsNullOrEmpty(emoji) ? null : emoji; await _db.SaveChangesAsync(ct); return true; }
        }

        var msg = new WaMessage
        {
            Contact = contact, Direction = WaDirections.In, WaMessageId = wamid, Type = type, Status = WaStatuses.Received,
            CreatedAt = at, ReplyToWaMessageId = m["context"]?["id"]?.GetValue<string>(),
        };
        switch (type)
        {
            case "text": msg.Body = m["text"]?["body"]?.GetValue<string>(); break;
            case "image" or "video" or "audio" or "document" or "sticker":
                var media = m[type];
                msg.MediaId = media?["id"]?.GetValue<string>();
                msg.MediaMime = media?["mime_type"]?.GetValue<string>();
                msg.MediaFileName = media?["filename"]?.GetValue<string>();
                msg.Body = media?["caption"]?.GetValue<string>();
                break;
            case "location":
                var loc = m["location"];
                msg.Body = string.Join(" · ", new[] { loc?["name"]?.ToString(), loc?["address"]?.ToString() }.Where(x => !string.IsNullOrWhiteSpace(x)));
                if (string.IsNullOrWhiteSpace(msg.Body)) msg.Body = $"{loc?["latitude"]}, {loc?["longitude"]}";
                msg.Payload = Clip(loc?.ToJsonString(), 4000);
                break;
            case "contacts":
                var first = m["contacts"]?[0];
                msg.Body = $"{first?["name"]?["formatted_name"]} {first?["phones"]?[0]?["phone"]}".Trim();
                msg.Payload = Clip(m["contacts"]?.ToJsonString(), 4000);
                break;
            case "button":
                msg.Body = m["button"]?["text"]?.GetValue<string>();
                break;
            case "interactive":
                var it = m["interactive"];
                msg.Body = it?["button_reply"]?["title"]?.ToString() ?? it?["list_reply"]?["title"]?.ToString() ?? it?["nfm_reply"]?["body"]?.ToString() ?? "Interactive reply";
                msg.Payload = Clip(it?.ToJsonString(), 4000);
                break;
            case "order":
                msg.Body = "🛒 Catalog order";
                msg.Payload = Clip(m["order"]?.ToJsonString(), 4000);
                break;
            default:
                msg.Body = m["errors"]?[0]?["title"]?.ToString() ?? "Unsupported message type";
                msg.Type = "unsupported";
                break;
        }
        msg.Body = Clip(msg.Body, 4096);
        _db.WaMessages.Add(msg);

        contact.LastInboundAt = at;
        contact.UnreadCount += 1;
        contact.IsArchived = false;
        Touch(contact, msg);

        // STOP / START keywords (opt-out of notifications and marketing)
        var word = (msg.Body ?? "").Trim().ToUpperInvariant();
        string? autoReply = null;
        if (type == "text" && word is "STOP" or "UNSUBSCRIBE" or "STOP ALL")
        {
            contact.OptedOut = true; contact.OptedOutAt = DateTime.UtcNow;
            autoReply = "You will no longer receive updates from Wah Spices on WhatsApp. Reply START to turn them back on.";
        }
        else if (type == "text" && word is "START" or "SUBSCRIBE" && contact.OptedOut)
        {
            contact.OptedOut = false; contact.OptedOutAt = null;
            autoReply = "Welcome back! You will receive order updates from Wah Spices on WhatsApp again.";
        }
        await _db.SaveChangesAsync(ct);

        if (msg.MediaId != null) await CacheMediaAsync(msg, ct);
        if (autoReply != null && _api.IsConfigured) await SendChatTextAsync(contact, autoReply, "system", null, ct);
        else if (_api.IsConfigured && type != "reaction")
        {
            try { await AutoReplyAsync(contact, msg, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogError(ex, "WhatsApp auto-reply failed for {WaId}", contact.WaId); }
        }
        return true;
    }

    // ── Auto-reply (Admin → WhatsApp → Auto-reply; rules in WhatsAppAutoReply.cs) ──
    private async Task AutoReplyAsync(WaContact contact, WaMessage inbound, CancellationToken ct)
    {
        var cfg = await WaAutoReply.LoadAsync(_db, ct);
        if (!cfg.Enabled || contact.OptedOut) return;
        var now = DateTime.UtcNow;
        var mine = _db.WaMessages.AsNoTracking().Where(m => m.ContactId == contact.Id && !m.IsDeleted);

        // A team member is talking to this customer — stay quiet.
        if (cfg.PauseAfterAgentMinutes > 0)
        {
            var since = now.AddMinutes(-cfg.PauseAfterAgentMinutes);
            if (await mine.AnyAsync(m => m.Direction == WaDirections.Out && m.Event == null && m.CreatedAt >= since && m.Status != WaStatuses.Failed
                    && m.SentBy != null && m.SentBy != "system" && m.SentBy != WaAutoReply.SentBy, ct)) return;
        }

        // 1. Tap on one of our quick-reply buttons.
        if (inbound.Type == "interactive" && cfg.Welcome.ButtonMode == "reply")
        {
            string? id = null;
            try { id = inbound.Payload == null ? null : JsonNode.Parse(inbound.Payload)?["button_reply"]?["id"]?.GetValue<string>(); } catch (JsonException) { }
            if (id != null && id.StartsWith(WaAutoReply.ButtonPrefix) && int.TryParse(id[WaAutoReply.ButtonPrefix.Length..], out var n)
                && n >= 1 && n <= cfg.Welcome.Buttons.Count)
            {
                await AutoTextAsync(contact, WaAutoReply.Fill(cfg.Welcome.Buttons[n - 1].Reply, contact), "auto:button", ct);
                return;
            }
        }

        // 2. Keyword rule.
        if (inbound.Type is "text" or "button" or "interactive")
        {
            var rule = WaAutoReply.MatchKeyword(cfg, inbound.Body);
            if (rule != null) { await AutoTextAsync(contact, WaAutoReply.Fill(rule.Reply, contact), "auto:keyword", ct); return; }
        }

        // 3. Outside office hours → away message (at most once per gap).
        if (!WaAutoReply.IsOpen(cfg.OfficeHours, now))
        {
            var awaySince = now.AddHours(-cfg.OfficeHours.GapHours);
            if (!await mine.AnyAsync(m => m.Payload == "auto:away" && m.CreatedAt >= awaySince && m.Status != WaStatuses.Failed, ct))
                await AutoTextAsync(contact, WaAutoReply.Fill(cfg.OfficeHours.AwayText, contact), "auto:away", ct);
            return;
        }

        // 4. Welcome message.
        var w = cfg.Welcome;
        if (!w.Enabled || w.Text.Length == 0) return;
        if (w.Trigger == "first")
        {
            if (await mine.AnyAsync(m => m.Payload == "auto:welcome" && m.Status != WaStatuses.Failed, ct)) return;
        }
        else
        {
            var gapSince = now.AddHours(-w.GapHours);
            var talkedRecently = await mine.AnyAsync(m => m.Direction == WaDirections.In && m.Id != inbound.Id && m.CreatedAt >= gapSince, ct);
            var welcomedRecently = await mine.AnyAsync(m => m.Payload == "auto:welcome" && m.CreatedAt >= gapSince && m.Status != WaStatuses.Failed, ct);
            if (talkedRecently || welcomedRecently) return;
        }
        var body = WaAutoReply.Fill(w.Text, contact);
        if (w.ButtonMode == "reply" && w.Buttons.Count > 0)
        {
            var msg = NewOut(contact, "interactive", body + "\n" + string.Join("\n", w.Buttons.Select(b => "▫️ " + b.Title)), WaAutoReply.SentBy, null);
            msg.Payload = "auto:welcome";
            await Finish(msg, await _api.SendButtonsAsync(contact.WaId, body, w.Buttons.Select((b, i) => ($"{WaAutoReply.ButtonPrefix}{i + 1}", b.Title)), null, null, ct), ct);
        }
        else if (w.ButtonMode == "url" && w.Url.Length > 0)
        {
            var msg = NewOut(contact, "interactive", $"{body}\n🔗 {w.UrlTitle} → {w.Url}", WaAutoReply.SentBy, null);
            msg.Payload = "auto:welcome";
            await Finish(msg, await _api.SendCtaUrlAsync(contact.WaId, body, w.UrlTitle, w.Url, null, null, ct), ct);
        }
        else await AutoTextAsync(contact, body, "auto:welcome", ct);
    }

    private async Task AutoTextAsync(WaContact contact, string text, string tag, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var msg = NewOut(contact, "text", text, WaAutoReply.SentBy, null);
        msg.Payload = tag;
        await Finish(msg, await _api.SendTextAsync(contact.WaId, text, true, null, ct), ct);
    }

    private async Task<bool> StatusAsync(JsonNode s, CancellationToken ct)
    {
        var wamid = s["id"]?.GetValue<string>();
        var status = s["status"]?.GetValue<string>();
        if (wamid == null || status == null) return false;
        var msg = await _db.WaMessages.Where(x => x.WaMessageId == wamid && x.Direction == WaDirections.Out).OrderByDescending(x => x.Id).FirstOrDefaultAsync(ct);
        if (msg == null) return false;
        var at = long.TryParse(s["timestamp"]?.GetValue<string>(), out var ts) ? DateTimeOffset.FromUnixTimeSeconds(ts).UtcDateTime : DateTime.UtcNow;
        switch (status)
        {
            case "sent": msg.SentAt ??= at; break;
            case "delivered": msg.DeliveredAt ??= at; break;
            case "read": msg.ReadAt ??= at; msg.DeliveredAt ??= at; break;
            case "failed":
                msg.FailedAt = at;
                var e = s["errors"]?[0];
                msg.Error = Clip($"({e?["code"]}) {e?["error_data"]?["details"] ?? e?["message"] ?? e?["title"]}", 1000);
                break;
        }
        // statuses can arrive out of order — never move backwards (read → delivered)
        if (status == "failed" || WaStatuses.Rank(status) > WaStatuses.Rank(msg.Status)) msg.Status = status;
        await _db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Downloads inbound media right away (Meta keeps it ~30 days, the URL only minutes).</summary>
    public async Task CacheMediaAsync(WaMessage msg, CancellationToken ct)
    {
        if (msg.MediaId == null || msg.MediaPath != null || !_api.IsConfigured) return;
        try
        {
            var file = await _api.DownloadMediaAsync(msg.MediaId, ct);
            if (file == null || file.Value.Data.Length > 100 * 1024 * 1024) return;
            msg.MediaPath = await _media.SaveAsync(file.Value.Data, file.Value.Mime, ct);
            msg.MediaMime ??= file.Value.Mime;
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) { _log.LogWarning(ex, "WhatsApp media {Id} could not be cached", msg.MediaId); }
    }

    /// <summary>Template parameters may not contain new lines, tabs or more than 4 spaces in a row.</summary>
    private static string Param(string s)
    {
        var t = string.Join(' ', (s ?? "").Split(new[] { '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
        while (t.Contains("     ")) t = t.Replace("     ", " ");
        return t.Length == 0 ? "—" : t.Length > 1000 ? t[..1000] : t;
    }

    private static string? Clip(string? s, int max) => s == null ? null : s.Length <= max ? s : s[..max];
}
