using System.Collections.Concurrent;
using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Services;

namespace LolDesktop.App.Shell;

/// <summary>
/// Two-tier UI image cache: synchronous Peek() prevents placeholder flashing during list updates
/// and coalesces concurrent backend fetches into one in-flight task per asset key.
/// </summary>
public static class UiAssetCache
{
    private static readonly ConcurrentDictionary<string, ImageSource?> s_sources = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Bitmap?> s_bitmaps = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Task<ImageSource?>> s_inFlight = new(StringComparer.Ordinal);
    private static readonly HttpClient s_http = new() { Timeout = TimeSpan.FromSeconds(8) };

    public static string KeyFor(string kind, long id, string? path = null) =>
        !string.IsNullOrWhiteSpace(path) ? $"path:{path.Trim()}" : $"{kind}:{id}";

    public static ImageSource? PeekSource(string key) =>
        s_sources.TryGetValue(key, out ImageSource? src) ? src : null;

    public static Bitmap? PeekBitmap(string key) =>
        s_bitmaps.TryGetValue(key, out Bitmap? bmp) ? bmp : null;

    public static Task<ImageSource?> GetOrLoadAsync(ILolBackend backend, string kind, long id, string? path = null)
    {
        string key = KeyFor(kind, id, path);
        if (s_sources.TryGetValue(key, out ImageSource? existing))
            return Task.FromResult(existing);

        return s_inFlight.GetOrAdd(key, async _ =>
        {
            try
            {
                AssetPayload payload = await backend.GetAssetAsync(kind, id, path).ConfigureAwait(false);
                byte[] bytes = payload.Bytes;
                if (bytes.Length == 0 && !string.IsNullOrWhiteSpace(payload.FallbackUrl))
                {
                    try { bytes = await s_http.GetByteArrayAsync(payload.FallbackUrl).ConfigureAwait(false); }
                    catch { bytes = []; }
                }
                if (bytes.Length == 0) return null;

                Bitmap? bmp = TryDecode(bytes);
                if (bmp is null) return null;
                ImageSource src = ImageSource.FromBitmap(bmp);
                s_bitmaps[key] = bmp;
                s_sources[key] = src;
                return src;
            }
            catch
            {
                return null;
            }
            finally
            {
                s_inFlight.TryRemove(key, out Task<ImageSource?>? _);
            }
        });
    }

    private static Bitmap? TryDecode(byte[] bytes)
    {
        try { return ImageDecoder.Decode(bytes); }
        catch { return null; }
    }
}
