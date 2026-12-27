using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace WahSpices.Infrastructure.Messaging;

/// <summary>Result of one Graph API call. <see cref="Json"/> is the parsed response body (null on network errors).</summary>
public sealed record WaApiResult(bool Ok, int HttpStatus, JsonNode? Json, string? Error, int ErrorCode, SendOutcomeKind Outcome, TimeSpan? PauseFor = null)
{
    /// <summary>Message id from a /messages response (messages[0].id).</summary>
    public string? MessageId => Json?["messages"]?[0]?["id"]?.GetValue<string>();
    /// <summary>"id" from create calls (media upload, template create, QR code …).</summary>
    public string? Id => Json?["id"]?.GetValue<string>();
}

/// <summary>
/// Meta WhatsApp Cloud API — every endpoint the business needs:
///   Messages  : text, template, image / document / audio / video / sticker (by id or link), interactive buttons,
///               list, call-to-action URL, location, contacts, reaction, mark-as-read (+ typing indicator).
///   Media     : upload, get URL, download, delete.
///   Templates : list, create, delete (WhatsApp Business Account).
///   Number    : phone number info (quality, limits, verified name), register / deregister, two-step PIN.
///   Profile   : business profile get / update.
///   QR codes  : prefilled-message QR codes list / create / delete.
///   Webhooks  : subscribe / list subscribed apps on the WABA.
/// Config section "WhatsApp" (secrets live only in the server's appsettings / environment, never in git).
/// </summary>
public interface IWhatsAppCloudApi
{
    WhatsAppOptions Options { get; }
    /// <summary>Messages can be sent (enabled + token + phone number id).</summary>
    bool IsConfigured { get; }
    /// <summary>Templates / subscriptions can be managed (also needs the business account id).</summary>
    bool CanManage { get; }
    IReadOnlyList<string> MissingSettings { get; }

    Task<WaApiResult> SendAsync(string to, string type, object content, string? replyTo = null, CancellationToken ct = default);
    Task<WaApiResult> SendTextAsync(string to, string body, bool previewUrl = true, string? replyTo = null, CancellationToken ct = default);
    Task<WaApiResult> SendTemplateAsync(string to, string name, string language, IEnumerable<object>? components = null, CancellationToken ct = default);
    /// <summary>type = image | document | audio | video | sticker. Pass a mediaId (uploaded) or a public link.</summary>
    Task<WaApiResult> SendMediaAsync(string to, string type, string? mediaId, string? link, string? caption = null, string? fileName = null, string? replyTo = null, CancellationToken ct = default);
    Task<WaApiResult> SendButtonsAsync(string to, string body, IEnumerable<(string Id, string Title)> buttons, string? header = null, string? footer = null, CancellationToken ct = default);
    Task<WaApiResult> SendListAsync(string to, string body, string buttonText, IEnumerable<(string Title, IEnumerable<(string Id, string Title, string? Description)> Rows)> sections, string? header = null, string? footer = null, CancellationToken ct = default);
    Task<WaApiResult> SendCtaUrlAsync(string to, string body, string buttonText, string url, string? header = null, string? footer = null, CancellationToken ct = default);
    Task<WaApiResult> SendLocationAsync(string to, double latitude, double longitude, string? name = null, string? address = null, CancellationToken ct = default);
    Task<WaApiResult> SendContactAsync(string to, string formattedName, string phone, string? email = null, CancellationToken ct = default);
    Task<WaApiResult> SendReactionAsync(string to, string messageId, string emoji, CancellationToken ct = default);
    Task<WaApiResult> MarkReadAsync(string messageId, bool typing = false, CancellationToken ct = default);

    Task<WaApiResult> UploadMediaAsync(byte[] data, string mime, string fileName, CancellationToken ct = default);
    Task<WaApiResult> GetMediaAsync(string mediaId, CancellationToken ct = default);
    Task<(byte[] Data, string Mime)?> DownloadMediaAsync(string mediaId, CancellationToken ct = default);
    Task<WaApiResult> DeleteMediaAsync(string mediaId, CancellationToken ct = default);

