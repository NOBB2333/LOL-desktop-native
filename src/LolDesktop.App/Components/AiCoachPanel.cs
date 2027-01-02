using System.Globalization;
using System.Text;
using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Analytics;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// BYOK AI post-game deep coach panel. Peeks local SQLite cache on mount/prop change
/// (zero disk/network I/O in <see cref="Build"/>), streams deltas throttled to ~80 ms
/// via <see cref="UiDispatcher.Post"/>, and renders with <see cref="AwA.Arc.Markdown"/>
/// (omitting LineHeight so MarkdownArcStyle computes px leading automatically).
/// </summary>
public sealed partial class AiCoachPanel : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public long GameId { get; set; }
    public string? SubjectPuuid { get; set; }
    public bool IsDark { get; set; }
    public Action? OnOpenSettings { get; set; }

    protected override bool PropsEqual(Component other) => other is AiCoachPanel o
        && ReferenceEquals(Backend, o.Backend)
        && GameId == o.GameId
        && string.Equals(SubjectPuuid, o.SubjectPuuid, StringComparison.OrdinalIgnoreCase)
        && IsDark == o.IsDark;

    protected override void AdoptProps(Component other)
    {
        var o = (AiCoachPanel)other;
        bool targetChanged = !ReferenceEquals(Backend, o.Backend)
            || GameId != o.GameId
            || !string.Equals(SubjectPuuid, o.SubjectPuuid, StringComparison.OrdinalIgnoreCase);

        Backend = o.Backend;
        GameId = o.GameId;
        SubjectPuuid = o.SubjectPuuid;
        IsDark = o.IsDark;
        OnOpenSettings = o.OnOpenSettings;

        if (targetChanged)
            ResetAndPeekCache();
    }

    private readonly State<AiCoachReport?> _report = new((AiCoachReport?)null);
    private readonly State<string> _style = new(AiCoachPromptBuilder.DefaultStyle);
    private readonly State<string> _streamText = new("");
    private readonly State<bool> _streaming = new(false);
    private readonly State<string?> _error = new((string?)null);
    private readonly State<string?> _statusNote = new((string?)null);

    private static readonly List<SegmentedOption> StyleOptions =
        AiCoachPromptBuilder.Styles.Select(s => new SegmentedOption(s.Id, s.Label)).ToList();

    private readonly object _streamLock = new();
    private readonly StringBuilder _streamBuffer = new();
    private long _lastUiPushMs;
    private int _generationSeq;
    private CancellationTokenSource? _streamCts;
    private string _loadedKey = "";
    private bool _mounted;

    private string CurrentKey() => $"{GameId}|{SubjectPuuid ?? ""}|{AiCoachPromptBuilder.NormalizeStyle(_style.Peek())}";

    protected override void OnMount()
    {
        _mounted = true;
        string cfgStyle = AiCoachPromptBuilder.NormalizeStyle(Backend?.Config.AiCoach?.DefaultStyle);
        _style.Value = cfgStyle;
        ResetAndPeekCache();
    }

    private void OnStyleChanged(string nextStyle)
    {
        string norm = AiCoachPromptBuilder.NormalizeStyle(nextStyle);
        if (string.Equals(_style.Peek(), norm, StringComparison.Ordinal)) return;
        _style.Value = norm;
        ResetAndPeekCache();
    }

    protected override void OnUnmount()
    {
        _mounted = false;
        CancelStream(silent: true);
    }

    private void ResetAndPeekCache()
    {
        string key = CurrentKey();
        if (_loadedKey == key) return;
        CancelStream(silent: true);
        _loadedKey = key;
        _error.Value = null;
        _statusNote.Value = null;
        _streamText.Value = "";

        if (GameId <= 0 || Backend is null)
        {
            _report.Value = null;
            return;
        }

        AiCoachReport? cached = null;
        try
        {
            cached = Backend.GetCachedAiCoachReport(GameId, SubjectPuuid, _style.Peek());
        }
        catch { }

        _report.Value = cached;
        _streamText.Value = cached?.MarkdownBody ?? "";
    }

    private void CancelStream(bool silent)
    {
        Interlocked.Increment(ref _generationSeq);
        CancellationTokenSource? cts = Interlocked.Exchange(ref _streamCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        if (!silent && _mounted)
        {
            _streaming.Value = false;
            _statusNote.Value = "已停止生成，可点击重新生成。";
        }
    }

    private void StartGenerate(bool forceRefresh)
    {
        if (GameId <= 0 || Backend is null) return;
        CancelStream(silent: true);

        int seq = Interlocked.Increment(ref _generationSeq);
        var cts = new CancellationTokenSource();
        _streamCts = cts;

        lock (_streamLock)
        {
            _streamBuffer.Clear();
            _lastUiPushMs = 0;
        }

        _streaming.Value = true;
        _error.Value = null;
        _statusNote.Value = forceRefresh ? "正在重新生成复盘分析…" : "正在直连模型生成复盘…";
        if (forceRefresh || _report.Peek() is null)
            _streamText.Value = "";

        long gid = GameId;
        string? subj = SubjectPuuid;
        string activeStyle = AiCoachPromptBuilder.NormalizeStyle(_style.Peek());
        ILolBackend backend = Backend;
        string key = CurrentKey();

        void OnDelta(string chunk)
        {
            if (string.IsNullOrEmpty(chunk)) return;
            string? snapshot = null;
            long nowMs = Environment.TickCount64;
            lock (_streamLock)
            {
                _streamBuffer.Append(chunk);
                if (nowMs - _lastUiPushMs >= 80)
                {
                    _lastUiPushMs = nowMs;
                    snapshot = _streamBuffer.ToString();
                }
            }

            if (snapshot is not null)
            {
                UiDispatcher.Post(() =>
                {
                    if (!_mounted || seq != Volatile.Read(ref _generationSeq) || _loadedKey != key) return;
                    _streamText.Value = snapshot;
                });
            }
        }

        _ = Task.Run(async () =>
        {
            try
            {
                AiCoachReport report = await backend
                    .GenerateAiCoachReportAsync(gid, subj, OnDelta, forceRefresh, cts.Token, activeStyle)
                    .ConfigureAwait(false);

                UiDispatcher.Post(() =>
                {
                    if (!_mounted || seq != Volatile.Read(ref _generationSeq) || _loadedKey != key) return;
                    _report.Value = report;
                    _streamText.Value = report.MarkdownBody;
                    _streaming.Value = false;
                    _error.Value = null;
                    _statusNote.Value = $"已完成 · {report.PromptChars} 字精简战报";
                    if (ReferenceEquals(_streamCts, cts))
                    {
                        _streamCts = null;
                        cts.Dispose();
                    }
                });
            }
            catch (OperationCanceledException)
            {
                UiDispatcher.Post(() =>
                {
                    if (!_mounted || seq != Volatile.Read(ref _generationSeq) || _loadedKey != key) return;
                    string partial;
                    lock (_streamLock) partial = _streamBuffer.ToString();
                    if (partial.Length > 0) _streamText.Value = partial;
                    _streaming.Value = false;
                    _statusNote.Value = "已取消生成。";
                    if (ReferenceEquals(_streamCts, cts))
                    {
                        _streamCts = null;
                        cts.Dispose();
                    }
                });
            }
            catch (Exception ex)
            {
                UiDispatcher.Post(() =>
                {
                    if (!_mounted || seq != Volatile.Read(ref _generationSeq) || _loadedKey != key) return;
                    string partial;
                    lock (_streamLock) partial = _streamBuffer.ToString();
                    if (partial.Length > 0 && _report.Peek() is null)
                        _streamText.Value = partial;
                    _streaming.Value = false;
                    _error.Value = string.IsNullOrWhiteSpace(ex.Message) ? "AI 复盘生成失败，请检查网络或密钥设置。" : ex.Message;
                    _statusNote.Value = null;
                    if (ReferenceEquals(_streamCts, cts))
                    {
                        _streamCts = null;
                        cts.Dispose();
                    }
                });
            }
        });
    }

    private void CopyReport()
    {
        string text = _streamText.Peek();
        if (string.IsNullOrWhiteSpace(text))
            text = _report.Peek()?.MarkdownBody ?? "";
        if (string.IsNullOrWhiteSpace(text)) return;
        _ = AppHost.CopyTextAsync(text);
    }

    private static string ProviderDisplayName(string? provider) =>
        (provider ?? "").Trim().ToLowerInvariant() switch
        {
            "openai" => "OpenAI",
            "gemini" => "Gemini",
            "ollama" => "Ollama 本地",
            "custom" => "自定义",
            _ => "DeepSeek"
        };

    private static string FormatCreatedAt(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "";
        if (DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset dto))
            return dto.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        return "";
    }

    protected override Node Build()
    {
        AiCoachReport? report = _report.Value;
        string activeStyle = AiCoachPromptBuilder.NormalizeStyle(_style.Value);
        AiCoachStyleOption styleMeta = AiCoachPromptBuilder.GetStyleOption(activeStyle);
        string markdown = _streamText.Value;
        bool streaming = _streaming.Value;
        string? error = _error.Value;
        string? statusNote = _statusNote.Value;
        bool hasContent = !string.IsNullOrWhiteSpace(markdown);

        AiCoachConfig cfg = Backend?.Config.AiCoach ?? new AiCoachConfig();
        string providerRaw = report?.Provider ?? cfg.Provider;
        string modelText = report?.Model ?? cfg.Model;
        string createdText = FormatCreatedAt(report?.CreatedAtUtc);

        var actions = new List<Node>();
        if (streaming)
        {
            actions.Add(new AwA.Arc.Button
            {
                Key = "ai-stop",
                Variant = ButtonVariant.Secondary,
                Size = ControlSize.Small,
                OnClick = ev => CancelStream(silent: false),
                Children = [new Icon(ArcIcons.Square) { Size = "12px" }, new Text("停止生成")]
            });
        }
        else
        {
            actions.Add(new AwA.Arc.Button
            {
                Key = "ai-gen",
                Variant = ButtonVariant.Primary,
                Size = ControlSize.Small,
                Disabled = GameId <= 0,
                OnClick = ev => StartGenerate(forceRefresh: report is not null || hasContent),
                Children =
                [
                    new Icon(report is not null || hasContent ? ArcIcons.RefreshCw : ArcIcons.Sparkles) { Size = "12px" },
                    new Text(report is not null || hasContent
                        ? (AiCoachPromptBuilder.NormalizeStyle(_style.Peek()) == "desk" ? "换一组嘉宾" : "重新生成")
                        : (AiCoachPromptBuilder.NormalizeStyle(_style.Peek()) == "desk" ? "随机 3 位解说开聊" : "生成深度分析报告"))
                ]
            });
        }

        actions.Add(new AwA.Arc.Button
        {
            Key = "ai-copy",
            Variant = ButtonVariant.Secondary,
            Size = ControlSize.Small,
            Disabled = !hasContent,
            OnClick = ev => CopyReport(),
            Children = [new Icon(ArcIcons.Copy) { Size = "12px" }, new Text("复制复盘")]
        });

        var headerMeta = new List<Node>
        {
            new Icon(ArcIcons.Sparkles) { Size = "14px", Class = "lol-accent shrink-0" },
            new Text("AI 深度复盘教练") { Class = "lol-h3" },
            new Div
            {
                Class = "lol-tag lol-tag-accent",
                Children = [new Text($"{ProviderDisplayName(providerRaw)} · {modelText}") { Class = "lol-mono" }]
            }
        };
        if (streaming)
            headerMeta.Add(new Div { Class = "lol-tag lol-tag-info", Children = [new Text("流式生成中…")] });
        else if (!string.IsNullOrEmpty(createdText))
            headerMeta.Add(new Text($"缓存于 {createdText}") { Class = "lol-caption lol-mono" });

        var children = new List<Node>
        {
            new Div
            {
                Class = "lol-ai-head",
                Children =
                [
                    new Div { Class = "lol-row-wrap min-w-0 lol-grow", Children = new NodeList(headerMeta) },
                    new Div { Class = "lol-row-tight shrink-0", Children = new NodeList(actions) }
                ]
            },
            new Div
            {
                Class = "lol-row-between flex-wrap gap-2 px-3 py-1.5",
                Children =
                [
                    new SegmentedControl
                    {
                        Size = ControlSize.Small,
                        Options = StyleOptions,
                        Value = activeStyle,
                        ValueChanged = OnStyleChanged
                    },
                    new Text(styleMeta.Description) { Class = "lol-caption" }
                ]
            }
        };

        if (!string.IsNullOrWhiteSpace(error))
        {
            var errActions = new List<Node>();
            if (OnOpenSettings is not null)
            {
                errActions.Add(new AwA.Arc.Button
                {
                    Key = "ai-open-settings",
                    Variant = ButtonVariant.Secondary,
                    Size = ControlSize.Small,
                    OnClick = ev => OnOpenSettings.Invoke(),
                    Children = [new Icon(ArcIcons.Settings) { Size = "12px" }, new Text("前往设置配置 AI 模型 →")]
                });
            }

            children.Add(new Div
            {
                Class = "lol-ai-error",
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-tight min-w-0 lol-grow",
                        Children =
                        [
                            new Icon(ArcIcons.TriangleAlert) { Size = "14px", Class = "lol-amber shrink-0" },
                            new Div
                            {
                                Class = "lol-col-tight min-w-0",
                                Children =
                                [
                                    new Text(error) { Class = "lol-caption lol-amber font-semibold" },
                                    OnOpenSettings is null
                                        ? new Text("请前往左侧「设置 → AI 与隐私」填写模型 Base URL 与 API Key（本地 Ollama 无需密钥）。") { Class = "lol-caption" }
                                        : new Div()
                                ]
                            }
                        ]
                    },
                    ..errActions
                ]
            });
        }

        if (hasContent)
        {
            // Omit LineHeight so MarkdownArcStyle auto-computes px line height from FontSize (~21px).
            children.Add(new Div
            {
                Class = "lol-ai-body",
                Children =
                [
                    new AwA.Arc.Markdown
                    {
                        Text = markdown,
                        FontSize = 13,
                        BlockSpacing = 8,
                        OpensLinks = true
                    }
                ]
            });
        }
        else if (streaming)
        {
            children.Add(new Div
            {
                Class = "lol-ai-empty",
                Children =
                [
                    new Icon(ArcIcons.LoaderCircle) { Size = "16px", Class = "lol-accent" },
                    new Text("正在梳理对线期、资源团战与阵亡归因，请稍候…") { Class = "lol-caption" }
                ]
            });
        }
        else
        {
            children.Add(new Div
            {
                Class = "lol-ai-empty",
                Children =
                [
                    new Text("BYOK 本地直连复盘：仅将精简战报（≤ 2800 字）直接发送至你配置的模型服务商，不经过任何第三方中转。") { Class = "lol-caption" },
                    new Text("点击右上角「生成 AI 深度复盘」生成本局分路对位、资源节奏与可操作改进清单；演示模式下可免密钥即时体验流式输出。") { Class = "lol-caption" }
                ]
            });
        }

        if (!string.IsNullOrWhiteSpace(statusNote))
        {
            children.Add(new Div
            {
                Class = "lol-ai-foot",
                Children =
                [
                    new Text(statusNote) { Class = "lol-caption" },
                    new Text("结果仅缓存在本机 SQLite，可随时重新生成") { Class = "lol-caption" }
                ]
            });
        }

        return new Div
        {
            Class = "lol-ai-card",
            Children = new NodeList(children)
        };
    }
}
