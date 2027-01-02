using System.Globalization;
using AwA.Arc;
using AwAUI.UI;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Glanceable 4-row (Q / W / E / R) × N-level (usually 15 or 18) skill order matrix.
/// Each level column lights up exactly ONE solid colored cell (the skill leveled at that level,
/// labeled with the level number); the other three cells stay as quiet empty boxes, so the
/// whole order reads in a fraction of a second without any "W12 / Lv12:W" text soup.
/// Header shows the max-priority flow (主 Q › 副 E › W), optional meta text and ult-check pill.
/// </summary>
public sealed partial class SkillOrderMatrix : Component
{
    /// <summary>Per-level skill keys, index 0 = level 1 (e.g. ["Q","E","W","Q","Q","R",...]).</summary>
    public IReadOnlyList<string> Sequence { get; set; } = [];
    /// <summary>Max priority order (e.g. ["Q","E","W"]). Derived from <see cref="Sequence"/> when null/empty.</summary>
    public IReadOnlyList<string>? MaxPriority { get; set; }
    /// <summary>Ult levels (6/11/16) at which R was NOT leveled; outlined in the R row.</summary>
    public IReadOnlyList<int>? MissedUltLevels { get; set; }
    /// <summary>Whether R was leveled late even if no explicit missed level is listed.</summary>
    public bool HasLateUlt { get; set; }
    /// <summary>Transform / single-rank ult champions (Udyr, Jayce, Elise…) skip the ult check.</summary>
    public bool IsSingleRankUltChamp { get; set; }
    /// <summary>When true, shows a positive "大招按时" pill if no ult issue was detected.</summary>
    public bool ShowUltCheck { get; set; }
    /// <summary>Optional trailing meta caption (e.g. "胜 54.2% · 选 48%").</summary>
    public string? MetaText { get; set; }
    /// <summary>Denser cell size for narrow containers.</summary>
    public bool Compact { get; set; }

    protected override bool PropsEqual(Component other) => other is SkillOrderMatrix o
        && SeqEqual(Sequence, o.Sequence)
        && SeqEqual(MaxPriority, o.MaxPriority)
        && IntSeqEqual(MissedUltLevels, o.MissedUltLevels)
        && HasLateUlt == o.HasLateUlt
        && IsSingleRankUltChamp == o.IsSingleRankUltChamp
        && ShowUltCheck == o.ShowUltCheck
        && string.Equals(MetaText, o.MetaText, StringComparison.Ordinal)
        && Compact == o.Compact;

    protected override void AdoptProps(Component other)
    {
        var o = (SkillOrderMatrix)other;
        Sequence = o.Sequence;
        MaxPriority = o.MaxPriority;
        MissedUltLevels = o.MissedUltLevels;
        HasLateUlt = o.HasLateUlt;
        IsSingleRankUltChamp = o.IsSingleRankUltChamp;
        ShowUltCheck = o.ShowUltCheck;
        MetaText = o.MetaText;
        Compact = o.Compact;
    }

    private static readonly string[] Rows = ["Q", "W", "E", "R"];
    private static readonly string[] PriorityPrefixes = ["主", "副"];

    private static bool SeqEqual(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static bool IntSeqEqual(IReadOnlyList<int>? a, IReadOnlyList<int>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    private static string Norm(string? key) => (key ?? "").Trim().ToUpperInvariant();

    private static string Tone(string key) => key switch
    {
        "Q" => "q",
        "W" => "w",
        "E" => "e",
        "R" => "r",
        _ => "x"
    };

    /// <summary>
    /// Derives max priority from the level sequence: basic skills ordered by the level at which
    /// they reach rank 5 (earliest first), then by points invested within the shown levels.
    /// </summary>
    internal static IReadOnlyList<string> DerivePriority(IReadOnlyList<string> sequence)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal) { ["Q"] = 0, ["W"] = 0, ["E"] = 0 };
        var maxedAt = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < sequence.Count; i++)
        {
            string k = Norm(sequence[i]);
            if (!counts.TryGetValue(k, out int c)) continue;
            counts[k] = ++c;
            if (c == 5 && !maxedAt.ContainsKey(k)) maxedAt[k] = i;
        }

