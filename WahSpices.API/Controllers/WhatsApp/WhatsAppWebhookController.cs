using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WahSpices.Infrastructure.Messaging;

namespace WahSpices.API.Controllers.WhatsApp;

/// <summary>
/// Meta WhatsApp webhook — set in Developer App → WhatsApp → Configuration:
///   Callback URL  https://www.wahspices.in/api/whatsapp/webhook
///   Verify token  the same value as WhatsApp:VerifyToken
///   Fields        messages (+ message_template_status_update)
/// GET  = Meta's one-time verification (echoes hub.challenge when the token matches).
/// POST = customer messages + delivery / read receipts. Every POST must carry a valid X-Hub-Signature-256
///        (HMAC-SHA256 of the raw body with WhatsApp:AppSecret); anything else is rejected.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/whatsapp/webhook")]
public class WhatsAppWebhookController(IWhatsAppCloudApi api, WhatsAppMessenger messenger, ILogger<WhatsAppWebhookController> log) : ControllerBase
{
    [HttpGet]
    public IActionResult Verify([FromQuery(Name = "hub.mode")] string? mode, [FromQuery(Name = "hub.verify_token")] string? token,
        [FromQuery(Name = "hub.challenge")] string? challenge)
    {
        var expected = api.Options.VerifyToken;
        if (mode == "subscribe" && !WhatsAppOptions.Missing(expected) && token != null && Same(token, expected!) && !string.IsNullOrEmpty(challenge))
            return Content(challenge, "text/plain");
        return StatusCode(403);
    }

    [HttpPost]
    [RequestSizeLimit(1024 * 1024)]
    public async Task<IActionResult> Receive(CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await Request.Body.CopyToAsync(ms, ct);
        var raw = ms.ToArray();

        var secret = api.Options.AppSecret;
        var header = Request.Headers["X-Hub-Signature-256"].FirstOrDefault();
        if (WhatsAppOptions.Missing(secret) || string.IsNullOrWhiteSpace(header) || !header.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase))
            return Unauthorized();
        var expected = "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret!), raw)).ToLowerInvariant();
        if (!Same(header.ToLowerInvariant(), expected)) return Unauthorized();

        JsonNode? body;
        try { body = JsonNode.Parse(raw); } catch (System.Text.Json.JsonException) { return BadRequest(); }
        if (body?["object"]?.GetValue<string>() != "whatsapp_business_account") return Ok();
        try
        {
            await messenger.ProcessWebhookAsync(body, ct);
        }
        catch (Exception ex)
        {
            // Answer 200 anyway: Meta retries failed deliveries for days and may disable the webhook.
            log.LogError(ex, "WhatsApp webhook could not be processed");
        }
        return Ok();
    }

    private static bool Same(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}
