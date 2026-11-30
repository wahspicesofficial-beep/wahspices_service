using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using WahSpices.Domain.Entities;
using WahSpices.Infrastructure.Data;

namespace WahSpices.Infrastructure.Messaging;

// ═══════════════════════════════════════════════════════════════════════════════
//  WhatsApp auto-reply: answers customers automatically when they message the
//  business number. Everything is edited in Admin → WhatsApp → Auto-reply and stored
//  as one JSON row (WaAutoReplySettings, Id = 1).
//
//  Order of rules for one incoming message:
//    1. a tap on one of our quick-reply buttons  → that button's answer
//    2. a keyword rule matches the text          → that rule's answer
//    3. outside office hours                     → away message (once per cooldown)
//    4. otherwise                                → welcome message (first message / after a gap)
//  Nothing is sent when auto-reply is off, the customer opted out (STOP), or a team
//  member replied in the chat within the last "pause" minutes (a human is talking).
//  All replies are free: they go inside the 24-hour window the customer just opened.
// ═══════════════════════════════════════════════════════════════════════════════

public sealed class WaAutoReplyConfig
{
    public bool Enabled { get; set; }
    /// <summary>Skip automation while a team member is chatting (minutes since their last reply). 0 = never pause.</summary>
    public int PauseAfterAgentMinutes { get; set; } = 30;
    public WaWelcomeConfig Welcome { get; set; } = new();
    public WaOfficeHoursConfig OfficeHours { get; set; } = new();
    public List<WaKeywordRule> Keywords { get; set; } = new();

    public static WaAutoReplyConfig Default() => new()
    {
        Enabled = false,
        Welcome = new WaWelcomeConfig
        {
            Enabled = true,
            Text = "Namaste {name} 🙏\n*WAH! Spices* mein aapka swagat hai!\n99.99% pure, freshly ground masale — free delivery ₹499 se upar.\n\nNeeche se chuniye ya apna sawaal likhiye, hamari team jaldi reply karegi.",
            Trigger = "gap", GapHours = 24, ButtonMode = "reply",
            Buttons = new()
            {
                new() { Title = "🛒 Order karna hai", Reply = "Aap seedha website se order kar sakte hain 👉 https://www.wahspices.in/products\nYa yahin product ka naam aur quantity likh dijiye, hum order bana denge." },
                new() { Title = "📦 Order track karo", Reply = "Apna order number (jaise WAH-12345) yahan bhejiye, hum status bata denge.\nYa yahan check kijiye 👉 https://www.wahspices.in/track-order" },
                new() { Title = "📞 Baat karni hai", Reply = "Zaroor! Apna sawaal yahan likhiye, hamari team jaldi aapse baat karegi. 🙏" },
            },
            UrlTitle = "Shop now", Url = "https://www.wahspices.in",
        },
        OfficeHours = new WaOfficeHoursConfig
        {
            Enabled = false, Days = new() { 1, 2, 3, 4, 5, 6 }, Open = "10:00", Close = "19:00", GapHours = 12,
            AwayText = "Namaste {name} 🙏 Abhi hamara office band hai (Mon–Sat, 10 AM – 7 PM).\nAapka message mil gaya hai — hum kal subah jaldi reply karenge.\nTab tak aap https://www.wahspices.in par order kar sakte hain.",
        },
        Keywords = new()
        {
            new() { Enabled = true, Words = "price, rate, kitne ka, price list", Match = "contains", Reply = "Saare products aur prices yahan dekhiye 👉 https://www.wahspices.in/products\n₹499 se upar free delivery! 🚚" },
            new() { Enabled = true, Words = "track, status, kab aayega, where is my order", Match = "contains", Reply = "Apna order number (jaise WAH-12345) bhejiye, hum status bata denge.\nYa yahan check kijiye 👉 https://www.wahspices.in/track-order" },
        },
    };
}

public sealed class WaWelcomeConfig
{
    public bool Enabled { get; set; } = true;
    public string Text { get; set; } = "";
    /// <summary>"first" = only the very first message ever; "gap" = again when the chat was quiet for GapHours.</summary>
    public string Trigger { get; set; } = "gap";
    public int GapHours { get; set; } = 24;
    /// <summary>"none" | "reply" (up to 3 quick-reply buttons) | "url" (one website button).</summary>
    public string ButtonMode { get; set; } = "none";
    public List<WaQuickButton> Buttons { get; set; } = new();
    public string UrlTitle { get; set; } = "";
    public string Url { get; set; } = "";
}

