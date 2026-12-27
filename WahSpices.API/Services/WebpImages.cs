using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Processing;

namespace WahSpices.API.Services;

/// <summary>
/// WebP copies of every public JPG / PNG under wwwroot/uploads, for faster page loads (typically 60–85 % smaller).
///
/// The original file and its URL never change — databases, e-mails (Outlook can't show WebP) and old links keep
/// working. UploadsGuardMiddleware serves <c>name.webp</c> in place of <c>name.png</c> / <c>name.jpg</c> when the
/// browser's Accept header includes image/webp (with Vary: Accept).
///   • new uploads: FileUploadService writes the sibling right after saving;
///   • existing files: <see cref="WebpBackfillService"/> converts whatever is missing, one file at a time, after start-up.
/// </summary>
public static class WebpImages
{
    public const int MaxDimension = 2000;   // nothing on the site is shown larger; huge phone photos are scaled down
    private static readonly SemaphoreSlim Gate = new(1, 1);   // image decode is memory-heavy: one at a time
    private static readonly HashSet<string> Convertible = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png" };

    public static bool IsConvertible(string path) => Convertible.Contains(Path.GetExtension(path));

    public static string SiblingPath(string path) => Path.ChangeExtension(path, ".webp");

    /// <summary>Creates name.webp next to name.jpg/png. Keeps the original when the WebP wouldn't be smaller.</summary>
    public static async Task<bool> WriteSiblingAsync(string fullPath, ILogger log, CancellationToken ct = default)
    {
        if (!IsConvertible(fullPath) || !File.Exists(fullPath)) return false;
        var target = SiblingPath(fullPath);
        if (File.Exists(target)) return true;

        await Gate.WaitAsync(ct);
        var tmp = target + ".tmp";
        try
        {
            using (var image = await Image.LoadAsync(fullPath, ct))
            {
                image.Mutate(x =>
                {
                    x.AutoOrient();
                    if (image.Width > MaxDimension || image.Height > MaxDimension)
                        x.Resize(new ResizeOptions { Mode = ResizeMode.Max, Size = new Size(MaxDimension, MaxDimension) });
                });
                image.Metadata.ExifProfile = null;   // no GPS / camera data in public files
                image.Metadata.XmpProfile = null;
                await image.SaveAsWebpAsync(tmp, new WebpEncoder
                {
                    FileFormat = WebpFileFormatType.Lossy,
                    Quality = 80,
                    Method = WebpEncodingMethod.Level4,
                    TransparentColorMode = WebpTransparentColorMode.Preserve,
                }, ct);
            }
            if (new FileInfo(tmp).Length >= new FileInfo(fullPath).Length)
            {
                File.Delete(tmp);   // already tiny — not worth serving a second format
                return false;
            }
            File.Move(tmp, target, overwrite: true);
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            log.LogWarning(ex, "WebP conversion failed for {File}", Path.GetFileName(fullPath));
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* ignore */ }
            return false;
        }
        finally { Gate.Release(); }
    }
}

/// <summary>Converts existing uploads that have no WebP copy yet (runs once, shortly after start-up, low priority).</summary>
public sealed class WebpBackfillService(IWebHostEnvironment env, IConfiguration config, ILogger<WebpBackfillService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!config.GetValue("Images:WebpBackfill", true)) return;
        try { await Task.Delay(TimeSpan.FromSeconds(45), stop); } catch (OperationCanceledException) { return; }

        var root = Path.Combine(env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot"), "uploads");
        if (!Directory.Exists(root)) return;
        int made = 0, skipped = 0;
        long before = 0, after = 0;
        foreach (var file in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
        {
            if (stop.IsCancellationRequested) return;
            if (!WebpImages.IsConvertible(file) || File.Exists(WebpImages.SiblingPath(file))) continue;
            try
            {
                if (await WebpImages.WriteSiblingAsync(file, log, stop))
                {
                    made++;
                    before += new FileInfo(file).Length;
                    after += new FileInfo(WebpImages.SiblingPath(file)).Length;
                }
                else skipped++;
                await Task.Delay(50, stop);   // stay out of the way of live requests
            }
            catch (OperationCanceledException) { return; }
        }
        if (made > 0 || skipped > 0)
            log.LogInformation("WebP backfill: {Made} image(s) converted ({Before:N0} KB → {After:N0} KB), {Skipped} kept as-is",
                made, before / 1024, after / 1024, skipped);
    }
}
