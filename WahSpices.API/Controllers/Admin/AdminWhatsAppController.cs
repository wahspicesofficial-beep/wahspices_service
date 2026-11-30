using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using WahSpices.API.Authorization;
using WahSpices.Application.Common;
using WahSpices.Domain.Entities;
using WahSpices.Infrastructure.Data;
using WahSpices.Infrastructure.Messaging;

namespace WahSpices.API.Controllers.Admin;

/// <summary>
/// WhatsApp Business admin: chat inbox (customer messages + replies), automatic notification settings and log,
/// message templates, business profile, QR codes, number status and webhook subscription.
/// </summary>
[Route("api/admin/whatsapp")]
[RequireModule("WhatsApp")]
public class AdminWhatsAppController(AppDbContext db, WhatsAppMessenger messenger, IWhatsAppCloudApi api, WaMediaStore media,
    IConfiguration config, ILogger<AdminWhatsAppController> log) : AdminBaseController
{
    private static readonly HashSet<string> AllowedMime = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/jpeg", "image/png", "video/mp4", "video/3gpp", "audio/aac", "audio/mp4", "audio/mpeg", "audio/amr", "audio/ogg",
        "application/pdf", "text/plain", "application/msword", "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        "application/vnd.ms-excel", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        "application/vnd.ms-powerpoint", "application/vnd.openxmlformats-officedocument.presentationml.presentation",
    };

    private ObjectResult Fail(int status, string code, string message) => StatusCode(status, ApiResponse<object>.Fail(code, message));
    private ObjectResult NotSetUp() => Fail(400, "WHATSAPP_NOT_CONFIGURED", "WhatsApp is not set up yet. Missing: " + string.Join(", ", api.MissingSettings));
    private static object ApiError(WaApiResult r) => new { r.Error, r.ErrorCode, r.HttpStatus };

    // ── Status & setup ────────────────────────────────────────────────────────
    [HttpGet("status")]
    public async Task<IActionResult> Status(CancellationToken ct)
    {
        object? phone = null, subscribed = null;
        string? phoneError = null;
        if (api.IsConfigured)
        {
            var p = await api.GetPhoneNumberAsync(ct);
            if (p.Ok) phone = p.Json; else phoneError = p.Error;
            if (api.CanManage)
            {
                var s = await api.ListSubscribedAppsAsync(ct);
                subscribed = s.Ok ? s.Json?["data"] : null;
            }
        }
        var site = (config["App:FrontendUrl"] ?? WaTemplateCatalog.Site).TrimEnd('/');
        if (site.Contains("localhost")) site = WaTemplateCatalog.Site;
        return Ok(ApiResponse<object>.Ok(new
        {
            enabled = api.Options.Enabled,
            configured = api.IsConfigured,
            canManage = api.CanManage,
            missing = api.MissingSettings,
            webhookUrl = site + "/api/whatsapp/webhook",
            verifyTokenSet = !WhatsAppOptions.Missing(api.Options.VerifyToken),
            appSecretSet = !WhatsAppOptions.Missing(api.Options.AppSecret),
            apiVersion = api.Options.ApiVersion,
            phone, phoneError, subscribedApps = subscribed,
            marketingTemplate = api.Options.TemplateName,
        }));
    }

    [HttpPost("subscribe-app")]
    public async Task<IActionResult> SubscribeApp(CancellationToken ct)
    {
        if (!api.CanManage) return NotSetUp();
        var r = await api.SubscribeAppAsync(ct);
        return r.Ok ? Ok(ApiResponse<object>.Ok((object?)r.Json ?? new { }, "Webhook subscription is active for this WhatsApp account."))
                    : Fail(400, "META_ERROR", r.Error ?? "Subscription failed");
    }

    public sealed record PinRequest(string Pin);

    [HttpPost("register-number")]
    public async Task<IActionResult> RegisterNumber([FromBody] PinRequest req, CancellationToken ct)
    {
        if (!api.IsConfigured) return NotSetUp();
        if (!Regex.IsMatch(req.Pin ?? "", @"^\d{6}$")) return Fail(400, "VALIDATION", "Enter a 6-digit PIN.");
        var r = await api.RegisterNumberAsync(req.Pin!, ct);
        return r.Ok ? Ok(ApiResponse<object>.Ok((object?)r.Json ?? new { }, "Number registered with the Cloud API.")) : Fail(400, "META_ERROR", r.Error ?? "Registration failed");
    }

    [HttpPost("two-step-pin")]
    public async Task<IActionResult> TwoStepPin([FromBody] PinRequest req, CancellationToken ct)
    {
        if (!api.IsConfigured) return NotSetUp();
        if (!Regex.IsMatch(req.Pin ?? "", @"^\d{6}$")) return Fail(400, "VALIDATION", "Enter a 6-digit PIN.");
        var r = await api.SetTwoStepPinAsync(req.Pin!, ct);
        return r.Ok ? Ok(ApiResponse<object>.Ok((object?)r.Json ?? new { }, "Two-step verification PIN updated.")) : Fail(400, "META_ERROR", r.Error ?? "Failed");
    }

    public sealed record TestRequest(string Phone);

    /// <summary>Sends Meta's built-in "hello_world" template (exists on every new account) to check the setup.</summary>
    [HttpPost("test")]
    public async Task<IActionResult> Test([FromBody] TestRequest req, CancellationToken ct)
    {
        if (!api.IsConfigured) return NotSetUp();
        var to = IWhatsAppSender.NormalizeIndianMobile(req.Phone);
        if (to == null) return Fail(400, "VALIDATION", "Enter a valid 10-digit Indian mobile number.");
        var c = await messenger.EnsureContactAsync(to, null, null, ct);
        var (msg, error) = await messenger.SendChatTemplateAsync(c, "hello_world", "en_US", Array.Empty<string>(), null,
            "Hello World — Welcome and congratulations!! This message demonstrates your ability to send a WhatsApp message notification from the Cloud API.", AdminName, ct);
        return error == null ? Ok(ApiResponse<object>.Ok(new { contactId = c.Id, messageId = msg?.Id }, "Test message sent. Check WhatsApp on that phone."))
                             : Fail(400, "META_ERROR", error);
    }

    // ── Conversations ─────────────────────────────────────────────────────────
    [HttpGet("unread-count")]
    public async Task<IActionResult> UnreadCount(CancellationToken ct)
    {
        var chats = await db.WaContacts.CountAsync(c => !c.IsDeleted && c.UnreadCount > 0 && !c.IsArchived, ct);
        return Ok(ApiResponse<object>.Ok(new { chats }));
    }

    [HttpGet("conversations")]
    public async Task<IActionResult> Conversations([FromQuery] string? search, [FromQuery] string filter = "all", [FromQuery] int page = 1, [FromQuery] int pageSize = 30, CancellationToken ct = default)
    {
        pageSize = Math.Clamp(pageSize, 10, 100);
        page = Math.Max(1, page);
        var q = db.WaContacts.AsNoTracking().Where(c => !c.IsDeleted && c.LastMessageAt != null);
        q = filter switch
        {
            "unread" => q.Where(c => c.UnreadCount > 0 && !c.IsArchived),
            "archived" => q.Where(c => c.IsArchived),
            "optedout" => q.Where(c => c.OptedOut),
            "open" => q.Where(c => !c.IsArchived && c.LastInboundAt != null && c.LastInboundAt > DateTime.UtcNow.AddHours(-24)),
            _ => q.Where(c => !c.IsArchived),
        };
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim();
            var digits = new string(s.Where(char.IsDigit).ToArray());
            q = q.Where(c => (c.ProfileName != null && c.ProfileName.Contains(s)) || (c.User != null && c.User.Name.Contains(s))
                             || (digits.Length >= 3 && c.WaId.Contains(digits)));
        }
        var total = await q.CountAsync(ct);
        var since = DateTime.UtcNow - WhatsAppMessenger.ServiceWindow;
        var items = await q.OrderByDescending(c => c.LastMessageAt).Skip((page - 1) * pageSize).Take(pageSize).Select(c => new
        {
            c.Id, c.WaId, name = c.ProfileName ?? (c.User != null && c.User.Name != "User" ? c.User.Name : null), c.ProfileName, c.UserId,
            c.LastMessageAt, c.LastMessagePreview, c.LastDirection, c.UnreadCount, c.IsArchived, c.OptedOut,
            windowOpen = c.LastInboundAt != null && c.LastInboundAt > since,
            windowEndsAt = c.LastInboundAt != null ? c.LastInboundAt.Value.AddHours(24) : (DateTime?)null,
        }).ToListAsync(ct);
        return Ok(ApiResponse<object>.Ok(new { items, total, page, pageSize }));
    }

    public sealed record StartChatRequest(string Phone, string? Name);

    [HttpPost("conversations")]
    public async Task<IActionResult> StartChat([FromBody] StartChatRequest req, CancellationToken ct)
    {
        var to = IWhatsAppSender.NormalizeIndianMobile(req.Phone);
        if (to == null) return Fail(400, "VALIDATION", "Enter a valid 10-digit Indian mobile number.");
        var c = await messenger.EnsureContactAsync(to, string.IsNullOrWhiteSpace(req.Name) ? null : req.Name.Trim(), null, ct);
        c.IsArchived = false;
        c.LastMessageAt ??= DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Ok(ApiResponse<object>.Ok(new { id = c.Id }, "Chat ready. Send an approved template to start the conversation."));
    }

    [HttpGet("conversations/{id:int}")]
    public async Task<IActionResult> Conversation(int id, CancellationToken ct)
    {
        var c = await db.WaContacts.AsNoTracking().Include(x => x.User).FirstOrDefaultAsync(x => x.Id == id && !x.IsDeleted, ct);
        if (c == null) return Fail(404, "NOT_FOUND", "Chat not found.");
        var ten = c.WaId.Length >= 10 ? c.WaId[^10..] : c.WaId;
        var orders = await db.Orders.AsNoTracking()
            .Where(o => (c.UserId != null && o.UserId == c.UserId) || (o.Address != null && o.Address.Phone.EndsWith(ten)))
            .OrderByDescending(o => o.CreatedAt).Take(8)
            .Select(o => new { o.Id, o.OrderNumber, o.CreatedAt, status = o.Status.ToString(), o.GrandTotal, paymentStatus = o.PaymentStatus.ToString(), method = o.PaymentMethod.ToString() })
            .ToListAsync(ct);
        return Ok(ApiResponse<object>.Ok(new
        {
            c.Id, c.WaId, c.ProfileName, c.UserId, c.Note, c.OptedOut, c.OptedOutAt, c.IsArchived, c.UnreadCount, c.LastInboundAt,
            user = c.User == null ? null : new { c.User.Id, c.User.Name, c.User.Email, c.User.Phone, c.User.CreatedAt },
            windowOpen = WhatsAppMessenger.WindowOpen(c),
            windowEndsAt = c.LastInboundAt?.Add(WhatsAppMessenger.ServiceWindow),
            orders,
        }));
    }

    [HttpGet("conversations/{id:int}/messages")]
    public async Task<IActionResult> Messages(int id, [FromQuery] int? before, [FromQuery] int? after, [FromQuery] int take = 50, CancellationToken ct = default)
    {
        take = Math.Clamp(take, 10, 200);
        var q = db.WaMessages.AsNoTracking().Where(m => m.ContactId == id && !m.IsDeleted);
        if (before.HasValue) q = q.Where(m => m.Id < before.Value);
        if (after.HasValue) q = q.Where(m => m.Id > after.Value);
        var list = await (after.HasValue ? q.OrderBy(m => m.Id) : q.OrderByDescending(m => m.Id)).Take(take).Select(m => new
        {
            m.Id, m.Direction, m.Type, m.Body, m.Status, m.Error, m.CreatedAt, m.SentAt, m.DeliveredAt, m.ReadAt, m.FailedAt,
            m.MediaMime, m.MediaFileName, hasMedia = m.MediaPath != null || m.MediaId != null, m.TemplateName, m.Event, m.OrderId,
            m.ReplyToWaMessageId, m.WaMessageId, m.Reaction, m.SentBy, m.Payload,
        }).ToListAsync(ct);
        if (!after.HasValue) list.Reverse();
        // statuses of recent outbound messages change after they were first loaded (delivered → read)
        var statusSince = DateTime.UtcNow.AddDays(-2);
        var statuses = after.HasValue
            ? await db.WaMessages.AsNoTracking().Where(m => m.ContactId == id && m.Direction == WaDirections.Out && m.CreatedAt > statusSince)
                .Select(m => new { m.Id, m.Status, m.Error, m.Reaction }).ToListAsync(ct)
            : null;
        var hasMore = list.Count > 0 && !after.HasValue && await db.WaMessages.AnyAsync(m => m.ContactId == id && m.Id < list[0].Id, ct);
        return Ok(ApiResponse<object>.Ok(new { items = list, hasMore, statuses }));
    }

    [HttpPost("conversations/{id:int}/read")]
    public async Task<IActionResult> MarkRead(int id, CancellationToken ct)
    {
        var c = await db.WaContacts.FirstOrDefaultAsync(x => x.Id == id && !x.IsDeleted, ct);
        if (c == null) return Fail(404, "NOT_FOUND", "Chat not found.");
        await messenger.MarkReadAsync(c, ct);
        return Ok(ApiResponse<object>.Ok(new { id }));
    }

    public sealed record UpdateChatRequest(bool? Archived, bool? OptedOut, string? Note, string? Name);

    [HttpPatch("conversations/{id:int}")]
    public async Task<IActionResult> UpdateChat(int id, [FromBody] UpdateChatRequest req, CancellationToken ct)
    {
        var c = await db.WaContacts.FirstOrDefaultAsync(x => x.Id == id && !x.IsDeleted, ct);
        if (c == null) return Fail(404, "NOT_FOUND", "Chat not found.");
        if (req.Archived.HasValue) c.IsArchived = req.Archived.Value;
        if (req.OptedOut.HasValue) { c.OptedOut = req.OptedOut.Value; c.OptedOutAt = req.OptedOut.Value ? DateTime.UtcNow : null; }
        if (req.Note != null) c.Note = req.Note.Length > 1000 ? req.Note[..1000] : req.Note;
        if (!string.IsNullOrWhiteSpace(req.Name)) c.ProfileName = req.Name.Trim().Length > 150 ? req.Name.Trim()[..150] : req.Name.Trim();
        c.UpdatedAt = DateTime.UtcNow; c.UpdatedBy = AdminName;
        await db.SaveChangesAsync(ct);
        return Ok(ApiResponse<object>.Ok(new { id }, "Chat updated."));
    }

    private async Task<(WaContact? Contact, IActionResult? Error)> ChatForSend(int id, CancellationToken ct)
    {
        if (!api.IsConfigured) return (null, NotSetUp());
        var c = await db.WaContacts.FirstOrDefaultAsync(x => x.Id == id && !x.IsDeleted, ct);
        return c == null ? (null, Fail(404, "NOT_FOUND", "Chat not found.")) : (c, null);
    }

    private IActionResult Sent(WaMessage? msg, string? error, string ok) =>
        error == null ? Ok(ApiResponse<object>.Ok(new { id = msg?.Id }, ok))
                      : StatusCode(400, ApiResponse<object>.Fail("SEND_FAILED", error));

    public sealed record SendTextRequest(string Text, string? ReplyTo);

    [HttpPost("conversations/{id:int}/text")]
    public async Task<IActionResult> SendText(int id, [FromBody] SendTextRequest req, CancellationToken ct)
    {
        var text = (req.Text ?? "").Trim();
        if (text.Length == 0) return Fail(400, "VALIDATION", "Type a message.");
        if (text.Length > 4096) return Fail(400, "VALIDATION", "A message can be at most 4096 characters.");
        var (c, err) = await ChatForSend(id, ct);
        if (err != null) return err;
        var (msg, error) = await messenger.SendChatTextAsync(c!, text, AdminName, string.IsNullOrWhiteSpace(req.ReplyTo) ? null : req.ReplyTo, ct);
        return Sent(msg, error, "Message sent.");
    }

    [HttpPost("conversations/{id:int}/media")]
    [RequestSizeLimit(101 * 1024 * 1024)]
    public async Task<IActionResult> SendMedia(int id, IFormFile? file, [FromForm] string? caption, CancellationToken ct)
    {
        if (file == null || file.Length == 0) return Fail(400, "VALIDATION", "Choose a file to send.");
        var mime = (file.ContentType ?? "").Split(';')[0].Trim().ToLowerInvariant();
        if (!AllowedMime.Contains(mime)) return Fail(400, "VALIDATION", "This file type can't be sent on WhatsApp. Use JPG/PNG photos, MP4 videos, MP3/OGG audio, PDF or Office documents.");
        long max = mime.StartsWith("image/") ? 5 : mime.StartsWith("video/") || mime.StartsWith("audio/") ? 16 : 100;
        if (file.Length > max * 1024 * 1024) return Fail(400, "VALIDATION", $"This file is too large — the WhatsApp limit for this type is {max} MB.");
        if (caption is { Length: > 1024 }) return Fail(400, "VALIDATION", "The caption can be at most 1024 characters.");
        var (c, err) = await ChatForSend(id, ct);
        if (err != null) return err;
        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        var name = Path.GetFileName(file.FileName ?? "file");
        var (msg, error) = await messenger.SendChatMediaAsync(c!, ms.ToArray(), mime, name, string.IsNullOrWhiteSpace(caption) ? null : caption.Trim(), AdminName, ct);
        return Sent(msg, error, "File sent.");
    }

    public sealed record SendTemplateRequest(string Name, string? Language, List<string>? Params, string? ButtonParam);

    [HttpPost("conversations/{id:int}/template")]
    public async Task<IActionResult> SendTemplate(int id, [FromBody] SendTemplateRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Name)) return Fail(400, "VALIDATION", "Choose a template.");
        var p = (req.Params ?? new()).Select(x => (x ?? "").Trim()).ToList();
        if (p.Any(x => x.Length == 0)) return Fail(400, "VALIDATION", "Fill every template variable.");
        var (c, err) = await ChatForSend(id, ct);
        if (err != null) return err;

        // Render the preview from the live template text when we can, so the chat shows what the customer got.
        var preview = $"[{req.Name}] " + string.Join(" | ", p);
        var tl = await api.ListTemplatesAsync(500, ct);
        var tpl = tl.Json?["data"]?.AsArray().FirstOrDefault(t => t?["name"]?.GetValue<string>() == req.Name &&
                    (req.Language == null || t?["language"]?.GetValue<string>() == req.Language));
        var bodyText = tpl?["components"]?.AsArray().FirstOrDefault(x => x?["type"]?.GetValue<string>() == "BODY")?["text"]?.GetValue<string>();
        if (bodyText != null)
            preview = Regex.Replace(bodyText, @"\{\{(\d+)\}\}", m => int.Parse(m.Groups[1].Value) - 1 is var i && i < p.Count ? p[i] : m.Value);
        var lang = req.Language ?? tpl?["language"]?.GetValue<string>() ?? "en";

        var (msg, error) = await messenger.SendChatTemplateAsync(c!, req.Name.Trim(), lang, p, string.IsNullOrWhiteSpace(req.ButtonParam) ? null : req.ButtonParam.Trim(), preview, AdminName, ct);
        return Sent(msg, error, "Template sent.");
    }

    public sealed record SendInteractiveRequest(string Kind, string Body, List<string> Options, string? Url);

    [HttpPost("conversations/{id:int}/interactive")]
    public async Task<IActionResult> SendInteractive(int id, [FromBody] SendInteractiveRequest req, CancellationToken ct)
    {
        var kind = req.Kind is "list" or "cta" ? req.Kind : "buttons";
        var opts = (req.Options ?? new()).Select(o => (o ?? "").Trim()).Where(o => o.Length > 0).ToList();
        if (string.IsNullOrWhiteSpace(req.Body)) return Fail(400, "VALIDATION", "Type the message text.");
        if (kind == "buttons" && (opts.Count is < 1 or > 3 || opts.Any(o => o.Length > 20))) return Fail(400, "VALIDATION", "Add 1–3 buttons of up to 20 characters each.");
        if (kind == "list" && (opts.Count is < 1 or > 10 || opts.Any(o => o.Length > 24))) return Fail(400, "VALIDATION", "Add 1–10 options of up to 24 characters each.");
        if (kind == "cta" && (opts.Count != 1 || opts[0].Length > 20 || !Uri.TryCreate(req.Url, UriKind.Absolute, out var u) || u.Scheme != "https"))
            return Fail(400, "VALIDATION", "Give the button text (max 20 characters) and an https:// link.");
        var (c, err) = await ChatForSend(id, ct);
        if (err != null) return err;
        var (msg, error) = await messenger.SendChatInteractiveAsync(c!, kind, req.Body.Trim(), opts, req.Url, AdminName, ct);
        return Sent(msg, error, "Message sent.");
    }

    public sealed record SendLocationRequest(double Latitude, double Longitude, string? Name, string? Address);

    [HttpPost("conversations/{id:int}/location")]
    public async Task<IActionResult> SendLocation(int id, [FromBody] SendLocationRequest req, CancellationToken ct)
    {
        if (req.Latitude is < -90 or > 90 || req.Longitude is < -180 or > 180) return Fail(400, "VALIDATION", "Enter a valid latitude and longitude.");
        var (c, err) = await ChatForSend(id, ct);
        if (err != null) return err;
        var (msg, error) = await messenger.SendChatLocationAsync(c!, req.Latitude, req.Longitude, req.Name?.Trim(), req.Address?.Trim(), AdminName, ct);
        return Sent(msg, error, "Location sent.");
    }

    public sealed record ReactRequest(int MessageId, string? Emoji);

    [HttpPost("conversations/{id:int}/react")]
    public async Task<IActionResult> React(int id, [FromBody] ReactRequest req, CancellationToken ct)
    {
        var (c, err) = await ChatForSend(id, ct);
        if (err != null) return err;
        var m = await db.WaMessages.FirstOrDefaultAsync(x => x.Id == req.MessageId && x.ContactId == id, ct);
        if (m == null) return Fail(404, "NOT_FOUND", "Message not found.");
        var error = await messenger.ReactAsync(c!, m, req.Emoji ?? "", ct);
        return error == null ? Ok(ApiResponse<object>.Ok(new { id = m.Id })) : Fail(400, "SEND_FAILED", error);
    }

    [HttpGet("media/{messageId:int}")]
    public async Task<IActionResult> Media(int messageId, CancellationToken ct)
    {
        var m = await db.WaMessages.FirstOrDefaultAsync(x => x.Id == messageId && !x.IsDeleted, ct);
        if (m == null) return NotFound();
        if (m.MediaPath == null && m.MediaId != null) await messenger.CacheMediaAsync(m, ct);
        var path = media.Resolve(m.MediaPath);
        if (path == null) return Fail(404, "MEDIA_GONE", "This file is no longer available.");
        var mime = m.MediaMime?.Split(';')[0] ?? "application/octet-stream";
        var name = m.MediaFileName ?? ("whatsapp-" + m.Id + WaMediaStore.Ext(mime));
        Response.Headers["Cache-Control"] = "private, max-age=86400";
        return PhysicalFile(path, mime, name);
    }

    // ── Automatic notifications ───────────────────────────────────────────────
    [HttpGet("notifications/settings")]
    public async Task<IActionResult> NotificationSettings(CancellationToken ct)
    {
        var rows = await db.WaNotificationSettings.AsNoTracking().Where(x => !x.IsDeleted).ToListAsync(ct);
        var since = DateTime.UtcNow.AddDays(-30);
        var stats = await db.WaMessages.AsNoTracking().Where(m => m.Event != null && m.CreatedAt > since)
            .GroupBy(m => new { m.Event, m.Status }).Select(g => new { g.Key.Event, g.Key.Status, n = g.Count() }).ToListAsync(ct);
        var items = WaTemplateCatalog.All.Select(t =>
        {
            var r = rows.FirstOrDefault(x => x.Event == t.Event);
            var s = stats.Where(x => x.Event == t.Event).ToList();
            return new
            {
                t.Event, t.Label, t.Description, t.Category, defaultTemplate = t.Name,
                enabled = r?.Enabled ?? true, templateName = r?.TemplateName ?? t.Name, language = r?.Language ?? "en",
                preview = t.Render(t.Examples), hasDocument = t.HeaderFormat == "DOCUMENT",
                last30 = new
                {
                    sent = s.Where(x => x.Status is WaStatuses.Sent or WaStatuses.Delivered or WaStatuses.Read).Sum(x => x.n),
                    read = s.Where(x => x.Status == WaStatuses.Read).Sum(x => x.n),
                    failed = s.Where(x => x.Status == WaStatuses.Failed).Sum(x => x.n),
                },
            };
        });
        return Ok(ApiResponse<object>.Ok(items));
    }

    public sealed record SettingRequest(string Event, bool Enabled, string? TemplateName, string? Language);

    [HttpPut("notifications/settings")]
    public async Task<IActionResult> SaveSettings([FromBody] List<SettingRequest> req, CancellationToken ct)
    {
        foreach (var r in req ?? new())
        {
            var def = WaTemplateCatalog.ForEvent(r.Event);
            if (def == null) return Fail(400, "VALIDATION", $"Unknown event '{r.Event}'.");
            var name = string.IsNullOrWhiteSpace(r.TemplateName) ? def.Name : r.TemplateName.Trim();
            if (!Regex.IsMatch(name, "^[a-z0-9_]{1,512}$")) return Fail(400, "VALIDATION", $"Template name for “{def.Label}” may only contain lowercase letters, numbers and _.");
            var lang = string.IsNullOrWhiteSpace(r.Language) ? "en" : r.Language.Trim();
            var row = await db.WaNotificationSettings.FirstOrDefaultAsync(x => x.Event == r.Event, ct);
            if (row == null) db.WaNotificationSettings.Add(row = new WaNotificationSetting { Event = r.Event, CreatedBy = AdminName });
            row.Enabled = r.Enabled; row.TemplateName = name; row.Language = lang; row.IsDeleted = false;
            row.UpdatedAt = DateTime.UtcNow; row.UpdatedBy = AdminName;
        }
        await db.SaveChangesAsync(ct);
        return Ok(ApiResponse<object>.Ok(new { saved = req?.Count ?? 0 }, "Notification settings saved."));
    }

    [HttpGet("notifications/log")]
    public async Task<IActionResult> NotificationLog([FromQuery] string? @event, [FromQuery] string? status, [FromQuery] string? search,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 25, CancellationToken ct = default)
    {
        pageSize = Math.Clamp(pageSize, 10, 100);
        page = Math.Max(1, page);
        var q = db.WaMessages.AsNoTracking().Where(m => m.Event != null && !m.IsDeleted);
        if (!string.IsNullOrWhiteSpace(@event)) q = q.Where(m => m.Event == @event);
        if (!string.IsNullOrWhiteSpace(status)) q = q.Where(m => m.Status == status);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim();
            q = q.Where(m => m.Contact.WaId.Contains(s) || (m.Contact.ProfileName != null && m.Contact.ProfileName.Contains(s)) || (m.Body != null && m.Body.Contains(s)));
        }
        var total = await q.CountAsync(ct);
        var items = await q.OrderByDescending(m => m.Id).Skip((page - 1) * pageSize).Take(pageSize).Select(m => new
        {
            m.Id, m.Event, m.TemplateName, m.Status, m.Error, m.CreatedAt, m.SentAt, m.DeliveredAt, m.ReadAt, m.OrderId, m.Body, m.Type,
            contactId = m.ContactId, m.Contact.WaId, name = m.Contact.ProfileName,
        }).ToListAsync(ct);
        return Ok(ApiResponse<object>.Ok(new { items, total, page, pageSize }));
    }

    // ── Templates ─────────────────────────────────────────────────────────────
    [HttpGet("templates")]
    public async Task<IActionResult> Templates(CancellationToken ct)
    {
        if (!api.CanManage) return NotSetUp();
        var r = await api.ListTemplatesAsync(500, ct);
        if (!r.Ok) return Fail(400, "META_ERROR", r.Error ?? "Templates could not be loaded");
        var names = r.Json?["data"]?.AsArray().Select(t => t?["name"]?.GetValue<string>()).Where(n => n != null).ToHashSet() ?? new();
        var missing = WaTemplateCatalog.All.Where(t => !names.Contains(t.Name)).Select(t => new { t.Name, t.Label, t.Category }).ToList();
        return Ok(ApiResponse<object>.Ok(new { items = r.Json?["data"], missingDefaults = missing }));
    }

    /// <summary>Submits every built-in template that does not exist on the account yet (Meta reviews them, usually within minutes).</summary>
    [HttpPost("templates/defaults")]
    public async Task<IActionResult> CreateDefaults([FromQuery] string language = "en", CancellationToken ct = default)
    {
        if (!api.CanManage) return NotSetUp();
        var existing = await api.ListTemplatesAsync(500, ct);
        if (!existing.Ok) return Fail(400, "META_ERROR", existing.Error ?? "Templates could not be loaded");
        var names = existing.Json?["data"]?.AsArray().Select(t => t?["name"]?.GetValue<string>()).ToHashSet() ?? new();
        var results = new List<TemplateCreateResult>();
        string? docHandle = null;
        foreach (var t in WaTemplateCatalog.All.Where(t => !names.Contains(t.Name)))
        {
            if (t.HeaderFormat == "DOCUMENT" && docHandle == null)
            {
                var (h, e) = await api.UploadTemplateSampleAsync(SamplePdf(), "application/pdf", "sample-invoice.pdf", ct);
                if (h == null) { results.Add(new(t.Name, false, null, e)); continue; }
                docHandle = h;
            }
            var r = await api.CreateTemplateAsync(WaTemplateCatalog.CreatePayload(t, language, docHandle), ct);
            results.Add(new(t.Name, r.Ok, r.Json?["status"]?.ToString(), r.Error));
        }
        var created = results.Count(x => x.Ok);
        log.LogInformation("WhatsApp default templates submitted by {Admin}: {Created}/{Total}", AdminName, created, results.Count);
        return Ok(ApiResponse<object>.Ok(results, results.Count == 0 ? "All built-in templates already exist." : $"{created} of {results.Count} templates submitted for Meta review."));
    }

    public sealed record TemplateCreateResult(string Name, bool Ok, string? Status, string? Error);
    public sealed record TemplateButton(string Type, string Text, string? Url, string? Phone, string? Example);
    public sealed record CreateTemplateRequest(string Name, string Category, string? Language, string? HeaderText, string Body, List<string>? Examples,
        string? Footer, List<TemplateButton>? Buttons);

    [HttpPost("templates")]
    public async Task<IActionResult> CreateTemplate([FromBody] CreateTemplateRequest req, CancellationToken ct)
    {
        if (!api.CanManage) return NotSetUp();
        var name = (req.Name ?? "").Trim().ToLowerInvariant();
        if (!Regex.IsMatch(name, "^[a-z0-9_]{1,512}$")) return Fail(400, "VALIDATION", "Name: lowercase letters, numbers and _ only (e.g. diwali_offer).");
        var category = (req.Category ?? "").ToUpperInvariant();
        if (category is not ("MARKETING" or "UTILITY")) return Fail(400, "VALIDATION", "Category must be Marketing or Utility.");
        var body = (req.Body ?? "").Trim();
        if (body.Length is 0 or > 1024) return Fail(400, "VALIDATION", "Body is required (max 1024 characters).");
        var vars = Regex.Matches(body, @"\{\{(\d+)\}\}").Select(m => int.Parse(m.Groups[1].Value)).Distinct().OrderBy(x => x).ToList();
        if (vars.Count > 0 && !vars.SequenceEqual(Enumerable.Range(1, vars.Count))) return Fail(400, "VALIDATION", "Variables must be numbered in order: {{1}}, {{2}}, {{3}} …");
        if (Regex.IsMatch(body, @"^\{\{\d+\}\}|\{\{\d+\}\}$")) return Fail(400, "VALIDATION", "The body can't start or end with a variable — add some text before / after it.");
        var examples = (req.Examples ?? new()).Select(e => (e ?? "").Trim()).ToList();
        if (examples.Count < vars.Count || examples.Take(vars.Count).Any(e => e.Length == 0)) return Fail(400, "VALIDATION", "Give an example value for every variable.");
        if (req.HeaderText is { Length: > 60 }) return Fail(400, "VALIDATION", "Header can be at most 60 characters.");
        if (req.Footer is { Length: > 60 }) return Fail(400, "VALIDATION", "Footer can be at most 60 characters.");
        var buttons = req.Buttons ?? new();
        if (buttons.Count > 10) return Fail(400, "VALIDATION", "At most 10 buttons.");

        var components = new JsonArray();
        if (!string.IsNullOrWhiteSpace(req.HeaderText)) components.Add(new JsonObject { ["type"] = "HEADER", ["format"] = "TEXT", ["text"] = req.HeaderText.Trim() });
        var bodyObj = new JsonObject { ["type"] = "BODY", ["text"] = body };
        if (vars.Count > 0) bodyObj["example"] = new JsonObject { ["body_text"] = new JsonArray(new JsonArray(examples.Take(vars.Count).Select(e => (JsonNode)e!).ToArray())) };
        components.Add(bodyObj);
        if (!string.IsNullOrWhiteSpace(req.Footer)) components.Add(new JsonObject { ["type"] = "FOOTER", ["text"] = req.Footer.Trim() });
        if (buttons.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var b in buttons)
            {
                var text = (b.Text ?? "").Trim();
                if (text.Length is 0 or > 25) return Fail(400, "VALIDATION", "Each button needs a label of up to 25 characters.");
                switch ((b.Type ?? "").ToUpperInvariant())
                {
                    case "URL":
                        if (!Uri.TryCreate((b.Url ?? "").Replace("{{1}}", "x"), UriKind.Absolute, out var u) || u.Scheme != "https") return Fail(400, "VALIDATION", $"Button “{text}”: enter an https:// link.");
                        var ub = new JsonObject { ["type"] = "URL", ["text"] = text, ["url"] = b.Url!.Trim() };
                        if (b.Url!.Contains("{{1}}")) ub["example"] = new JsonArray(b.Example ?? b.Url.Replace("{{1}}", "example"));
                        arr.Add(ub); break;
                    case "PHONE_NUMBER":
                        if (!Regex.IsMatch(b.Phone ?? "", @"^\+?\d{10,15}$")) return Fail(400, "VALIDATION", $"Button “{text}”: enter a phone number with country code (+91…).");
                        arr.Add(new JsonObject { ["type"] = "PHONE_NUMBER", ["text"] = text, ["phone_number"] = b.Phone!.StartsWith('+') ? b.Phone : "+" + b.Phone });
                        break;
                    default:
                        arr.Add(new JsonObject { ["type"] = "QUICK_REPLY", ["text"] = text }); break;
                }
            }
            components.Add(new JsonObject { ["type"] = "BUTTONS", ["buttons"] = arr });
        }
        var payload = new JsonObject { ["name"] = name, ["language"] = string.IsNullOrWhiteSpace(req.Language) ? "en" : req.Language.Trim(), ["category"] = category, ["components"] = components };
        var r = await api.CreateTemplateAsync(payload, ct);
        return r.Ok ? Ok(ApiResponse<object>.Ok((object?)r.Json ?? new { }, "Template submitted — Meta usually reviews it within minutes (up to 24 hours)."))
                    : Fail(400, "META_ERROR", r.Error ?? "Template could not be created");
    }

    [HttpDelete("templates/{name}")]
    public async Task<IActionResult> DeleteTemplate(string name, [FromQuery] string? id, CancellationToken ct)
    {
        if (!api.CanManage) return NotSetUp();
        var r = await api.DeleteTemplateAsync(name, id, ct);
        return r.Ok ? Ok(ApiResponse<object>.Ok(new { name }, "Template deleted.")) : Fail(400, "META_ERROR", r.Error ?? "Delete failed");
    }

    // ── Auto-reply ────────────────────────────────────────────────────────────
    [HttpGet("auto-reply")]
    public async Task<IActionResult> AutoReply(CancellationToken ct)
    {
        var cfg = await WaAutoReply.LoadAsync(db, ct);
        var since = DateTime.UtcNow.AddDays(-30);
        var sent = await db.WaMessages.AsNoTracking()
            .Where(m => m.SentBy == WaAutoReply.SentBy && m.CreatedAt >= since && !m.IsDeleted && m.Payload != null)
            .GroupBy(m => m.Payload!).Select(g => new { kind = g.Key, count = g.Count() }).ToListAsync(ct);
        return Ok(ApiResponse<object>.Ok(new { config = cfg, last30 = sent.ToDictionary(x => x.kind.Replace("auto:", ""), x => x.count) }));
    }

    [HttpPut("auto-reply")]
    public async Task<IActionResult> SaveAutoReply([FromBody] WaAutoReplyConfig cfg, CancellationToken ct)
    {
        if (cfg == null) return Fail(400, "VALIDATION", "Nothing to save.");
        WaAutoReply.Normalize(cfg);
        var error = WaAutoReply.Validate(cfg);
        if (error != null) return Fail(400, "VALIDATION", error);
        await WaAutoReply.SaveAsync(db, cfg, AdminName, ct);
        return Ok(ApiResponse<object>.Ok(new { config = cfg }, cfg.Enabled ? "Auto-reply saved and switched on." : "Auto-reply saved (switched off)."));
    }

    // ── Business profile ──────────────────────────────────────────────────────
    [HttpGet("profile")]
    public async Task<IActionResult> Profile(CancellationToken ct)
    {
        if (!api.IsConfigured) return NotSetUp();
        var r = await api.GetBusinessProfileAsync(ct);
        return r.Ok ? Ok(ApiResponse<object>.Ok((object?)r.Json?["data"]?[0] ?? new { })) : Fail(400, "META_ERROR", r.Error ?? "Profile could not be loaded");
    }

    /// <summary>Business categories WhatsApp accepts for the profile (vertical).</summary>
    private static readonly HashSet<string> Verticals = new(StringComparer.Ordinal)
    {
        "RETAIL", "GROCERY", "RESTAURANT", "APPAREL", "BEAUTY", "HEALTH", "EDU", "ENTERTAIN", "EVENT_PLAN", "FINANCE",
        "HOTEL", "TRAVEL", "AUTO", "PROF_SERVICES", "NONPROFIT", "GOVT", "OTHER", "UNDEFINED",
    };

    [HttpPost("profile/photo")]
    [RequestSizeLimit(6 * 1024 * 1024)]
    public async Task<IActionResult> SaveProfilePhoto(IFormFile? file, CancellationToken ct)
    {
        if (!api.IsConfigured) return NotSetUp();
        if (file == null || file.Length == 0) return Fail(400, "VALIDATION", "Choose a photo.");
        if (file.Length > 5 * 1024 * 1024) return Fail(400, "VALIDATION", "The photo must be smaller than 5 MB.");
        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        var data = ms.ToArray();
        // Trust the bytes, not the browser's content type.
        string? mime = data.Length > 8 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF ? "image/jpeg"
            : data.Length > 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 ? "image/png" : null;
        if (mime == null) return Fail(400, "VALIDATION", "Use a JPG or PNG photo.");
        var (handle, error) = await api.UploadFileHandleAsync(data, mime, mime == "image/png" ? "profile.png" : "profile.jpg", ct);
        if (handle == null) return Fail(400, "META_ERROR", error ?? "The photo could not be uploaded to WhatsApp.");
        var r = await api.UpdateBusinessProfileAsync(new { messaging_product = "whatsapp", profile_picture_handle = handle }, ct);
        if (!r.Ok) return Fail(400, "META_ERROR", r.Error ?? "The profile photo could not be updated.");
        var p = await api.GetBusinessProfileAsync(ct);
        var url = p.Ok ? p.Json?["data"]?[0]?["profile_picture_url"]?.GetValue<string>() : null;
        return Ok(ApiResponse<object>.Ok(new { pictureUrl = url }, "Profile photo updated."));
    }

    public sealed record ProfileRequest(string? About, string? Address, string? Description, string? Email, List<string>? Websites, string? Vertical);

    [HttpPut("profile")]
    public async Task<IActionResult> SaveProfile([FromBody] ProfileRequest req, CancellationToken ct)
    {
        if (!api.IsConfigured) return NotSetUp();
        if (req.About is { Length: > 139 }) return Fail(400, "VALIDATION", "About can be at most 139 characters.");
        if (req.Address is { Length: > 256 }) return Fail(400, "VALIDATION", "Address can be at most 256 characters.");
        if (req.Description is { Length: > 512 }) return Fail(400, "VALIDATION", "Description can be at most 512 characters.");
        if (!string.IsNullOrWhiteSpace(req.Email) && !Regex.IsMatch(req.Email, @"^\S+@\S+\.\S+$")) return Fail(400, "VALIDATION", "Enter a valid email.");
        var sites = (req.Websites ?? new()).Select(w => w.Trim()).Where(w => w.Length > 0).ToList();
        if (sites.Count > 2 || sites.Any(w => !Uri.TryCreate(w, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")))
            return Fail(400, "VALIDATION", "Up to 2 websites, each starting with https://");
        if (!string.IsNullOrWhiteSpace(req.Vertical) && !Verticals.Contains(req.Vertical)) return Fail(400, "VALIDATION", "Choose a valid category.");
        var r = await api.UpdateBusinessProfileAsync(new
        {
            messaging_product = "whatsapp",
            about = string.IsNullOrWhiteSpace(req.About) ? null : req.About.Trim(),
            address = req.Address?.Trim(), description = req.Description?.Trim(), email = req.Email?.Trim(),
            websites = sites, vertical = string.IsNullOrWhiteSpace(req.Vertical) ? null : req.Vertical,
        }, ct);
        return r.Ok ? Ok(ApiResponse<object>.Ok(new { }, "WhatsApp business profile updated.")) : Fail(400, "META_ERROR", r.Error ?? "Update failed");
    }

    // ── QR codes (prefilled message) ──────────────────────────────────────────
    [HttpGet("qr-codes")]
    public async Task<IActionResult> QrCodes(CancellationToken ct)
    {
        if (!api.IsConfigured) return NotSetUp();
        var r = await api.ListQrCodesAsync(ct);
        return r.Ok ? Ok(ApiResponse<object>.Ok((object?)r.Json?["data"] ?? new { })) : Fail(400, "META_ERROR", r.Error ?? "QR codes could not be loaded");
    }

    public sealed record QrRequest(string Message);

    [HttpPost("qr-codes")]
    public async Task<IActionResult> CreateQr([FromBody] QrRequest req, CancellationToken ct)
    {
        if (!api.IsConfigured) return NotSetUp();
        var m = (req.Message ?? "").Trim();
        if (m.Length is 0 or > 140) return Fail(400, "VALIDATION", "Prefilled message is required (max 140 characters).");
        var r = await api.CreateQrCodeAsync(m, ct);
        return r.Ok ? Ok(ApiResponse<object>.Ok((object?)r.Json ?? new { }, "QR code created.")) : Fail(400, "META_ERROR", r.Error ?? "QR code could not be created");
    }

    [HttpDelete("qr-codes/{code}")]
    public async Task<IActionResult> DeleteQr(string code, CancellationToken ct)
    {
        if (!api.IsConfigured) return NotSetUp();
        var r = await api.DeleteQrCodeAsync(code, ct);
        return r.Ok ? Ok(ApiResponse<object>.Ok(new { code }, "QR code deleted.")) : Fail(400, "META_ERROR", r.Error ?? "Delete failed");
    }

    /// <summary>A tiny valid one-page PDF — Meta needs a sample document to review the invoice template.</summary>
    private static byte[] SamplePdf()
    {
        const string content = "BT /F1 18 Tf 72 760 Td (Wah Spices - Tax Invoice (sample)) Tj ET";
        var objs = new[]
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>",
            $"<< /Length {content.Length} >>\nstream\n{content}\nendstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        };
        var sb = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objs.Length; i++) { offsets.Add(sb.Length); sb.Append($"{i + 1} 0 obj\n{objs[i]}\nendobj\n"); }
        var xref = sb.Length;
        sb.Append($"xref\n0 {objs.Length + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) sb.Append($"{o:D10} 00000 n \n");
        sb.Append($"trailer\n<< /Size {objs.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }
}