        return counts
            .Where(kv => kv.Value > 0)
            .OrderBy(kv => maxedAt.TryGetValue(kv.Key, out int at) ? at : int.MaxValue)
            .ThenByDescending(kv => kv.Value)
            .Select(kv => kv.Key)
            .ToList();
    }

    protected override Node Build()
    {
        IReadOnlyList<string> seq = Sequence ?? [];
        int n = Math.Clamp(seq.Count, 1, 18);

        IReadOnlyList<string> priority = MaxPriority is { Count: > 0 } mp
            ? mp.Select(Norm).Where(k => k.Length > 0).Distinct(StringComparer.Ordinal).ToList()
            : DerivePriority(seq);

        var missed = new HashSet<int>();
        if (!IsSingleRankUltChamp && MissedUltLevels is { } ml)
        {
            foreach (int lv in ml) missed.Add(lv);
        }

        return new Div
        {
            Class = Compact ? "lol-skill-matrix lol-skill-matrix-compact" : "lol-skill-matrix",
            Children =
            [
                BuildHeader(priority, missed),
                BuildGrid(seq, n, missed)
            ]
        };
    }

    private Node BuildHeader(IReadOnlyList<string> priority, HashSet<int> missed)
    {
        var flow = new List<Node>(priority.Count * 2 + 1);
        for (int i = 0; i < Math.Min(3, priority.Count); i++)
        {
            string key = priority[i];
            if (i > 0)
            {
                flow.Add(new Icon(ArcIcons.ChevronRight)
                {
                    Key = $"som-sep-{i}",
                    Size = "12px",
                    Class = "lol-skill-matrix-sep shrink-0"
                });
            }

            var badgeChildren = new List<Node>(2);
            if (i < PriorityPrefixes.Length)
                badgeChildren.Add(new Text(PriorityPrefixes[i]) { Class = "lol-skill-badge-prefix" });
            badgeChildren.Add(new Text(key) { Class = "lol-skill-badge-key" });

            flow.Add(new Div
            {
                Key = $"som-pri-{i}-{key}",
                Class = $"lol-skill-badge lol-skill-badge-{Tone(key)}",
                Children = new NodeList(badgeChildren)
            });
        }

        var right = new List<Node>(2);
        if (!string.IsNullOrWhiteSpace(MetaText))
            right.Add(new Text(MetaText) { Key = "som-meta", Class = "lol-caption lol-mono lol-nowrap" });

        if (IsSingleRankUltChamp)
        {
            right.Add(new Div
            {
                Key = "som-ult-special",
                Class = "lol-tag lol-tag-info",
                Children = [new Text("特殊大招英雄 · 跳过检查")]
            });
        }
        else if (missed.Count > 0 || HasLateUlt)
        {
            string label = missed.Count > 0
                ? $"{string.Join("/", missed.Order())} 级漏点大招"
                : "大招升级偏晚";
            right.Add(new Div
            {
                Key = "som-ult-warn",
                Class = "lol-tag lol-tag-warning",
                Children =
                [
                    new Icon(ArcIcons.TriangleAlert) { Size = "11px", Class = "shrink-0" },
                    new Text(label)
                ]
            });
        }
        else if (ShowUltCheck)
        {
            right.Add(new Div
            {
                Key = "som-ult-ok",
                Class = "lol-tag lol-tag-positive",
                Children =
                [
                    new Icon(ArcIcons.Check) { Size = "11px", Class = "shrink-0" },
                    new Text("大招按时")
                ]
            });
        }

        if (flow.Count == 0)
            flow.Add(new Text("加点顺序") { Key = "som-pri-none", Class = "lol-caption" });

        return new Div
        {
            Class = "lol-skill-matrix-head",
            Children =
            [
                new Div { Class = "lol-skill-matrix-flow", Children = new NodeList(flow) },
                new Div { Class = "lol-skill-matrix-meta", Children = new NodeList(right) }
            ]
        };
    }

    private Node BuildGrid(IReadOnlyList<string> seq, int n, HashSet<int> missed)
    {
        // Column header: subtle 1..N level numbers (ult levels 6/11/16 slightly emphasized).
        var headCells = new List<Node>(n + 1)
        {
            new Div { Key = "som-h-key", Class = "lol-skill-matrix-keyspace" }
        };
        for (int lv = 1; lv <= n; lv++)
        {
            bool ultLv = lv is 6 or 11 or 16;
            headCells.Add(new Text(lv.ToString(CultureInfo.InvariantCulture))
            {
                Key = $"som-h-{lv}",
                Class = ultLv ? "lol-skill-matrix-lv lol-skill-matrix-lv-ult" : "lol-skill-matrix-lv"
            });
        }

        var rows = new List<Node>(Rows.Length + 1)
        {
            new Div { Key = "som-row-head", Class = "lol-skill-matrix-row lol-skill-matrix-row-head", Children = new NodeList(headCells) }
        };

        foreach (string rowKey in Rows)
        {
            string tone = Tone(rowKey);
            var cells = new List<Node>(n + 1)
            {
                new Div
                {
                    Key = $"som-k-{rowKey}",
                    Class = $"lol-skill-matrix-key lol-skill-matrix-key-{tone}",
                    Children = [new Text(rowKey)]
                }
            };

            for (int lv = 1; lv <= n; lv++)
            {
                bool on = lv - 1 < seq.Count && string.Equals(Norm(seq[lv - 1]), rowKey, StringComparison.Ordinal);
                if (on)
                {
                    cells.Add(new Div
                    {
                        Key = $"som-c-{rowKey}-{lv}",
                        Class = $"lol-skill-matrix-cell lol-skill-matrix-on lol-skill-matrix-on-{tone}",
                        Children = [new Text(lv.ToString(CultureInfo.InvariantCulture))]
                    });
                }
                else
                {
                    bool missedHere = rowKey == "R" && missed.Contains(lv);
                    cells.Add(new Div
                    {
                        Key = $"som-c-{rowKey}-{lv}",
                        Class = missedHere ? "lol-skill-matrix-cell lol-skill-matrix-missed" : "lol-skill-matrix-cell"
                    });
                }
            }

            rows.Add(new Div
            {
                Key = $"som-row-{rowKey}",
                Class = "lol-skill-matrix-row",
                Children = new NodeList(cells)
            });
        }

        // Cells flex to fill the available width but never shrink below a readable size;
        // the wrapper scrolls horizontally in ultra-narrow containers instead of squeezing.
        int minCell = Compact ? 15 : 18;
        int minWidth = 26 + n * (minCell + 3);
        return new Div
        {
            Class = "lol-skill-matrix-scroll",
            Children =
            [
                new Div
                {
                    Class = "lol-skill-matrix-grid",
                    Style = $"min-width:{minWidth}px;",
                    Children = new NodeList(rows)
                }
            ]
        };
    }
}