    Task<WaApiResult> ListTemplatesAsync(int limit = 200, CancellationToken ct = default);
    Task<WaApiResult> CreateTemplateAsync(object template, CancellationToken ct = default);
    Task<WaApiResult> DeleteTemplateAsync(string name, string? id = null, CancellationToken ct = default);
    /// <summary>Resumable Upload API → a header_handle for template examples (document / image headers). Needs WhatsApp:AppId.</summary>
    Task<(string? Handle, string? Error)> UploadTemplateSampleAsync(byte[] data, string mime, string fileName, CancellationToken ct = default);
    /// <summary>Resumable upload (needs AppId) → file handle, e.g. for the profile photo.</summary>
    Task<(string? Handle, string? Error)> UploadFileHandleAsync(byte[] data, string mime, string fileName, CancellationToken ct = default);

    Task<WaApiResult> GetPhoneNumberAsync(CancellationToken ct = default);
    Task<WaApiResult> ListPhoneNumbersAsync(CancellationToken ct = default);
    Task<WaApiResult> RegisterNumberAsync(string pin, CancellationToken ct = default);
    Task<WaApiResult> DeregisterNumberAsync(CancellationToken ct = default);
    Task<WaApiResult> SetTwoStepPinAsync(string pin, CancellationToken ct = default);

    Task<WaApiResult> GetBusinessProfileAsync(CancellationToken ct = default);
    Task<WaApiResult> UpdateBusinessProfileAsync(object profile, CancellationToken ct = default);

    Task<WaApiResult> ListQrCodesAsync(CancellationToken ct = default);
    Task<WaApiResult> CreateQrCodeAsync(string prefilledMessage, CancellationToken ct = default);
    Task<WaApiResult> DeleteQrCodeAsync(string code, CancellationToken ct = default);

    Task<WaApiResult> SubscribeAppAsync(CancellationToken ct = default);
    Task<WaApiResult> ListSubscribedAppsAsync(CancellationToken ct = default);
}

public sealed class WhatsAppCloudApi : IWhatsAppCloudApi
{
    private readonly HttpClient _http;
    private readonly ILogger<WhatsAppCloudApi> _log;
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    public WhatsAppCloudApi(HttpClient http, IConfiguration config, ILogger<WhatsAppCloudApi> log)
    {
        _http = http;
        _log = log;
        Options = config.GetSection("WhatsApp").Get<WhatsAppOptions>() ?? new WhatsAppOptions();
    }

    public WhatsAppOptions Options { get; }

    public IReadOnlyList<string> MissingSettings
    {
        get
        {
            var m = new List<string>();
            if (!Options.Enabled) m.Add("WhatsApp:Enabled (must be true)");
            if (WhatsAppOptions.Missing(Options.AccessToken)) m.Add("WhatsApp:AccessToken");
            if (WhatsAppOptions.Missing(Options.PhoneNumberId)) m.Add("WhatsApp:PhoneNumberId");
            if (WhatsAppOptions.Missing(Options.BusinessAccountId)) m.Add("WhatsApp:BusinessAccountId");
            if (WhatsAppOptions.Missing(Options.AppSecret)) m.Add("WhatsApp:AppSecret");
            if (WhatsAppOptions.Missing(Options.VerifyToken)) m.Add("WhatsApp:VerifyToken");
            if (WhatsAppOptions.Missing(Options.AppId)) m.Add("WhatsApp:AppId (only for the invoice PDF template)");
            return m;
        }
    }

    public bool IsConfigured => Options.Enabled && !WhatsAppOptions.Missing(Options.AccessToken) && !WhatsAppOptions.Missing(Options.PhoneNumberId);
    public bool CanManage => IsConfigured && !WhatsAppOptions.Missing(Options.BusinessAccountId);

    private string Base => $"{Options.GraphBaseUrl.TrimEnd('/')}/{Options.ApiVersion}";
    private string Phone => Options.PhoneNumberId!;
    private string Waba => Options.BusinessAccountId!;

    // ── Messages ──────────────────────────────────────────────────────────────
    public Task<WaApiResult> SendAsync(string to, string type, object content, string? replyTo = null, CancellationToken ct = default)
    {
        var payload = new JsonObject
        {
            ["messaging_product"] = "whatsapp",
            ["recipient_type"] = "individual",
            ["to"] = to,
            ["type"] = type,
            [type] = JsonSerializer.SerializeToNode(content, Json),
        };
        if (!string.IsNullOrWhiteSpace(replyTo)) payload["context"] = new JsonObject { ["message_id"] = replyTo };
        return Call(HttpMethod.Post, $"{Base}/{Phone}/messages", payload, ct);
    }