public sealed class WaQuickButton
{
    public string Title { get; set; } = "";
    public string Reply { get; set; } = "";
}

public sealed class WaOfficeHoursConfig
{
    public bool Enabled { get; set; }
    /// <summary>Open days, 0 = Sunday … 6 = Saturday (India time).</summary>
    public List<int> Days { get; set; } = new();
    public string Open { get; set; } = "10:00";
    public string Close { get; set; } = "19:00";
    public string AwayText { get; set; } = "";
    /// <summary>Send the away message at most once per this many hours to the same customer.</summary>
    public int GapHours { get; set; } = 12;
}

public sealed class WaKeywordRule
{
    public bool Enabled { get; set; } = true;
    /// <summary>Comma-separated words or phrases (case-insensitive).</summary>
    public string Words { get; set; } = "";
    /// <summary>"contains" (anywhere in the message) or "exact" (the whole message).</summary>
    public string Match { get; set; } = "contains";
    public string Reply { get; set; } = "";
}

public static class WaAutoReply
{
    public const string SentBy = "Auto-reply";
    public const string ButtonPrefix = "auto_btn_";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan Ist = TimeSpan.FromMinutes(330);   // India has no DST
    private static readonly Regex Hhmm = new(@"^([01]\d|2[0-3]):[0-5]\d$");

