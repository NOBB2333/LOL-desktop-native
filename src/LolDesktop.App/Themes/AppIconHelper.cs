using System.Reflection;
using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.UI;

namespace LolDesktop.App.Shell;

public static class AppIconHelper
{
    private static readonly Lazy<Bitmap?> s_appBitmap = new(() => Load("LolDesktop.App.Assets.icon.png", "Assets/icon.png"));
    private static readonly Lazy<Bitmap?> s_markBitmap = new(() => Load("LolDesktop.App.Assets.lol-mark.png", "Assets/lol-mark.png"));
    private static readonly Lazy<Bitmap?> s_map11Bitmap = new(() => Load("LolDesktop.App.Assets.map11.png", "Assets/map11.png"));
    private static readonly Lazy<Bitmap?> s_clientLeague = new(() => Load("LolDesktop.App.Assets.client-league.png", "Assets/client-league.png"));
    private static readonly Lazy<Bitmap?> s_clientRiot = new(() => Load("LolDesktop.App.Assets.client-riot.png", "Assets/client-riot.png"));
    private static readonly Lazy<Bitmap?> s_clientWegame = new(() => Load("LolDesktop.App.Assets.client-wegame.png", "Assets/client-wegame.png"));

    private static readonly Lazy<ImageSource?> s_markSource = new(() => s_markBitmap.Value is { } b ? ImageSource.FromBitmap(b) : null);
    private static readonly Lazy<ImageSource?> s_map11Source = new(() => s_map11Bitmap.Value is { } b ? ImageSource.FromBitmap(b) : null);
    private static readonly Lazy<ImageSource?> s_leagueSource = new(() => s_clientLeague.Value is { } b ? ImageSource.FromBitmap(b) : null);
    private static readonly Lazy<ImageSource?> s_riotSource = new(() => s_clientRiot.Value is { } b ? ImageSource.FromBitmap(b) : null);
    private static readonly Lazy<ImageSource?> s_wegameSource = new(() => s_clientWegame.Value is { } b ? ImageSource.FromBitmap(b) : null);

    public static Bitmap? AppBitmap => s_appBitmap.Value;
    public static Bitmap? Map11Bitmap => s_map11Bitmap.Value;
    public static ImageSource? MarkImageSource => s_markSource.Value;
    public static ImageSource? Map11ImageSource => s_map11Source.Value;

    public static ImageSource? ClientIcon(string id) => id switch
    {
        "league-client" => s_leagueSource.Value,
        "riot-client" => s_riotSource.Value,
        "tcls" or "wegame-launcher" or "wegame" => s_wegameSource.Value,
        _ => s_markSource.Value
    };

    private static Bitmap? Load(string resourceName, string fallbackRelativePath)
    {
        try
        {
            Assembly asm = typeof(AppIconHelper).Assembly;
            using Stream? stream = asm.GetManifestResourceStream(resourceName);
            if (stream is not null)
            {
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                return PngCodec.Decode(ms.ToArray());
            }
            string diskPath = Path.Combine(AppContext.BaseDirectory, fallbackRelativePath);
            return File.Exists(diskPath) ? PngCodec.Decode(File.ReadAllBytes(diskPath)) : null;
        }
        catch { return null; }
    }
}