    public Task<WaApiResult> SendTextAsync(string to, string body, bool previewUrl = true, string? replyTo = null, CancellationToken ct = default) =>
        SendAsync(to, "text", new { preview_url = previewUrl, body = Clip(body, 4096) }, replyTo, ct);

    public Task<WaApiResult> SendTemplateAsync(string to, string name, string language, IEnumerable<object>? components = null, CancellationToken ct = default)
    {
        var list = components?.ToList();
        return SendAsync(to, "template", new
        {
            name,
            language = new { code = language },
            components = list is { Count: > 0 } ? list : null,
        }, null, ct);
    }

    public Task<WaApiResult> SendMediaAsync(string to, string type, string? mediaId, string? link, string? caption = null, string? fileName = null, string? replyTo = null, CancellationToken ct = default)
    {
        var o = new JsonObject();
        if (!string.IsNullOrWhiteSpace(mediaId)) o["id"] = mediaId; else o["link"] = link;
        // captions are allowed on image / video / document; filenames only on document
        if (!string.IsNullOrWhiteSpace(caption) && type is "image" or "video" or "document") o["caption"] = Clip(caption, 1024);
        if (!string.IsNullOrWhiteSpace(fileName) && type == "document") o["filename"] = fileName;
        return SendAsync(to, type, o, replyTo, ct);
    }

    public Task<WaApiResult> SendButtonsAsync(string to, string body, IEnumerable<(string Id, string Title)> buttons, string? header = null, string? footer = null, CancellationToken ct = default) =>
        SendAsync(to, "interactive", new
        {
            type = "button",
            header = header == null ? null : new { type = "text", text = Clip(header, 60) },
            body = new { text = Clip(body, 1024) },
            footer = footer == null ? null : new { text = Clip(footer, 60) },
            action = new { buttons = buttons.Take(3).Select(b => new { type = "reply", reply = new { id = Clip(b.Id, 256), title = Clip(b.Title, 20) } }).ToList() },
        }, null, ct);

    public Task<WaApiResult> SendListAsync(string to, string body, string buttonText, IEnumerable<(string Title, IEnumerable<(string Id, string Title, string? Description)> Rows)> sections, string? header = null, string? footer = null, CancellationToken ct = default) =>
        SendAsync(to, "interactive", new
        {
            type = "list",
            header = header == null ? null : new { type = "text", text = Clip(header, 60) },
            body = new { text = Clip(body, 4096) },
            footer = footer == null ? null : new { text = Clip(footer, 60) },
            action = new
            {
                button = Clip(buttonText, 20),
                sections = sections.Take(10).Select(s => new
                {
                    title = Clip(s.Title, 24),
                    rows = s.Rows.Take(10).Select(r => new { id = Clip(r.Id, 200), title = Clip(r.Title, 24), description = r.Description == null ? null : Clip(r.Description, 72) }).ToList(),
                }).ToList(),
            },
        }, null, ct);

    public Task<WaApiResult> SendCtaUrlAsync(string to, string body, string buttonText, string url, string? header = null, string? footer = null, CancellationToken ct = default) =>
        SendAsync(to, "interactive", new
        {
            type = "cta_url",
            header = header == null ? null : new { type = "text", text = Clip(header, 60) },
            body = new { text = Clip(body, 1024) },
            footer = footer == null ? null : new { text = Clip(footer, 60) },
            action = new { name = "cta_url", parameters = new { display_text = Clip(buttonText, 20), url } },
        }, null, ct);

    public Task<WaApiResult> SendLocationAsync(string to, double latitude, double longitude, string? name = null, string? address = null, CancellationToken ct = default) =>
        SendAsync(to, "location", new { latitude, longitude, name, address }, null, ct);

    public Task<WaApiResult> SendContactAsync(string to, string formattedName, string phone, string? email = null, CancellationToken ct = default)
    {
        var payload = new JsonObject
        {
            ["messaging_product"] = "whatsapp",
            ["to"] = to,
            ["type"] = "contacts",
            ["contacts"] = JsonSerializer.SerializeToNode(new[]
            {
                new
                {
                    name = new { formatted_name = formattedName, first_name = formattedName },
                    phones = new[] { new { phone, type = "WORK" } },
                    emails = email == null ? null : new[] { new { email, type = "WORK" } },
                },
            }, Json),
        };
        return Call(HttpMethod.Post, $"{Base}/{Phone}/messages", payload, ct);
    }