    public static async Task<WaAutoReplyConfig> LoadAsync(AppDbContext db, CancellationToken ct = default)
    {
        var row = await db.WaAutoReplySettings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1, ct);
        if (row == null) return WaAutoReplyConfig.Default();
        try { return JsonSerializer.Deserialize<WaAutoReplyConfig>(row.ConfigJson, Json) ?? WaAutoReplyConfig.Default(); }
        catch (JsonException) { return WaAutoReplyConfig.Default(); }
    }

    public static async Task SaveAsync(AppDbContext db, WaAutoReplyConfig cfg, string? by, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(Normalize(cfg), Json);
        var row = await db.WaAutoReplySettings.FirstOrDefaultAsync(x => x.Id == 1, ct);
        if (row == null) db.WaAutoReplySettings.Add(new WaAutoReplySetting { Id = 1, ConfigJson = json, CreatedBy = by });
        else { row.ConfigJson = json; row.UpdatedAt = DateTime.UtcNow; row.UpdatedBy = by; }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Trims text and drops empty buttons / rules so what is saved is exactly what runs.</summary>
    public static WaAutoReplyConfig Normalize(WaAutoReplyConfig c)
    {
        c.Welcome ??= new(); c.OfficeHours ??= new(); c.Keywords ??= new();
        c.Welcome.Text = (c.Welcome.Text ?? "").Trim();
        c.Welcome.Buttons = (c.Welcome.Buttons ?? new()).Select(b => new WaQuickButton { Title = (b.Title ?? "").Trim(), Reply = (b.Reply ?? "").Trim() })
            .Where(b => b.Title.Length > 0).ToList();
        c.Welcome.UrlTitle = (c.Welcome.UrlTitle ?? "").Trim();
        c.Welcome.Url = (c.Welcome.Url ?? "").Trim();
        c.OfficeHours.AwayText = (c.OfficeHours.AwayText ?? "").Trim();
        c.OfficeHours.Days = (c.OfficeHours.Days ?? new()).Where(d => d is >= 0 and <= 6).Distinct().OrderBy(d => d).ToList();
        c.Keywords = c.Keywords.Select(k => new WaKeywordRule { Enabled = k.Enabled, Words = (k.Words ?? "").Trim(), Match = k.Match == "exact" ? "exact" : "contains", Reply = (k.Reply ?? "").Trim() })
            .Where(k => k.Words.Length > 0 || k.Reply.Length > 0).ToList();
        return c;
    }

    /// <summary>Returns an error message, or null when the config can be saved.</summary>
    public static string? Validate(WaAutoReplyConfig c)
    {
        if (c.PauseAfterAgentMinutes is < 0 or > 1440) return "Pause after a team reply must be between 0 and 1440 minutes.";
        var w = c.Welcome;
        if (w.Trigger is not ("first" or "gap")) return "Choose when the welcome message is sent.";
        if (w.GapHours is < 1 or > 720) return "Welcome gap must be between 1 and 720 hours.";
        if (w.Enabled && w.Text.Length == 0) return "Write the welcome message.";
        if (w.Text.Length > 1024) return "The welcome message can be at most 1024 characters.";
        if (w.ButtonMode is not ("none" or "reply" or "url")) return "Choose a button type.";
        if (w.ButtonMode == "reply")
        {
            if (w.Buttons.Count is < 1 or > 3) return "Add 1 to 3 quick-reply buttons.";
            if (w.Buttons.Any(b => b.Title.Length > 20)) return "Button names can be at most 20 characters.";
            if (w.Buttons.Select(b => b.Title.ToLowerInvariant()).Distinct().Count() != w.Buttons.Count) return "Button names must be different.";
            if (w.Buttons.Any(b => b.Reply.Length == 0)) return "Write the answer for every button.";
            if (w.Buttons.Any(b => b.Reply.Length > 4096)) return "A button answer can be at most 4096 characters.";
        }
        if (w.ButtonMode == "url")
        {
            if (w.UrlTitle.Length is < 1 or > 20) return "The website button name must be 1–20 characters.";
            if (!Uri.TryCreate(w.Url, UriKind.Absolute, out var u) || u.Scheme != "https") return "The website link must start with https://";
        }
        var o = c.OfficeHours;
        if (!Hhmm.IsMatch(o.Open ?? "") || !Hhmm.IsMatch(o.Close ?? "")) return "Office hours must look like 10:00 and 19:00.";
        if (o.Open == o.Close) return "Opening and closing time can't be the same.";
        if (o.GapHours is < 1 or > 168) return "Away message gap must be between 1 and 168 hours.";
        if (o.Enabled && o.Days.Count == 0) return "Pick at least one working day.";
        if (o.Enabled && o.AwayText.Length == 0) return "Write the away message.";
        if (o.AwayText.Length > 4096) return "The away message can be at most 4096 characters.";
        if (c.Keywords.Count > 30) return "You can have at most 30 keyword replies.";
        for (var i = 0; i < c.Keywords.Count; i++)
        {
            var k = c.Keywords[i];
            if (Words(k.Words).Count == 0) return $"Keyword reply {i + 1}: add at least one word.";
            if (k.Reply.Length == 0) return $"Keyword reply {i + 1}: write the answer.";
            if (k.Reply.Length > 4096) return $"Keyword reply {i + 1}: the answer can be at most 4096 characters.";
        }
        return null;
    }

    public static List<string> Words(string? s) =>
        (s ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => x.ToLowerInvariant()).Where(x => x.Length > 0).Distinct().ToList();

    public static bool IsOpen(WaOfficeHoursConfig o, DateTime utcNow)
    {
        if (!o.Enabled) return true;
        var local = utcNow + Ist;
        var now = local.TimeOfDay;
        var open = TimeSpan.Parse(o.Open); var close = TimeSpan.Parse(o.Close);
        if (open < close) return o.Days.Contains((int)local.DayOfWeek) && now >= open && now < close;
        // Overnight shift (e.g. 20:00 – 02:00): after midnight counts for the previous day.
        if (now >= open) return o.Days.Contains((int)local.DayOfWeek);
        if (now < close) return o.Days.Contains(((int)local.DayOfWeek + 6) % 7);
        return false;
    }

    public static string Fill(string text, WaContact c)
    {
        var first = (c.ProfileName ?? "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        var s = text.Replace("{name}", first, StringComparison.OrdinalIgnoreCase);
        // Unknown name: "Hi {name}, …" → "Hi, …" and "Namaste {name} 🙏" → "Namaste 🙏".
        s = Regex.Replace(s, @"[ \t]+([,!.?])", "$1");
        return Regex.Replace(s, @"[ \t]{2,}", " ");
    }

    public static WaKeywordRule? MatchKeyword(WaAutoReplyConfig c, string? text)
    {
        var t = (text ?? "").Trim().ToLowerInvariant();
        if (t.Length == 0) return null;
        foreach (var k in c.Keywords.Where(k => k.Enabled))
        foreach (var w in Words(k.Words))
            if (k.Match == "exact" ? t == w : ContainsWord(t, w)) return k;
        return null;
    }

    // "rate" must not fire inside "separate": match on word boundaries (works for Hindi/Gujarati too).
    private static bool ContainsWord(string text, string word) =>
        Regex.IsMatch(text, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(word)}(?![\p{{L}}\p{{N}}])");
}
