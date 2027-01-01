using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Core.Logic.Tags;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

public sealed partial class PlayerTagArea : Component
{
    public ILolBackend? Backend { get; set; }
    public PlayerProfile Player { get; set; } = null!;
    public PlayerTagSettings Settings { get; set; } = null!;
    public bool IsSelf { get; set; }
    public int? PremadeToneIndex { get; set; }
    public IReadOnlyList<string>? Notes { get; set; }
    public string? EncounterRelationLabel { get; set; }
    public IReadOnlyList<EncounterRecord>? PlayerEncounters { get; set; }
    public bool IsDark { get; set; }
    public bool SuppressEncounters { get; set; }
    public Action<EncounterRecord>? OnInspectEncounter { get; set; }
    public Action? OnOpenEncounters { get; set; }
    public Action? OnOpenPlayerProfile { get; set; }

    protected override bool PropsEqual(Component other) => other is PlayerTagArea o
        && ReferenceEquals(Backend, o.Backend)
        && ReferenceEquals(Player, o.Player)
        && IsSelf == o.IsSelf
        && PremadeToneIndex == o.PremadeToneIndex
        && IsDark == o.IsDark
        && SuppressEncounters == o.SuppressEncounters
        && string.Equals(EncounterRelationLabel, o.EncounterRelationLabel, StringComparison.Ordinal)
        && ReferenceEquals(PlayerEncounters, o.PlayerEncounters)
        && (PlayerEncounters?.Count ?? 0) == (o.PlayerEncounters?.Count ?? 0)
        && (Notes?.Count ?? 0) == (o.Notes?.Count ?? 0)
        && (OnInspectEncounter is null) == (o.OnInspectEncounter is null)
        && (OnOpenEncounters is null) == (o.OnOpenEncounters is null)
        && (OnOpenPlayerProfile is null) == (o.OnOpenPlayerProfile is null);

    protected override void AdoptProps(Component other)
    {
        var o = (PlayerTagArea)other;
        if (!ReferenceEquals(Player, o.Player))
            _openChipId.Value = null;
        Backend = o.Backend;
        Player = o.Player;
        Settings = o.Settings;
        IsSelf = o.IsSelf;
        PremadeToneIndex = o.PremadeToneIndex;
        Notes = o.Notes;
        EncounterRelationLabel = o.EncounterRelationLabel;
        PlayerEncounters = o.PlayerEncounters;
        IsDark = o.IsDark;
        SuppressEncounters = o.SuppressEncounters;
        OnInspectEncounter = o.OnInspectEncounter;
        OnOpenEncounters = o.OnOpenEncounters;
        OnOpenPlayerProfile = o.OnOpenPlayerProfile;
    }

    private readonly State<string?> _openChipId = new((string?)null);

    private static string ChipToneClass(string tone) => tone switch
    {
        "accent" => "lol-tag lol-tag-accent",
        "positive" => "lol-tag lol-tag-positive",
        "negative" => "lol-tag lol-tag-negative",
        "warning" => "lol-tag lol-tag-warning",
        "info" => "lol-tag lol-tag-info",
        _ => "lol-tag"
    };

