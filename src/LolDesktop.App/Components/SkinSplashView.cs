using AwAUI;
using AwAUI.Graphics;
using AwAUI.Graphics.Text;
using AwAUI.Text;
using AwAUI.UI;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// GPU-rendered widescreen champion skin splash art view with true aspect-fill (cover) crop
/// biased toward the upper-center portrait area, rounded-corner clipping, optional bottom dark
/// scrim for overlay text legibility, and graceful fallback when loading or offline.
/// </summary>
public sealed partial class SkinSplashView : Component
{
    public ILolBackend? Backend { get; set; }
    public int ChampionId { get; set; }
    public string? SplashPath { get; set; }
    public string Label { get; set; } = "";
    public float CornerRadius { get; set; } = 6f;
    public float FocusY { get; set; } = 0.22f;
    public bool ShowScrim { get; set; }
    public bool IsDark { get; set; }
    public string Class { get; set; } = "lol-skin-splash-surface";

    protected override bool PropsEqual(Component other) => other is SkinSplashView o
        && ReferenceEquals(Backend, o.Backend)
        && ChampionId == o.ChampionId
        && string.Equals(SplashPath, o.SplashPath, StringComparison.Ordinal)
        && string.Equals(Label, o.Label, StringComparison.Ordinal)
        && Math.Abs(CornerRadius - o.CornerRadius) < 0.05f
        && Math.Abs(FocusY - o.FocusY) < 0.01f
        && ShowScrim == o.ShowScrim
        && IsDark == o.IsDark
        && string.Equals(Class, o.Class, StringComparison.Ordinal);

    protected override void AdoptProps(Component other)
    {
        var o = (SkinSplashView)other;
        Backend = o.Backend;
        ChampionId = o.ChampionId;
        SplashPath = o.SplashPath;
        Label = o.Label;
        CornerRadius = o.CornerRadius;
        FocusY = o.FocusY;
        ShowScrim = o.ShowScrim;
        IsDark = o.IsDark;
        Class = o.Class;
        TriggerLoad();
    }

    private readonly State<int> _epoch = new(0);
    private readonly State<bool> _failed = new(false);
    private ILolBackend? _loadedBackend;
    private string _loadedKey = "";
    private int _gen;
    private bool _mounted;

    protected override void OnMount()
    {
        _mounted = true;
        TriggerLoad();
    }

    protected override void OnUnmount() => _mounted = false;

    private string CurrentKey() =>
        Backend is not null && !string.IsNullOrWhiteSpace(SplashPath)
            ? UiAssetCache.KeyFor("champion", ChampionId, SplashPath)
            : "";

    private void TriggerLoad()
    {
        string key = CurrentKey();
        if (Backend is null || key.Length == 0)
        {
            _gen++;
            _loadedKey = "";
            _loadedBackend = null;
            return;
        }

        if (UiAssetCache.PeekBitmap(key) is not null)
        {
            _gen++;
            _loadedKey = key;
            _loadedBackend = Backend;
            if (_failed.Peek()) _failed.Value = false;
            return;
        }

        if (!_mounted) return;
        if (_loadedKey == key && ReferenceEquals(_loadedBackend, Backend)) return;

        int gen = ++_gen;
        _loadedKey = key;
        _loadedBackend = Backend;
        if (_failed.Peek()) _failed.Value = false;

        ILolBackend backend = Backend;
        int cid = ChampionId;
        string? path = SplashPath;
        _ = Task.Run(async () =>
        {
            ImageSource? loaded = await UiAssetCache.GetOrLoadAsync(backend, "champion", cid, path).ConfigureAwait(false);
            UiDispatcher.Post(() =>
            {
                if (!_mounted || gen != _gen) return;
                if (loaded is not null)
                {
                    _failed.Value = false;
                    _epoch.Value = _epoch.Peek() + 1;
                }
                else
                {
                    _loadedKey = "";
                    _loadedBackend = null;
                    _failed.Value = true;
                }
            });
        });
    }

    private void OnDraw(DrawingSurfacePaintContext ctx)
    {
        Rect box = ctx.ContentBox;
        if (box.Width < 8 || box.Height < 8) return;
        DrawingContext dc = ctx.DrawingContext;

        var rr = new RoundRect(box, CornerRadius);
        dc.Save();
        dc.ClipRoundRect(in rr, antiAlias: true);

        string key = CurrentKey();
        Bitmap? bmp = key.Length > 0 ? UiAssetCache.PeekBitmap(key) : null;
        if (bmp is not null && bmp.Width > 0 && bmp.Height > 0)
        {
            float scale = Math.Max(box.Width / bmp.Width, box.Height / bmp.Height);
            float dw = bmp.Width * scale;
            float dh = bmp.Height * scale;
            float dx = box.Left + (box.Width - dw) * 0.5f;
            float dy = box.Top + (box.Height - dh) * Math.Clamp(FocusY, 0f, 1f);
            dc.DrawImage(bmp, new Rect(dx, dy, dw, dh), ImageSampling.Linear, 1f);
        }
        else
        {
            // Clean offline/loading backdrop with subtle centered monogram
            Color bg = IsDark ? Color.FromRgba(30, 35, 46, 255) : Color.FromRgba(226, 232, 240, 255);
            Color fg = IsDark ? Color.FromRgba(148, 163, 184, 210) : Color.FromRgba(71, 85, 105, 220);
            dc.FillRect(box, bg);
            string hint = _failed.Peek() ? (string.IsNullOrWhiteSpace(Label) ? "暂无原画" : Label) : "加载原画…";
            TextEngine? engine = AppHost.Host?.Root?.TextEngine;
            if (engine is not null)
            {
                var ps = new ParagraphStyle
                {
                    TextAlign = TextAlign.Center,
                    TextStyle = new TextStyle
                    {
                        FontFamilies = ["Microsoft YaHei UI", "Segoe UI"],
                        FontSize = 11.5f,
                        FontWeight = FontWeight.Medium,
                        Color = fg
                    }
                };
                TextLayout layout = engine.CreateLayout(hint, ps, Math.Max(20f, box.Width - 16f));
                layout.Paint(dc, new Point(box.Left + 8f, box.Top + box.Height * 0.5f - 8f), null);
            }
        }

        if (ShowScrim)
        {
            // Smooth stepped bottom vignette scrim for crisp overlay text contrast
            int steps = 8;
            float scrimTop = box.Top + box.Height * 0.28f;
            float scrimH = box.Bottom - scrimTop;
            float sliceH = scrimH / steps + 0.5f;
            for (int i = 0; i < steps; i++)
            {
                float t = (i + 1) / (float)steps;
                byte a = (byte)Math.Clamp((int)(t * t * 215f), 0, 230);
                dc.FillRect(new Rect(box.Left, scrimTop + (scrimH / steps) * i, box.Width, sliceH), Color.FromRgba(10, 14, 22, a));
            }
            // Subtle top strip so corner badges remain crisp over bright sky backgrounds
            dc.FillRect(new Rect(box.Left, box.Top, box.Width, Math.Min(42f, box.Height * 0.3f)), Color.FromRgba(10, 14, 22, 68));
        }

        dc.Restore();
    }

    protected override Node Build()
    {
        int ep = _epoch.Value;
        bool failed = _failed.Value;
        int pv = HashCode.Combine(ChampionId, SplashPath, ShowScrim, IsDark, ep, failed);
        return new DrawingSurface(OnDraw)
        {
            Class = Class,
            ClipToBounds = true,
            PaintVersion = pv
        };
    }
}