    public Task<WaApiResult> SendReactionAsync(string to, string messageId, string emoji, CancellationToken ct = default) =>
        SendAsync(to, "reaction", new { message_id = messageId, emoji }, null, ct);

    public Task<WaApiResult> MarkReadAsync(string messageId, bool typing = false, CancellationToken ct = default) =>
        Call(HttpMethod.Post, $"{Base}/{Phone}/messages", new
        {
            messaging_product = "whatsapp",
            status = "read",
            message_id = messageId,
            typing_indicator = typing ? new { type = "text" } : null,
        }, ct);

    // ── Media ─────────────────────────────────────────────────────────────────
    public async Task<WaApiResult> UploadMediaAsync(byte[] data, string mime, string fileName, CancellationToken ct = default)
    {
        if (!IsConfigured) return NotConfigured();
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("whatsapp"), "messaging_product");
        form.Add(new StringContent(mime), "type");
        var file = new ByteArrayContent(data);
        file.Headers.ContentType = new MediaTypeHeaderValue(mime);
        form.Add(file, "file", fileName);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{Base}/{Phone}/media") { Content = form };
        return await Send(req, ct);
    }

    public Task<WaApiResult> GetMediaAsync(string mediaId, CancellationToken ct = default) =>
        Call(HttpMethod.Get, $"{Base}/{Uri.EscapeDataString(mediaId)}?phone_number_id={Phone}", null, ct);

    public async Task<(byte[] Data, string Mime)?> DownloadMediaAsync(string mediaId, CancellationToken ct = default)
    {
        var info = await GetMediaAsync(mediaId, ct);
        var url = info.Json?["url"]?.GetValue<string>();
        if (!info.Ok || string.IsNullOrWhiteSpace(url)) return null;
        // Media URLs are only served to the token holder (and expire after ~5 minutes).
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Options.AccessToken);
        try
        {
            using var res = await _http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return null;
            var bytes = await res.Content.ReadAsByteArrayAsync(ct);
            var mime = info.Json?["mime_type"]?.GetValue<string>() ?? res.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
            return (bytes, mime);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _log.LogWarning(ex, "WhatsApp media {MediaId} download failed", mediaId);
            return null;
        }
    }

    public Task<WaApiResult> DeleteMediaAsync(string mediaId, CancellationToken ct = default) =>
        Call(HttpMethod.Delete, $"{Base}/{Uri.EscapeDataString(mediaId)}?phone_number_id={Phone}", null, ct);

    // ── Templates ─────────────────────────────────────────────────────────────
    public Task<WaApiResult> ListTemplatesAsync(int limit = 200, CancellationToken ct = default) =>
        CanManage ? Call(HttpMethod.Get, $"{Base}/{Waba}/message_templates?limit={limit}&fields=id,name,status,category,language,components,quality_score,rejected_reason", null, ct)
                  : Task.FromResult(NotConfigured(true));

    public Task<WaApiResult> CreateTemplateAsync(object template, CancellationToken ct = default) =>
        CanManage ? Call(HttpMethod.Post, $"{Base}/{Waba}/message_templates", template, ct) : Task.FromResult(NotConfigured(true));

    public Task<WaApiResult> DeleteTemplateAsync(string name, string? id = null, CancellationToken ct = default) =>
        CanManage ? Call(HttpMethod.Delete, $"{Base}/{Waba}/message_templates?name={Uri.EscapeDataString(name)}" + (id == null ? "" : $"&hsm_id={Uri.EscapeDataString(id)}"), null, ct)
                  : Task.FromResult(NotConfigured(true));

    public Task<(string? Handle, string? Error)> UploadTemplateSampleAsync(byte[] data, string mime, string fileName, CancellationToken ct = default)
    {
        if (IsConfigured && WhatsAppOptions.Missing(Options.AppId))
            return Task.FromResult<(string?, string?)>((null, "WhatsApp:AppId is not set — it is needed to upload the sample PDF for the invoice template."));
        return UploadFileHandleAsync(data, mime, fileName, ct);
    }

    public async Task<(string? Handle, string? Error)> UploadFileHandleAsync(byte[] data, string mime, string fileName, CancellationToken ct = default)
    {
        if (!IsConfigured) return (null, NotConfigured().Error);
        if (WhatsAppOptions.Missing(Options.AppId)) return (null, "WhatsApp:AppId is not set — it is needed to upload files to Meta.");
        var start = await Call(HttpMethod.Post,
            $"{Base}/{Options.AppId}/uploads?file_name={Uri.EscapeDataString(fileName)}&file_length={data.Length}&file_type={Uri.EscapeDataString(mime)}", null, ct);
        if (!start.Ok || start.Id == null) return (null, start.Error ?? "Upload session could not be started");
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{Base}/{start.Id}") { Content = new ByteArrayContent(data) };
        req.Headers.TryAddWithoutValidation("Authorization", "OAuth " + Options.AccessToken);
        req.Headers.TryAddWithoutValidation("file_offset", "0");
        try
        {
            using var res = await _http.SendAsync(req, ct);
            var text = await res.Content.ReadAsStringAsync(ct);
            var h = res.IsSuccessStatusCode ? JsonNode.Parse(text)?["h"]?.GetValue<string>() : null;
            return h != null ? (h, null) : (null, $"Upload to Meta failed (HTTP {(int)res.StatusCode})");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return (null, "Upload to Meta failed: " + ex.Message);
        }
    }

    // ── Phone number ──────────────────────────────────────────────────────────
    public Task<WaApiResult> GetPhoneNumberAsync(CancellationToken ct = default) =>
        Call(HttpMethod.Get, $"{Base}/{Phone}?fields=id,display_phone_number,verified_name,code_verification_status,quality_rating,messaging_limit_tier,name_status,platform_type,throughput,status", null, ct);

    public Task<WaApiResult> ListPhoneNumbersAsync(CancellationToken ct = default) =>
        CanManage ? Call(HttpMethod.Get, $"{Base}/{Waba}/phone_numbers?fields=id,display_phone_number,verified_name,quality_rating,status", null, ct) : Task.FromResult(NotConfigured(true));

    public Task<WaApiResult> RegisterNumberAsync(string pin, CancellationToken ct = default) =>
        Call(HttpMethod.Post, $"{Base}/{Phone}/register", new { messaging_product = "whatsapp", pin }, ct);

    public Task<WaApiResult> DeregisterNumberAsync(CancellationToken ct = default) =>
        Call(HttpMethod.Post, $"{Base}/{Phone}/deregister", new { }, ct);

    public Task<WaApiResult> SetTwoStepPinAsync(string pin, CancellationToken ct = default) =>
        Call(HttpMethod.Post, $"{Base}/{Phone}", new { pin }, ct);

    // ── Business profile ──────────────────────────────────────────────────────
    public Task<WaApiResult> GetBusinessProfileAsync(CancellationToken ct = default) =>
        Call(HttpMethod.Get, $"{Base}/{Phone}/whatsapp_business_profile?fields=about,address,description,email,profile_picture_url,websites,vertical", null, ct);

    public Task<WaApiResult> UpdateBusinessProfileAsync(object profile, CancellationToken ct = default) =>
        Call(HttpMethod.Post, $"{Base}/{Phone}/whatsapp_business_profile", profile, ct);

    // ── QR codes ──────────────────────────────────────────────────────────────
    public Task<WaApiResult> ListQrCodesAsync(CancellationToken ct = default) =>
        Call(HttpMethod.Get, $"{Base}/{Phone}/message_qrdls?fields=code,prefilled_message,deep_link_url,qr_image_url.format(PNG)", null, ct);

    public Task<WaApiResult> CreateQrCodeAsync(string prefilledMessage, CancellationToken ct = default) =>
        Call(HttpMethod.Post, $"{Base}/{Phone}/message_qrdls", new { prefilled_message = prefilledMessage, generate_qr_image = "PNG" }, ct);

    public Task<WaApiResult> DeleteQrCodeAsync(string code, CancellationToken ct = default) =>
        Call(HttpMethod.Delete, $"{Base}/{Phone}/message_qrdls/{Uri.EscapeDataString(code)}", null, ct);

    // ── Webhook subscription ──────────────────────────────────────────────────
    public Task<WaApiResult> SubscribeAppAsync(CancellationToken ct = default) =>
        CanManage ? Call(HttpMethod.Post, $"{Base}/{Waba}/subscribed_apps", new { }, ct) : Task.FromResult(NotConfigured(true));

    public Task<WaApiResult> ListSubscribedAppsAsync(CancellationToken ct = default) =>
        CanManage ? Call(HttpMethod.Get, $"{Base}/{Waba}/subscribed_apps", null, ct) : Task.FromResult(NotConfigured(true));

    // ── Plumbing ──────────────────────────────────────────────────────────────
    private WaApiResult NotConfigured(bool manage = false) => new(false, 0, null,
        "WhatsApp is not configured. Missing: " + string.Join(", ", MissingSettings.Where(m => manage || m.Contains("Enabled") || m.Contains("AccessToken") || m.Contains("PhoneNumberId"))),
        0, SendOutcomeKind.ChannelBlocked, TimeSpan.FromMinutes(5));

    private async Task<WaApiResult> Call(HttpMethod method, string url, object? body, CancellationToken ct)
    {
        if (!IsConfigured) return NotConfigured();
        using var req = new HttpRequestMessage(method, url);
        // Serialised up front so the request carries a Content-Length (no chunked upload).
        if (body != null) req.Content = new StringContent(JsonSerializer.Serialize(body, body.GetType(), Json), System.Text.Encoding.UTF8, "application/json");
        return await Send(req, ct);
    }

    private async Task<WaApiResult> Send(HttpRequestMessage req, CancellationToken ct)
    {
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Options.AccessToken);
        try
        {
            using var res = await _http.SendAsync(req, ct);
            var text = await res.Content.ReadAsStringAsync(ct);
            JsonNode? json = null;
            try { json = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text); } catch (JsonException) { }
            if (res.IsSuccessStatusCode) return new WaApiResult(true, (int)res.StatusCode, json, null, 0, SendOutcomeKind.Sent);
            return Classify(res.StatusCode, json);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new WaApiResult(false, 0, null, "WhatsApp API timed out", 0, SendOutcomeKind.Transient);
        }
        catch (HttpRequestException ex)
        {
            return new WaApiResult(false, 0, null, "Network error: " + ex.Message, 0, SendOutcomeKind.Transient);
        }
        catch (Polly.ExecutionRejectedException ex)   // timeout or open circuit breaker
        {
            return new WaApiResult(false, 0, null, ex is Polly.CircuitBreaker.BrokenCircuitException ? "WhatsApp API unavailable (circuit open)" : "WhatsApp API timed out", 0, SendOutcomeKind.Transient);
        }
    }

    /// <summary>Meta error codes: https://developers.facebook.com/docs/whatsapp/cloud-api/support/error-codes</summary>
    private WaApiResult Classify(HttpStatusCode status, JsonNode? json)
    {
        var e = json?["error"];
        var code = 0;
        try { code = e?["code"]?.GetValue<int>() ?? 0; } catch (Exception) { }
        var detail = e?["error_data"]?["details"]?.GetValue<string>();
        var msg = e?["error_user_msg"]?.GetValue<string>() ?? detail ?? e?["message"]?.GetValue<string>() ?? $"HTTP {(int)status}";
        msg = code > 0 ? $"({code}) {msg}" : msg;
        _log.LogWarning("WhatsApp API rejected the call: {Error}", msg);

        (SendOutcomeKind Kind, TimeSpan? Pause) r = code switch
        {
            190 or 10 or 200 or 131031 or 131005 or 368 => (SendOutcomeKind.ChannelBlocked, TimeSpan.FromHours(6)),
            4 or 80007 or 130429 or 131048 => (SendOutcomeKind.ChannelBlocked, TimeSpan.FromHours(1)),
            131056 or 131000 or 131016 or 133004 or 1 or 2 => (SendOutcomeKind.Transient, null),
            _ when (int)status == 429 => (SendOutcomeKind.ChannelBlocked, TimeSpan.FromMinutes(30)),
            _ when (int)status >= 500 => (SendOutcomeKind.Transient, null),
            _ => (SendOutcomeKind.Permanent, (TimeSpan?)null),
        };
        return new WaApiResult(false, (int)status, json, Clip(msg, 1000), code, r.Kind, r.Pause);
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max];
}