    private Node BuildDetailStrip(PlayerTagChipModel chip, PlayerFacts facts)
    {
        PlayerProfile p = Player;
        var body = new List<Node>
        {
            new Div
            {
                Class = "lol-row-between gap-2",
                Children =
                [
                    new Text(chip.Label) { Class = "lol-h3 min-w-0 lol-tag-detail-text" },
                    new Div
                    {
                        Class = "cursor-pointer shrink-0",
                        OnClick = e => { e.StopPropagation(); _openChipId.Value = null; },
                        Children = [new Icon(ArcIcons.X) { Size = "12px" }]
                    }
                ]
            }
        };
        if (!string.IsNullOrWhiteSpace(chip.Detail))
            body.Add(new Text(chip.Detail) { Class = "lol-caption lol-tag-detail-text" });

        switch (chip.Id)
        {
            case "akari":
            case "great":
                body.Add(new Text($"Akari 总分 {facts.Akari.Total:F2} / {facts.Akari.MaxScore:0} · 样本 {facts.Akari.SampleCount} 局") { Class = "lol-caption lol-mono" });
                foreach (AkariComponentScore comp in facts.Akari.Components)
                {
                    double pct = comp.MaxScore > 0 ? Math.Clamp(comp.Score / comp.MaxScore * 100.0, 0, 100) : 0;
                    body.Add(new Div
                    {
                        Key = $"ak-{comp.Key}",
                        Class = "lol-row-tight gap-2",
                        Children =
                        [
                            new Text(comp.Label) { Class = "lol-caption w-12 shrink-0" },
                            new Div
                            {
                                Class = "lol-p-bar-track lol-grow",
                                Children = [new Div { Class = "lol-score-bar-fill", Style = string.Create(CultureInfo.InvariantCulture, $"width:{pct:F1}%;") }]
                            },
                            new Text($"{comp.Score:F2}/{comp.MaxScore:0}") { Class = "lol-caption lol-mono w-12 text-right shrink-0" }
                        ]
                    });
                }
                break;

            case "flash":
            {
                int total = Math.Max(1, facts.FlashOnD + facts.FlashOnF);
                double dPct = facts.FlashOnD / (double)total * 100.0;
                body.Add(new Div
                {
                    Class = "lol-col-tight",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-between",
                            Children =
                            [
                                new Text($"D 位闪现：{facts.FlashOnD} 局 ({dPct:0}%)") { Class = "lol-caption lol-mono" },
                                new Text($"F 位闪现：{facts.FlashOnF} 局 ({100 - dPct:0}%)") { Class = "lol-caption lol-mono" }
                            ]
                        },
                        new Div
                        {
                            Class = "w-full h-2 rounded-full overflow-hidden flex flex-row",
                            Style = "background:var(--lol-amber);",
                            Children = [new Div { Style = string.Create(CultureInfo.InvariantCulture, $"width:{dPct:F1}%;height:100%;background:var(--lol-blue);") }]
                        }
                    ]
                });
                break;
            }

            case "tagged":
                if (Notes is { Count: > 0 })
                {
                    foreach (var (note, idx) in Notes.Select((n, i) => (n, i)))
                    {
                        body.Add(new Div
                        {
                            Key = $"nt-{idx}",
                            Class = "lol-row-tight",
                            Children =
                            [
                                new Text("•") { Class = "lol-amber shrink-0" },
                                new Text(note) { Class = "lol-caption lol-tag-detail-text min-w-0" }
                            ]
                        });
                    }
                }
                break;

            case "met":
            {
                var recs = PlayerEncounters ?? [];
                int totalCount = Math.Max(recs.Count, p.EncounterCount);
                string? lastAt = recs.Count > 0 && !string.IsNullOrWhiteSpace(recs[0].EncounteredAt)
                    ? recs[0].EncounteredAt
                    : p.LastEncounteredAt;
                body.Add(new Div
                {
                    Class = "lol-row-wrap",
                    Children =
                    [
                        new Text($"累计相遇：{totalCount} 局") { Class = "lol-caption lol-mono" },
                        new Text($"最近：{FormatUtils.RelativeTime(lastAt)}") { Class = "lol-caption lol-mono" }
                    ]
                });
                break;
            }

            case "premade":
                body.Add(new Text(
                    p.PremadeWith.Count > 0
                        ? $"同组成员：{string.Join("、", p.PremadeWith)}"
                        : "客户端或近期共同对局识别到组排关系") { Class = "lol-caption" });
                if (p.PremadePositions.Count > 0)
                    body.Add(new Text($"常排分路：{string.Join(" / ", p.PremadePositions.Select(FormatUtils.PositionLabel))}") { Class = "lol-caption" });
                break;

            case "high-wr":
            case "win-streak":
            case "loss-streak":
                body.Add(new Text($"近 {facts.FinishedCount} 局：{facts.Wins} 胜 {facts.Losses} 负 · 胜率 {facts.WinRate * 100:0}% · 均 KDA {facts.AverageKda:F2}") { Class = "lol-caption lol-mono" });
                break;

            case "gank":
                body.Add(new Text($"15 分前均死于敌方打野：{(facts.AvgEarlyDeathsWithEnemyJungler is { } ed ? ed.ToString("F2", CultureInfo.InvariantCulture) : "—")} 次 · 采样 {facts.EarlyDeathsSample} 局") { Class = "lol-caption lol-mono" });
                break;

            case "solo":
                body.Add(new Text($"场均单杀：{(facts.AvgSoloKills is { } sk ? sk.ToString("F2", CultureInfo.InvariantCulture) : "—")} 次 · 采样 {facts.SoloKillsSample} 局") { Class = "lol-caption lol-mono" });
                break;

            case "surrender":
                body.Add(new Text(
                    facts.SurrenderRate is { } sr
                        ? $"投降率：{sr * 100:0}%（采样 {facts.SurrenderSample} 局，已分胜负局中投降败北占比）"
                        : $"投降率：—（采样 {facts.SurrenderSample} 局）")
                { Class = "lol-caption lol-mono" });
                break;

