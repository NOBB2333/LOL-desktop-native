using System.Globalization;
using AwA.Arc;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Graphics.Text;
using AwAUI.Imaging;
using AwAUI.Render;
using AwAUI.Text;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Strictly self-only post-game recap card with centered 0-axis diverging bars, objective
/// self-only fact headlines, optional summoner-name masking, and NativeAOT-safe 1080×1440
/// PNG export rendered through AwAUI's built-in <see cref="SoftwareRenderBackend"/> + <see cref="PngCodec"/>.
/// Never renders any teammate or enemy name!
/// </summary>
public sealed partial class PostGameRecapCard : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public long GameId { get; set; }
    public string? SubjectPuuid { get; set; }
    public int? LpDelta { get; set; }
    public bool IsDark { get; set; }
    public bool Compact { get; set; }
    public Action? OnClose { get; set; }

    protected override bool PropsEqual(Component other) => other is PostGameRecapCard o
        && ReferenceEquals(Backend, o.Backend)
        && GameId == o.GameId
        && string.Equals(SubjectPuuid, o.SubjectPuuid, StringComparison.OrdinalIgnoreCase)
        && LpDelta == o.LpDelta
        && IsDark == o.IsDark
        && Compact == o.Compact;

    protected override void AdoptProps(Component other)
    {
        var o = (PostGameRecapCard)other;
        Backend = o.Backend;
        GameId = o.GameId;
        SubjectPuuid = o.SubjectPuuid;
        LpDelta = o.LpDelta;
        IsDark = o.IsDark;
        Compact = o.Compact;
        OnClose = o.OnClose;
        TriggerLoad();
    }

    private readonly State<bool> _loading = new(true);
    private readonly State<PostGameRecapModel?> _recap = new((PostGameRecapModel?)null);
    private readonly State<string?> _error = new((string?)null);
    private readonly State<bool> _hideName = new(false);
    private readonly State<bool> _exporting = new(false);
    private readonly State<string?> _exportedPath = new((string?)null);
    private string _loadedKey = "";
    private bool _mounted;

    private string CurrentLoadKey() => $"{GameId}|{SubjectPuuid ?? ""}|{LpDelta?.ToString(CultureInfo.InvariantCulture) ?? ""}";

    protected override void OnMount()
    {
        _mounted = true;
        TriggerLoad();
    }

    protected override void OnUnmount() => _mounted = false;

    private void TriggerLoad()
    {
        string key = CurrentLoadKey();
        if (GameId <= 0)
        {
            _loadedKey = key;
            _recap.Value = null;
            _error.Value = "缺少有效对局 ID，无法生成个人复盘卡。";
            _loading.Value = false;
            return;
        }
        if (_loadedKey == key) return;
        _loadedKey = key;
        _loading.Value = true;
        _error.Value = null;
        _recap.Value = null;
        _exportedPath.Value = null;

        long gid = GameId;
        string? subj = SubjectPuuid;
        int? lp = LpDelta;
        ILolBackend backend = Backend;

        _ = Task.Run(async () =>
        {
            PostGameRecapModel? model = null;
            string? err = null;
            try
            {
                model = await backend.GetPostGameRecapAsync(gid, subj, lp).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                err = string.IsNullOrWhiteSpace(ex.Message) ? "个人复盘数据加载失败" : ex.Message;
            }

            UiDispatcher.Post(() =>
            {
                if (!_mounted || _loadedKey != key) return;
                _recap.Value = model;
                _error.Value = err;
                _loading.Value = false;
            });
        });
    }

    private void ExportPng()
    {
        if (_exporting.Peek() || _recap.Peek() is not { } recap) return;
        _exporting.Value = true;
        bool hideName = _hideName.Peek();
        bool isDark = IsDark;
        ILolBackend backend = Backend;

        _ = Task.Run(async () =>
        {
            try
            {
                string key = UiAssetCache.KeyFor("champion", recap.ChampionId);
                Bitmap? champBmp = UiAssetCache.PeekBitmap(key);
                if (champBmp is null && recap.ChampionId > 0)
                {
                    await UiAssetCache.GetOrLoadAsync(backend, "champion", recap.ChampionId).ConfigureAwait(false);
                    champBmp = UiAssetCache.PeekBitmap(key);
                }

                string dir = ResolveExportDirectory();
                string ts = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                string fileName = $"recap-{recap.GameId}-{ts}.png";
                string fullPath = Path.Combine(dir, fileName);

                RenderRecapPng(recap, champBmp, hideName, isDark, fullPath);

                UiDispatcher.Post(() =>
                {
                    if (_mounted)
                    {
                        _exportedPath.Value = fullPath;
                        _exporting.Value = false;
                    }
                });
                AppHost.Toast("已导出分享长图", fullPath, ToastTone.Success);
            }
            catch (Exception ex)
            {
                UiDispatcher.Post(() =>
                {
                    if (_mounted) _exporting.Value = false;
                });
                AppHost.Toast("导出失败", ex.Message, ToastTone.Warning);
            }
        });
    }

    private static string ResolveExportDirectory()
    {
        try
        {
            string pics = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            if (!string.IsNullOrWhiteSpace(pics))
            {
                string target = Path.Combine(pics, "LolDesktop");
                Directory.CreateDirectory(target);
                return target;
            }
        }
        catch { }

        string fallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            DomainConstants.DataDirName,
            "exports");
        Directory.CreateDirectory(fallback);
        return fallback;
    }

    private static void RevealExportedFile(string path)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                if (AppHost.Platform?.Launcher is { IsSupported: true } launcher)
                {
                    await launcher.RevealAsync(path).ConfigureAwait(false);
                    return;
                }
            }
            catch { }

            try
            {
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir))
                    await AppHost.OpenUriAsync(new Uri(dir).AbsoluteUri).ConfigureAwait(false);
            }
            catch { }
        });
    }

    /// <summary>
    /// NativeAOT-safe 1080×1440 PNG renderer using AwAUI's built-in SoftwareRenderBackend,
    /// system-font TextEngine, DrawingContext vector primitives, and PngCodec.
    /// </summary>
    private static void RenderRecapPng(PostGameRecapModel recap, Bitmap? champBmp, bool hideName, bool isDark, string fullPath)
    {
        const int width = 1080;
        const int height = 1440;
        const float padX = 64f;
        const float innerW = width - padX * 2f;

        Color bg = isDark ? Color.FromRgba(15, 20, 28, 255) : Color.FromRgba(244, 246, 250, 255);
        Color card = isDark ? Color.FromRgba(24, 31, 43, 255) : Color.FromRgba(255, 255, 255, 255);
        Color cardMuted = isDark ? Color.FromRgba(31, 40, 54, 255) : Color.FromRgba(238, 242, 247, 255);
        Color border = isDark ? Color.FromRgba(56, 70, 92, 255) : Color.FromRgba(214, 222, 232, 255);
        Color fg = isDark ? Color.FromRgba(240, 244, 250, 255) : Color.FromRgba(20, 28, 38, 255);
        Color fgMuted = isDark ? Color.FromRgba(150, 164, 184, 255) : Color.FromRgba(92, 106, 126, 255);
        Color accent = isDark ? Color.FromRgba(72, 212, 198, 255) : Color.FromRgba(16, 122, 114, 255);
        Color winCol = isDark ? Color.FromRgba(74, 210, 138, 255) : Color.FromRgba(22, 138, 76, 255);
        Color winSoft = isDark ? Color.FromRgba(22, 54, 42, 255) : Color.FromRgba(226, 248, 236, 255);
        Color lossCol = isDark ? Color.FromRgba(242, 104, 104, 255) : Color.FromRgba(196, 48, 48, 255);
        Color lossSoft = isDark ? Color.FromRgba(62, 28, 32, 255) : Color.FromRgba(252, 232, 232, 255);
        Color heroCol = recap.Win ? winCol : lossCol;
        Color heroSoft = recap.Win ? winSoft : lossSoft;

        TextEngine? engine = AppHost.Host?.Root?.TextEngine;
        IReadOnlyList<string> families = engine is { DefaultFontFamilies.Count: > 0 }
            ? ["Microsoft YaHei UI", "PingFang SC", "Noto Sans CJK SC", "Segoe UI", .. engine.DefaultFontFamilies]
            : ["Microsoft YaHei UI", "PingFang SC", "Noto Sans CJK SC", "Segoe UI"];

        void DrawText(DrawingContext dc, string text, float x, float y, float maxW, float size, Color color, FontWeight weight, TextAlign align = TextAlign.Left)
        {
            if (engine is null || string.IsNullOrEmpty(text)) return;
            var ps = new ParagraphStyle
            {
                TextAlign = align,
                TextStyle = new TextStyle
                {
                    FontFamilies = families,
                    FontSize = size,
                    FontWeight = weight,
                    Color = color
                }
            };
            TextLayout layout = engine.CreateLayout(text, ps, maxW);
            layout.Paint(dc, new Point(x, y), null);
        }

        using var dc = new DrawingContext(32768);
        dc.FillRect(new Rect(0, 0, width, height), bg);

        // Top accent bar
        dc.FillRect(new Rect(0, 0, width, 12), heroCol);

        // Header brand & metadata
        DrawText(dc, "桌上英雄联盟 · 个人对局复盘", padX, 48f, 600f, 30f, fg, FontWeight.Bold);
        string dateText = FormatUtils.FullDateTime(recap.PlayedAt);
        DrawText(dc, dateText, width - padX - 300f, 54f, 300f, 22f, fgMuted, FontWeight.Normal, TextAlign.Right);

        // Hero Banner Card
        var heroRect = new RoundRect(new Rect(padX, 114f, innerW, 250f), 24f);
        dc.FillRoundRect(in heroRect, heroSoft);
        dc.StrokeRoundRect(in heroRect, heroCol, new Stroke(2.5f));

        // Left portrait frame
        var portraitRect = new Rect(padX + 34f, 152f, 174f, 174f);
        var portraitRr = new RoundRect(portraitRect, 20f);
        dc.Save();
        dc.ClipRoundRect(in portraitRr, antiAlias: true);
        if (champBmp is not null)
            dc.DrawImage(champBmp, portraitRect, ImageSampling.Linear, 1f);
        else
            dc.FillRect(portraitRect, card);
        dc.Restore();
        dc.StrokeRoundRect(in portraitRr, heroCol, new Stroke(3f));

        string displayName = hideName || string.IsNullOrWhiteSpace(recap.PlayerRiotId)
            ? "匿名召唤师"
            : recap.PlayerRiotId;
        string resultWord = recap.Win ? "胜利" : "失败";
        string posWord = FormatUtils.PositionLabel(recap.Position);
        string durWord = FormatUtils.ClockOf(recap.DurationSeconds);

        DrawText(dc, resultWord, padX + 240f, 146f, 300f, 56f, heroCol, FontWeight.Black);
        DrawText(dc, $"{recap.ChampionName} · {posWord}", padX + 240f, 224f, 440f, 30f, fg, FontWeight.Bold);
        DrawText(dc, $"{displayName}  |  {recap.QueueName}  |  {durWord}", padX + 240f, 272f, 520f, 22f, fgMuted, FontWeight.Medium);

        // Performance score pill on top right of hero
        var scoreCard = new RoundRect(new Rect(width - padX - 210f, 152f, 176f, 174f), 20f);
        dc.FillRoundRect(in scoreCard, card);
        dc.StrokeRoundRect(in scoreCard, border, new Stroke(1.5f));
        DrawText(dc, "个人评分", width - padX - 210f, 176f, 176f, 20f, fgMuted, FontWeight.Medium, TextAlign.Center);
        string scoreStr = recap.PerformanceScore.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $"{recap.PerformanceScore.Value:0.#}")
            : "—";
        DrawText(dc, scoreStr, width - padX - 210f, 214f, 176f, 56f, heroCol, FontWeight.Black, TextAlign.Center);
        if (recap.LpDelta is { } lpVal)
        {
            string lpStr = lpVal > 0 ? $"+{lpVal} LP" : $"{lpVal} LP";
            DrawText(dc, lpStr, width - padX - 210f, 286f, 176f, 20f, lpVal >= 0 ? winCol : lossCol, FontWeight.Bold, TextAlign.Center);
        }

        // K/D/A + 4 Key Metrics Strip
        var kdaRect = new RoundRect(new Rect(padX, 392f, innerW, 136f), 20f);
        dc.FillRoundRect(in kdaRect, card);
        dc.StrokeRoundRect(in kdaRect, border, new Stroke(1.5f));

        DrawText(dc, $"{recap.Kills} / {recap.Deaths} / {recap.Assists}", padX + 32f, 418f, 340f, 46f, fg, FontWeight.Black);
        DrawText(dc, string.Create(CultureInfo.InvariantCulture, $"KDA {recap.Kda:F2}"), padX + 34f, 478f, 220f, 22f, accent, FontWeight.Bold);

        (string Label, string Val, string? Sub)[] stats =
        [
            ("伤害占比", string.Create(CultureInfo.InvariantCulture, $"{recap.DamageShare * 100.0:0}%"), null),
            ("补刀", recap.Cs.ToString(CultureInfo.InvariantCulture), string.Create(CultureInfo.InvariantCulture, $"{recap.CsPerMin:F1}/m")),
            ("经济", FormatUtils.CompactGold(recap.GoldEarned), null),
            ("视野分", recap.VisionScore.ToString(CultureInfo.InvariantCulture), null)
        ];
        float statX = padX + 380f;
        float statW = (innerW - 404f) / 4f;
        for (int i = 0; i < stats.Length; i++)
        {
            float sx = statX + i * statW;
            dc.DrawLine(new Point(sx, 418f), new Point(sx, 502f), border, new Stroke(1.2f));
            DrawText(dc, stats[i].Label, sx + 18f, 420f, statW - 22f, 19f, fgMuted, FontWeight.Normal);
            if (stats[i].Sub is { } sub)
            {
                DrawText(dc, stats[i].Val, sx + 18f, 450f, statW - 22f, 26f, fg, FontWeight.Bold);
                DrawText(dc, sub, sx + 18f, 484f, statW - 22f, 17f, fgMuted, FontWeight.Medium);
            }
            else
            {
                DrawText(dc, stats[i].Val, sx + 18f, 460f, statW - 22f, 26f, fg, FontWeight.Bold);
            }
        }

        // Optional rank / MMR strip
        float nextY = 556f;
        if (!string.IsNullOrWhiteSpace(recap.RankText) || recap.EstimatedMmr.HasValue)
        {
            var mmrRect = new RoundRect(new Rect(padX, nextY, innerW, 56f), 14f);
            dc.FillRoundRect(in mmrRect, cardMuted);
            var bits = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(recap.RankText)) bits.Add($"当前段位 {recap.RankText}");
            if (recap.EstimatedMmr.HasValue) bits.Add($"隐藏分估算 {recap.EstimatedMmr.Value}");
            if (recap.MmrDelta is { } md) bits.Add($"较段位 {(md > 0 ? $"+{md}" : md.ToString(CultureInfo.InvariantCulture))}");
            DrawText(dc, string.Join("   ·   ", bits), padX + 24f, nextY + 16f, innerW - 48f, 22f, fg, FontWeight.Medium);
            nextY += 80f;
        }

        // 7-Dimension Centered 0-Axis Diverging Bar Chart
        float chartH = 510f;
        var chartRect = new RoundRect(new Rect(padX, nextY, innerW, chartH), 20f);
        dc.FillRoundRect(in chartRect, card);
        dc.StrokeRoundRect(in chartRect, border, new Stroke(1.5f));

        DrawText(dc, "七维表现发散分析（以 0 为分路基准中轴）", padX + 32f, nextY + 26f, innerW - 64f, 26f, fg, FontWeight.Bold);

        float trackX = padX + 190f;
        float trackW = 500f;
        float centerX = trackX + trackW / 2f;
        float firstRowY = nextY + 86f;
        float rowStep = 58f;

        // Vertical 0 centerline
        dc.DrawLine(new Point(centerX, firstRowY - 12f), new Point(centerX, firstRowY + rowStep * recap.DivergingBars.Count - 16f), fgMuted, new Stroke(2f));

        for (int i = 0; i < recap.DivergingBars.Count; i++)
        {
            DivergingMetricBar bar = recap.DivergingBars[i];
            float ry = firstRowY + i * rowStep;

            DrawText(dc, bar.Label, padX + 32f, ry + 4f, 145f, 22f, fg, FontWeight.SemiBold);

            var trackRr = new RoundRect(new Rect(trackX, ry + 6f, trackW, 24f), 8f);
            dc.FillRoundRect(in trackRr, cardMuted);

            float delta = (float)Math.Clamp(bar.NormalizedDelta, -1.0, 1.0);
            float barLen = Math.Max(6f, Math.Abs(delta) * (trackW / 2f - 4f));
            Color barCol = delta >= 0.01f ? winCol : delta <= -0.01f ? lossCol : fgMuted;
            Rect fillRect = delta >= 0f
                ? new Rect(centerX, ry + 6f, barLen, 24f)
                : new Rect(centerX - barLen, ry + 6f, barLen, 24f);
            var fillRr = new RoundRect(fillRect, 6f);
            dc.FillRoundRect(in fillRr, barCol);

            DrawText(dc, $"{bar.ValueText}  ({bar.BenchmarkText})", trackX + trackW + 22f, ry + 6f, 220f, 19f, delta >= 0.15f ? winCol : delta <= -0.15f ? lossCol : fgMuted, FontWeight.Medium);
        }

        // Fact Headlines
        float factY = nextY + chartH + 28f;
        float remainingH = Math.Max(110f, height - 88f - factY);
        var factCard = new RoundRect(new Rect(padX, factY, innerW, remainingH), 20f);
        dc.FillRoundRect(in factCard, card);
        dc.StrokeRoundRect(in factCard, border, new Stroke(1.5f));

        DrawText(dc, "客观个人亮点", padX + 32f, factY + 24f, 400f, 25f, fg, FontWeight.Bold);
        float lineY = factY + 68f;
        for (int i = 0; i < recap.FactHeadlines.Count && lineY < factY + remainingH - 30f; i++)
        {
            dc.FillCircle(new Point(padX + 42f, lineY + 13f), 5f, accent);
            DrawText(dc, recap.FactHeadlines[i], padX + 60f, lineY, innerW - 96f, 22f, fg, FontWeight.Medium);
            lineY += 40f;
        }

        // Footer
        DrawText(dc, "严格仅展示本人数据 · 拒绝队友甩锅 · LolDesktop AwAUI", padX, height - 56f, innerW, 20f, fgMuted, FontWeight.Normal, TextAlign.Center);

        DisplayList displayList = dc.Finish();
        var backend = new SoftwareRenderBackend();
        using RenderTarget target = backend.CreateOffscreenTarget(new PixelSize(width, height), 1.0);
        var opts = new RenderOptions(bg);
        target.Render(displayList, in opts);

        if (target is BitmapRenderTarget brt)
        {
            PngCodec.Save(brt.Bitmap, fullPath);
        }
        else
        {
            byte[] buf = new byte[width * height * 4];
            target.ReadPixels(new PixelRect(0, 0, width, height), buf, PixelFormat.Rgba8888);
            using var encoded = Bitmap.FromRgbaUnpremultiplied(buf, new PixelSize(width, height), PixelFormat.Rgba8888);
            PngCodec.Save(encoded, fullPath);
        }
    }

    protected override Node Build()
    {
        if (_loading.Value)
        {
            return new Div
            {
                Class = "lol-recap-card",
                Children = [new Text("正在生成仅含本人的对局复盘卡…") { Class = "lol-caption" }]
            };
        }

        if (!string.IsNullOrEmpty(_error.Value))
        {
            return new Div
            {
                Class = "lol-banner-amber",
                Children =
                [
                    new Text($"复盘卡加载失败：{_error.Value}") { Class = "lol-caption lol-amber lol-grow" },
                    OnClose is { } closeErr
                        ? new AwA.Arc.Button { Variant = ButtonVariant.Ghost, Size = ControlSize.Small, OnClick = _ => closeErr(), Children = [new Icon(ArcIcons.X) { Size = "14px" }] }
                        : new Div()
                ]
            };
        }

        PostGameRecapModel? recap = _recap.Value;
        if (recap is null)
        {
            return new Div
            {
                Class = "lol-recap-card",
                Children = [new Text("暂无可用个人复盘数据。") { Class = "lol-caption" }]
            };
        }

        bool hideName = _hideName.Value;
        string displayPlayer = hideName || string.IsNullOrWhiteSpace(recap.PlayerRiotId)
            ? "匿名召唤师"
            : recap.PlayerRiotId;
        string heroCls = recap.Win ? "lol-recap-hero lol-recap-win" : "lol-recap-hero lol-recap-loss";
        string resultText = recap.Win ? "胜利" : "失败";
        string durText = FormatUtils.ClockOf(recap.DurationSeconds);

        double scoreVal = recap.PerformanceScore ?? 55.0;
        string grade = scoreVal >= 86 ? "S+" : scoreVal >= 76 ? "S" : scoreVal >= 66 ? "A" : scoreVal >= 54 ? "B" : "C";
        string scoreCls = scoreVal >= 70 ? "lol-recap-score-num lol-mono lol-win"
            : scoreVal >= 50 ? "lol-recap-score-num lol-mono lol-accent"
            : "lol-recap-score-num lol-mono lol-red";

        var metaPills = new List<Node>(4);
        if (recap.LpDelta is { } lp)
        {
            metaPills.Add(new Div
            {
                Class = lp >= 0 ? "lol-pill lol-pill-win" : "lol-pill lol-pill-red",
                Children = [new Text($"胜点变动 {(lp > 0 ? $"+{lp}" : lp.ToString(CultureInfo.InvariantCulture))} LP") { Class = "lol-mono" }]
            });
        }
        if (recap.EstimatedMmr.HasValue)
        {
            string mmrSuffix = recap.MmrDelta is { } md
                ? $" ({(md > 0 ? $"+{md}" : md.ToString(CultureInfo.InvariantCulture))})"
                : "";
            metaPills.Add(new Div
            {
                Class = "lol-pill lol-pill-accent",
                Children = [new Text($"估算隐藏分 {recap.EstimatedMmr.Value}{mmrSuffix}") { Class = "lol-mono" }]
            });
        }
        if (!string.IsNullOrWhiteSpace(recap.RankText))
        {
            metaPills.Add(new Div
            {
                Class = "lol-pill",
                Children = [new Text(recap.RankText)]
            });
        }

        // 2x3 readable KPI tile grid replacing abstract 0-axis numbers at a glance
        static Node KpiTile(string label, string value, string sub, string toneCls) => new Div
        {
            Key = $"rc-kpi-{label}",
            Class = "lol-recap-kpi",
            Children =
            [
                new Text(label) { Class = "lol-caption" },
                new Text(value) { Class = $"lol-recap-kpi-val lol-mono {toneCls}" },
                new Text(sub) { Class = "lol-caption lol-mono" }
            ]
        };

        DivergingMetricBar? FindBar(string key) => recap.DivergingBars.FirstOrDefault(x => x.Key == key);
        string StatusText(DivergingMetricBar? b) => b?.Tone switch
        {
            "positive" => "高于同位置",
            "negative" => "低于同位置",
            _ => "正常区间"
        };
        string ToneClass(DivergingMetricBar? b) => b?.Tone switch
        {
            "positive" => "lol-win",
            "negative" => "lol-red",
            _ => ""
        };

        DivergingMetricBar? kdaBar = FindBar("kda");
        DivergingMetricBar? dmgBar = FindBar("damageShare");
        DivergingMetricBar? kpBar = FindBar("kp");
        DivergingMetricBar? csBar = FindBar("csPerMin");
        DivergingMetricBar? visBar = FindBar("vision");
        DivergingMetricBar? goldBar = FindBar("goldPerMin");

        var kpiGrid = new Div
        {
            Class = "lol-recap-kpi-grid",
            Children =
            [
                KpiTile("KDA 战损比", $"{recap.Kda:F2}", $"{recap.Kills}/{recap.Deaths}/{recap.Assists} · {StatusText(kdaBar)}", ToneClass(kdaBar)),
                KpiTile("伤害占比", $"{recap.DamageShare * 100.0:0}%", dmgBar is not null ? $"参考 {dmgBar.BenchmarkText}" : "团队输出占比", ToneClass(dmgBar)),
                KpiTile("参团率", kpBar?.ValueText ?? "—", kpBar is not null ? $"参考 {kpBar.BenchmarkText}" : "—", ToneClass(kpBar)),
                KpiTile("分均补刀", $"{recap.CsPerMin:F1}", $"总补刀 {recap.Cs}", ToneClass(csBar)),
                KpiTile("总经济", $"{recap.GoldEarned / 1000.0:F1}k", goldBar is not null ? $"分均 {goldBar.ValueText}" : "—", ToneClass(goldBar)),
                KpiTile("视野得分", $"{recap.VisionScore}", visBar is not null ? $"分均 {visBar.ValueText}" : "—", ToneClass(visBar))
            ]
        };

        // Intuitive left-to-right progress bars with a benchmark tick mark at 55%
        var barNodes = new List<Node>(recap.DivergingBars.Count);
        for (int i = 0; i < recap.DivergingBars.Count; i++)
        {
            DivergingMetricBar b = recap.DivergingBars[i];
            double d = Math.Clamp(b.NormalizedDelta, -1.0, 1.0);
            double fillPct = Math.Clamp(55.0 + d * 42.0, 8.0, 100.0);
            string fillColor = b.Tone == "positive" ? "var(--lol-win)" : b.Tone == "negative" ? "var(--lol-red)" : "var(--lol-accent)";
            string valCls = b.Tone == "positive" ? "lol-win lol-mono text-xs font-semibold"
                : b.Tone == "negative" ? "lol-red lol-mono text-xs font-semibold"
                : "lol-caption lol-mono font-semibold";
            string statusLbl = StatusText(b);

            barNodes.Add(new Div
            {
                Key = $"dv-{i}-{b.Key}",
                Class = "lol-recap-bar-row",
                Children =
                [
                    new Text(b.Label) { Class = "lol-diverging-label" },
                    new Div
                    {
                        Class = "lol-recap-bar-track",
                        Children =
                        [
                            new Div { Class = "lol-recap-bar-mark" },
                            new Div
                            {
                                Class = "lol-recap-bar-fill",
                                Style = string.Create(CultureInfo.InvariantCulture, $"width:{fillPct:F1}%;background:{fillColor};")
                            }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-row-between gap-2 min-w-0",
                        Children =
                        [
                            new Text(b.ValueText) { Class = valCls },
                            new Text($"{statusLbl}") { Class = "lol-caption lol-nowrap" }
                        ]
                    }
                ]
            });
        }

        var headlineNodes = recap.FactHeadlines
            .Select((h, i) => (Node)new Div
            {
                Key = $"hl-{i}",
                Class = "lol-recap-headline",
                Children =
                [
                    new Icon(ArcIcons.Sparkles) { Key = $"recap-hl-ic-{i}", Size = "13px", Class = "shrink-0 lol-accent" },
                    new Text(h) { Class = "lol-caption" }
                ]
            })
            .ToList();

        var footerActions = new List<Node>(3)
        {
            new AwA.Arc.Switch
            {
                Label = "截图隐藏昵称",
                Checked = hideName,
                CheckedChanged = v => _hideName.Value = v
            },
            new AwA.Arc.Button
            {
                Variant = ButtonVariant.Primary,
                Size = ControlSize.Small,
                Disabled = _exporting.Value,
                OnClick = _ => ExportPng(),
                Children =
                [
                    new Icon(ArcIcons.Download) { Size = "13px" },
                    new Text(_exporting.Value ? "正在导出…" : "保存长图分享 (PNG)")
                ]
            }
        };

        string? exported = _exportedPath.Value;
        var children = new List<Node>(7)
        {
            new Div
            {
                Class = heroCls,
                Children =
                [
                    new Div
                    {
                        Class = "lol-row min-w-0 lol-grow",
                        Children =
                        [
                            new AssetIcon { Backend = Backend, Kind = "champion", AssetId = recap.ChampionId, Label = recap.ChampionName, Size = Compact ? "lg" : "xl" },
                            new Div
                            {
                                Class = "lol-col-tight min-w-0 lol-grow",
                                Children =
                                [
                                    new Div
                                    {
                                        Class = "lol-row-wrap",
                                        Children =
                                        [
                                            new Text(resultText) { Class = recap.Win ? "lol-win lol-h1" : "lol-red lol-h1" },
                                            new Text(recap.ChampionName) { Class = "lol-h2" },
                                            new Div { Class = "lol-tag", Children = [new Text(FormatUtils.PositionLabel(recap.Position))] }
                                        ]
                                    },
                                    new Text($"{displayPlayer} · {recap.QueueName} · {durText}") { Class = "lol-caption lol-truncate" },
                                    new Text($"{recap.Kills} / {recap.Deaths} / {recap.Assists}") { Class = "lol-h1 lol-mono" }
                                ]
                            }
                        ]
                    },
                    recap.PerformanceScore.HasValue
                        ? new Div
                        {
                            Class = "lol-recap-score-box",
                            Children =
                            [
                                new Text(grade) { Class = scoreCls },
                                new Text($"{recap.PerformanceScore.Value:0.#} 分") { Class = "lol-caption lol-mono" }
                            ]
                        }
                        : new Div(),
                    OnClose is { } closeCb
                        ? new AwA.Arc.Button { Variant = ButtonVariant.Ghost, Size = ControlSize.Small, OnClick = _ => closeCb(), Children = [new Icon(ArcIcons.X) { Size = "15px" }] }
                        : new Div()
                ]
            },
            metaPills.Count > 0 ? new Div { Class = "lol-row-wrap", Children = new NodeList(metaPills) } : new Div(),
            kpiGrid,
            new Div
            {
                Class = "lol-panel-muted gap-2",
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-between flex-wrap gap-1",
                        Children =
                        [
                            new Text("同位置表现对比") { Class = "lol-h3" },
                            new Text("竖线为同位置参考均值 · 向右越强") { Class = "lol-caption" }
                        ]
                    },
                    new Div { Class = "lol-col gap-2", Children = new NodeList(barNodes) }
                ]
            }
        };

        if (headlineNodes.Count > 0)
        {
            children.Add(new Div
            {
                Class = "lol-col gap-1.5",
                Children =
                [
                    new Text("本局小结") { Class = "lol-h3" },
                    ..headlineNodes
                ]
            });
        }

        children.Add(new Div
        {
            Class = "lol-row-between flex-wrap gap-2",
            Children =
            [
                new Div { Class = "lol-row-wrap", Children = new NodeList(footerActions) },
                new Text("适合发给朋友或存作个人战绩卡") { Class = "lol-caption" }
            ]
        });

        if (!string.IsNullOrEmpty(exported))
        {
            string savedPath = exported;
            children.Add(new Div
            {
                Class = "lol-panel-muted lol-row-between flex-wrap gap-2 py-1.5 px-2.5",
                Children =
                [
                    new Text($"已保存：{savedPath}") { Class = "lol-caption lol-mono lol-truncate lol-grow min-w-0" },
                    new AwA.Arc.Button
                    {
                        Variant = ButtonVariant.Secondary,
                        Size = ControlSize.Small,
                        OnClick = _ => RevealExportedFile(savedPath),
                        Children =
                        [
                            new Icon(ArcIcons.FolderOpen) { Size = "12px" },
                            new Text("打开目录")
                        ]
                    }
                ]
            });
        }

        return new Div
        {
            Class = "lol-recap-card",
            Children = new NodeList(children)
        };
    }
}