            default:
                if (p.Score.Components.Count > 0)
                {
                    foreach (ScoreComponent sc in p.Score.Components.Take(4))
                    {
                        double pct = sc.MaxScore > 0 ? Math.Clamp(sc.Score / sc.MaxScore * 100.0, 0, 100) : 0;
                        body.Add(new Div
                        {
                            Key = $"sc-{sc.Key}",
                            Class = "lol-row-tight gap-2",
                            Children =
                            [
                                new Text(sc.Label) { Class = "lol-caption w-12 shrink-0" },
                                new Div
                                {
                                    Class = "lol-p-bar-track lol-grow",
                                    Children = [new Div { Class = "lol-score-bar-fill", Style = string.Create(CultureInfo.InvariantCulture, $"width:{pct:F1}%;") }]
                                },
                                new Text($"{sc.Score:F1}/{sc.MaxScore:0}") { Class = "lol-caption lol-mono w-10 text-right shrink-0" }
                            ]
                        });
                    }
                }
                break;
        }

        return new Div
        {
            Class = "lol-tag-detail-box",
            OnClick = e => e.StopPropagation(),
            Children = new NodeList(body)
        };
    }

    private void HandleChipClick(PlayerTagChipModel chip)
    {
        if (chip.Id == "met" && OnOpenEncounters is { } openEnc)
        {
            _openChipId.Value = null;
            openEnc();
            return;
        }
        _openChipId.Value = _openChipId.Peek() == chip.Id ? null : chip.Id;
    }

    protected override Node Build()
    {
        var chips = PlayerTagEngine.BuildTagChips(
            Player, Settings, IsSelf, PremadeToneIndex, Notes, EncounterRelationLabel, IsDark, SuppressEncounters);
        if (chips.Count == 0) return new Div();

        string? openId = _openChipId.Value;
        PlayerTagChipModel? activeChip = openId is not null ? chips.FirstOrDefault(c => c.Id == openId) : null;

        var nodes = new List<Node>(chips.Count);
        foreach (PlayerTagChipModel chip in chips)
        {
            PlayerTagChipModel chipCap = chip;
            bool isActive = activeChip is not null && chip.Id == activeChip.Id;
            if (chip.CustomBgHex is not null && chip.CustomFgHex is not null)
            {
                string borderStyle = isActive ? "var(--arc-foreground)" : chip.CustomBgHex;
                nodes.Add(new Div
                {
                    Key = $"tag-{chip.Id}",
                    Class = "lol-tag cursor-pointer",
                    Style = $"background:{chip.CustomBgHex};color:{chip.CustomFgHex};border-color:{borderStyle};",
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        HandleChipClick(chipCap);
                    },
                    Children = [new Text(chip.Label)]
                });
            }
            else
            {
                string cls = ChipToneClass(chip.Tone) + " cursor-pointer";
                string? activeStyle = isActive ? "border-color:var(--lol-accent);" : null;
                nodes.Add(new Div
                {
                    Key = $"tag-{chip.Id}",
                    Class = cls,
                    Style = activeStyle,
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        HandleChipClick(chipCap);
                    },
                    Children = [new Text(chip.Label)]
                });
            }
        }

        if (activeChip is null)
            return new Div { Class = "lol-tag-row", Children = new NodeList(nodes) };

        // Fallback modal when caller did not hoist OnOpenEncounters
        if (activeChip.Id == "met" && OnOpenEncounters is null && Backend is { } backend)
        {
            return new Div
            {
                Class = "lol-col gap-1.5",
                Children =
                [
                    new Div { Class = "lol-tag-row", Children = new NodeList(nodes) },
                    new EncounterQuickModal
                    {
                        Key = $"pta-eqm-{Player.EffectiveRosterKey}",
                        Backend = backend,
                        Player = Player,
                        Records = PlayerEncounters ?? [],
                        IsDark = IsDark,
                        OnClose = () => _openChipId.Value = null,
                        OnInspectEncounter = OnInspectEncounter,
                        OnOpenPlayerProfile = OnOpenPlayerProfile
                    }
                ]
            };
        }

        var facts = PlayerTagEngine.ComputeFacts(Player);
        return new Div
        {
            Class = "lol-col gap-1.5",
            Children =
            [
                new Div { Class = "lol-tag-row", Children = new NodeList(nodes) },
                BuildDetailStrip(activeChip, facts)
            ]
        };
    }
}
