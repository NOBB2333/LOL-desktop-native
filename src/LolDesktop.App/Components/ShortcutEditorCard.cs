using AwA.Arc;
using AwAUI.Platform;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Fixtures;
using LolDesktop.Core.Logic.Shortcuts;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Collapsible shortcut editor card with:
/// - Debounced 300ms saves for Label &amp; Template (flushed on unmount / switch / preview)
/// - Inline clickable hotkey recorder chip (modifier or F1-F12, warns on bare key, Esc cancels)
/// - Collapsed single-line sample preview right under header
/// - Expanded 2-column split: multiline Textarea on left + always-visible live sample &amp; lobby preview pane on right
/// - Flat multi-row wrap grid showing all 23 ShortcutEngine placeholders with subtle category color dots (no tabs)
/// </summary>
public sealed partial class ShortcutEditorCard : Component
{
    public ShortcutDefinition Shortcut { get; set; } = null!;
    public int Index { get; set; }
    public int TotalCount { get; set; }
    public string? ConflictWithLabel { get; set; }
    public bool Expanded { get; set; }
    public Func<ShortcutDefinition, Task<IReadOnlyList<string>>>? OnPreview { get; set; }
    public Action? OnToggleExpand { get; set; }
    public Action<Action<ShortcutDefinition>>? OnUpdate { get; set; }
    public Action<int>? OnMove { get; set; }
    public Action? OnDelete { get; set; }
    public Action<bool>? OnCaptureChanged { get; set; }

    protected override bool PropsEqual(Component other) => other is ShortcutEditorCard o
        && o.Shortcut is not null
        && string.Equals(_snapId, o.Shortcut.Id, StringComparison.Ordinal)
        && string.Equals(_snapLabel, o.Shortcut.Label, StringComparison.Ordinal)
        && string.Equals(_snapKey, o.Shortcut.Key, StringComparison.Ordinal)
        && string.Equals(_snapTarget, o.Shortcut.Target, StringComparison.Ordinal)
        && string.Equals(_snapTemplate, o.Shortcut.Template, StringComparison.Ordinal)
        && _snapEnabled == o.Shortcut.Enabled
        && Index == o.Index
        && TotalCount == o.TotalCount
        && string.Equals(ConflictWithLabel, o.ConflictWithLabel, StringComparison.Ordinal)
        && Expanded == o.Expanded;

    protected override void AdoptProps(Component other)
    {
        var o = (ShortcutEditorCard)other;
        bool idChanged = !string.Equals(o.Shortcut.Id, _snapId, StringComparison.Ordinal);
        bool wasExpanded = Expanded;
        if (idChanged)
        {
            FlushPendingSaves();
            if (_recording.Peek())
                StopRecording();
        }

        Shortcut = o.Shortcut;
        Index = o.Index;
        TotalCount = o.TotalCount;
        ConflictWithLabel = o.ConflictWithLabel;
        Expanded = o.Expanded;
        OnPreview = o.OnPreview;
        OnToggleExpand = o.OnToggleExpand;
        OnUpdate = o.OnUpdate;
        OnMove = o.OnMove;
        OnDelete = o.OnDelete;
        OnCaptureChanged = o.OnCaptureChanged;

        CaptureSnapshot(o.Shortcut);

        if (idChanged)
        {
            _boundId = o.Shortcut.Id;
            _labelDraft.Value = o.Shortcut.Label;
            _templateDraft.Value = o.Shortcut.Template;
            _previewLines.Value = [];
            _previewError.Value = null;
            _bareKeyWarning.Value = null;
            _autoPreviewed = false;
        }
        else
        {
            if (!_labelDirty && _labelDraft.Peek() != o.Shortcut.Label)
                _labelDraft.Value = o.Shortcut.Label;
            if (!_templateDirty && _templateDraft.Peek() != o.Shortcut.Template)
                _templateDraft.Value = o.Shortcut.Template;
        }

        if (Expanded && !wasExpanded && !_autoPreviewed)
            ScheduleAutoPreview();
    }

    private static readonly Lazy<PlayerProfile?> SamplePlayerLazy = new(
        () => FixtureDataProvider.CreateLobby(new FixturePreviewOptions()).Ally.FirstOrDefault());

    private static readonly List<SelectOption> TargetOptions =
        ShortcutEngine.Targets.Select(t => new SelectOption(t.Value, t.Label)).ToList();

    private static readonly (string Label, string DotClass)[] CategoryLegend =
    [
        ("身份段位", "lol-sc-cat-dot lol-sc-dot-identity"),
        ("近期战绩", "lol-sc-cat-dot lol-sc-dot-recent"),
        ("当前英雄", "lol-sc-cat-dot lol-sc-dot-champion"),
        ("关系风险", "lol-sc-cat-dot lol-sc-dot-relation"),
        ("对局打野", "lol-sc-cat-dot lol-sc-dot-jungle")
    ];

    private static string CategoryDotClass(string key) => key switch
    {
        "name" or "team" or "position" or "main_position" or "rank" or "lp" or "score" or "horse"
            => "lol-sc-cat-dot lol-sc-dot-identity",
        "recent_wins" or "recent_losses" or "recent_win_rate" or "recent_games" or "streak" or "kda"
            => "lol-sc-cat-dot lol-sc-dot-recent",
        "current_champion" or "champion_games" or "champion_win_rate" or "top_champions"
            => "lol-sc-cat-dot lol-sc-dot-champion",
        "tag" or "premade" or "encounter" or "risk"
            => "lol-sc-cat-dot lol-sc-dot-relation",
        _ => "lol-sc-cat-dot lol-sc-dot-jungle"
    };

    private readonly State<string> _labelDraft = new("");
    private readonly State<string> _templateDraft = new("");
    private readonly State<bool> _recording = new(false);
    private readonly State<string?> _bareKeyWarning = new((string?)null);
    private readonly State<bool> _previewLoading = new(false);
    private readonly State<IReadOnlyList<string>> _previewLines = new([]);
    private readonly State<string?> _previewError = new((string?)null);

    private readonly Ref<Element> _recorderRef = new();
    private UiTimer? _saveTimer;
    private bool _labelDirty;
    private bool _templateDirty;
    private string _boundId = "";
    private bool _autoPreviewed;
    private bool _mounted;

    // In-place mutation safe snapshot fields used by PropsEqual
    private string _snapId = "";
    private string _snapLabel = "";
    private string _snapKey = "";
    private string _snapTarget = "";
    private string _snapTemplate = "";
    private bool _snapEnabled;

    // Memoized template validation
    private string? _validatedTemplate;
    private ShortcutValidation? _cachedValidation;

    private void CaptureSnapshot(ShortcutDefinition sc)
    {
        _snapId = sc.Id;
        _snapLabel = sc.Label;
        _snapKey = sc.Key;
        _snapTarget = sc.Target;
        _snapTemplate = sc.Template;
        _snapEnabled = sc.Enabled;
    }

    private ShortcutValidation GetValidation(string template)
    {
        if (_cachedValidation is not null && string.Equals(_validatedTemplate, template, StringComparison.Ordinal))
            return _cachedValidation;
        _validatedTemplate = template;
        _cachedValidation = ShortcutEngine.Validate(template, SamplePlayerLazy.Value);
        return _cachedValidation;
    }

    private void ScheduleAutoPreview()
    {
        if (_autoPreviewed || OnPreview is null || string.Equals(Shortcut?.Target, "lobby", StringComparison.Ordinal))
            return;
        _autoPreviewed = true;
        string targetId = _boundId;
        UiDispatcher.Post(() =>
        {
            if (!_mounted || !Expanded || _boundId != targetId) return;
            TriggerInlinePreview();
        });
    }

    protected override void OnMount()
    {
        _mounted = true;
        _boundId = Shortcut.Id;
        CaptureSnapshot(Shortcut);
        _labelDraft.Value = Shortcut.Label;
        _templateDraft.Value = Shortcut.Template;
        if (Expanded)
            ScheduleAutoPreview();
    }

    protected override void OnUnmount()
    {
        _mounted = false;
        FlushPendingSaves();
        DisposeSaveTimer();
        if (_recording.Peek())
        {
            _recording.Value = false;
            OnCaptureChanged?.Invoke(false);
        }
    }

    private void DisposeSaveTimer()
    {
        if (_saveTimer is not null)
        {
            _saveTimer.Stop();
            _saveTimer.Tick -= OnSaveTimerTick;
            _saveTimer.Dispose();
            _saveTimer = null;
        }
    }

    private void ScheduleSave()
    {
        if (_saveTimer is null)
        {
            _saveTimer = new UiTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _saveTimer.Tick += OnSaveTimerTick;
        }
        else
        {
            _saveTimer.Stop();
        }
        _saveTimer.Start();
    }

    private void OnSaveTimerTick(object? sender, EventArgs e)
    {
        _saveTimer?.Stop();
        FlushPendingSaves();
    }

    private void FlushPendingSaves()
    {
        if (!_labelDirty && !_templateDirty) return;
        bool writeLabel = _labelDirty;
        bool writeTemplate = _templateDirty;
        string nextLabel = _labelDraft.Peek();
        string nextTemplate = _templateDraft.Peek();
        _labelDirty = false;
        _templateDirty = false;
        _saveTimer?.Stop();

        OnUpdate?.Invoke(sc =>
        {
            if (writeLabel) sc.Label = nextLabel;
            if (writeTemplate) sc.Template = nextTemplate;
        });
    }

    private void OnLabelInput(string value)
    {
        _labelDraft.Value = value;
        _labelDirty = true;
        ScheduleSave();
    }

    private void OnTemplateInput(string value)
    {
        _templateDraft.Value = value;
        _templateDirty = true;
        ScheduleSave();
    }

    private void AppendPlaceholder(string key)
    {
        string cur = _templateDraft.Peek();
        string token = $"{{{key}}}";
        string next = cur.Length == 0 || char.IsWhiteSpace(cur[^1])
            ? cur + token
            : $"{cur} {token}";
        OnTemplateInput(next);
    }

    private void StartRecording()
    {
        _bareKeyWarning.Value = null;
        _recording.Value = true;
        OnCaptureChanged?.Invoke(true);
        UiDispatcher.Post(() =>
        {
            try { _recorderRef.Current?.Focus(); } catch { }
        });
    }

    private void StopRecording()
    {
        bool wasRecording = _recording.Peek();
        _recording.Value = false;
        _bareKeyWarning.Value = null;
        if (wasRecording)
            OnCaptureChanged?.Invoke(false);
    }

    private void OnHotkeyKeyDown(KeyEvent e)
    {
        if (!_recording.Peek()) return;
        e.PreventDefault();
        e.StopPropagation();
        if (e.IsRepeat || e.IsComposing) return;

        if (e.Modifiers == KeyModifiers.None &&
            string.Equals(e.Key, "Escape", StringComparison.OrdinalIgnoreCase))
        {
            StopRecording();
            return;
        }

        string raw = (e.Key ?? "").Trim();
        if (raw.Length == 0) return;
        if (raw is "Control" or "ControlLeft" or "ControlRight" or "Ctrl"
            or "Shift" or "ShiftLeft" or "ShiftRight"
            or "Alt" or "AltLeft" or "AltRight"
            or "Meta" or "MetaLeft" or "MetaRight"
            or "OS" or "Super" or "Dead" or "Unidentified")
            return;

        bool hasMod = e.Modifiers.HasFlag(KeyModifiers.Control)
            || e.Modifiers.HasFlag(KeyModifiers.Alt)
            || e.Modifiers.HasFlag(KeyModifiers.Shift)
            || e.Modifiers.HasFlag(KeyModifiers.Meta);

        bool isFnKey = IsFunctionKey(raw);

        if (!hasMod && !isFnKey)
        {
            _bareKeyWarning.Value = $"「{raw}」是无修饰单键，易与游戏打字冲突；请配合 Ctrl / Alt / Shift 或使用 F1–F12 功能键。";
            return;
        }

        string? combo = FormatKeyCombo(e, raw);
        if (combo is null) return;

        OnUpdate?.Invoke(sc => sc.Key = combo);
        StopRecording();
    }

    private static bool IsFunctionKey(string raw)
    {
        if (raw.Length is < 2 or > 3 || (raw[0] != 'F' && raw[0] != 'f')) return false;
        return int.TryParse(raw.AsSpan(1), out int num) && num is >= 1 and <= 12;
    }

    private static string? FormatKeyCombo(KeyEvent e, string raw)
    {
        var parts = new List<string>(5);
        if (e.Modifiers.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
        if (e.Modifiers.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (e.Modifiers.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (e.Modifiers.HasFlag(KeyModifiers.Meta)) parts.Add("Meta");

        string keyPart = raw switch
        {
            " " or "Spacebar" => "Space",
            _ when IsFunctionKey(raw) => raw.ToUpperInvariant(),
            _ when raw.Length == 1 => raw.ToUpperInvariant(),
            _ => raw
        };
        parts.Add(keyPart);
        return string.Join("+", parts);
    }

    private void TriggerInlinePreview()
    {
        if (OnPreview is null || _previewLoading.Peek()) return;
        FlushPendingSaves();

        ShortcutDefinition snapshot = Shortcut.Clone();
        snapshot.Label = _labelDraft.Peek();
        snapshot.Template = _templateDraft.Peek();
        string reqId = _boundId;

        _previewLoading.Value = true;
        _previewError.Value = null;
        Func<ShortcutDefinition, Task<IReadOnlyList<string>>> previewFn = OnPreview;

        _ = Task.Run(async () =>
        {
            IReadOnlyList<string> lines = [];
            string? err = null;
            try
            {
                lines = await previewFn(snapshot).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                err = string.IsNullOrWhiteSpace(ex.Message) ? "预览失败，请稍后重试。" : ex.Message;
            }
            finally
            {
                UiDispatcher.Post(() =>
                {
                    if (!_mounted || _boundId != reqId) return;
                    _previewLines.Value = lines;
                    _previewError.Value = err;
                    _previewLoading.Value = false;
                });
            }
        });
    }

    private static string TargetBadgeLabel(string target)
    {
        if (string.Equals(target, "lobby", StringComparison.Ordinal))
            return "打开速看面板";
        ShortcutTargetOption? opt = ShortcutEngine.Targets.FirstOrDefault(t => string.Equals(t.Value, target, StringComparison.Ordinal));
        return opt?.Label ?? target;
    }

    protected override Node Build()
    {
        ShortcutDefinition sc = Shortcut;
        bool recording = _recording.Value;
        string? bareWarn = _bareKeyWarning.Value;
        string labelVal = _labelDraft.Value;
        string templateVal = _templateDraft.Value;
        bool isLobbyTarget = string.Equals(sc.Target, "lobby", StringComparison.Ordinal);
        ShortcutValidation validation = GetValidation(templateVal);

        // 1. Hotkey inline clickable recorder chip
        var hotkeyGroupChildren = new List<Node>(2)
        {
            new Div
            {
                Key = "sc-hk-chip",
                Ref = _recorderRef,
                TabIndex = 0,
                OnKeyDown = OnHotkeyKeyDown,
                Class = recording ? "lol-sc-hotkey-chip lol-sc-hotkey-recording" : "lol-sc-hotkey-chip",
                OnClick = ev =>
                {
                    ev.StopPropagation();
                    if (recording) StopRecording();
                    else StartRecording();
                },
                Children =
                [
                    new Icon(ArcIcons.Keyboard) { Size = "12px" },
                    new Text(recording ? "请按组合键 (Esc取消)" : string.IsNullOrEmpty(sc.Key) ? "点击绑定按键" : sc.Key)
                ]
            }
        };
        if (!recording && !string.IsNullOrEmpty(sc.Key))
        {
            hotkeyGroupChildren.Add(new AwA.Arc.Button
            {
                Key = "sc-hk-clear",
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = ev =>
                {
                    ev.StopPropagation();
                    OnUpdate?.Invoke(item => item.Key = "");
                },
                Children = [new Icon(ArcIcons.X) { Size = "12px" }]
            });
        }

        var leftControls = new List<Node>(5)
        {
            new AwA.Arc.Switch
            {
                Key = "sc-en",
                Label = "",
                Checked = sc.Enabled,
                CheckedChanged = v => OnUpdate?.Invoke(item => item.Enabled = v)
            },
            new AwA.Arc.Input
            {
                Key = "sc-lbl",
                Value = labelVal,
                Placeholder = "快捷消息名称",
                Size = ControlSize.Small,
                Class = "w-40",
                ValueChanged = OnLabelInput
            },
            new Div { Key = "sc-hk-grp", Class = "lol-row-tight", Children = new NodeList(hotkeyGroupChildren) }
        };

        if (!string.IsNullOrWhiteSpace(ConflictWithLabel))
        {
            leftControls.Add(new Div
            {
                Key = "sc-conflict",
                Class = "lol-tag lol-tag-warning",
                Children =
                [
                    new Icon(ArcIcons.TriangleAlert) { Size = "11px" },
                    new Text($"与「{ConflictWithLabel}」按键冲突")
                ]
            });
        }

        var rightControls = new List<Node>(5)
        {
            new Div
            {
                Key = "sc-target-pill",
                Class = "lol-pill",
                Children = [new Text(TargetBadgeLabel(sc.Target)) { Class = "lol-caption" }]
            },
            new AwA.Arc.Button
            {
                Key = "sc-exp",
                Variant = Expanded ? ButtonVariant.Primary : ButtonVariant.Secondary,
                Size = ControlSize.Small,
                OnClick = ev =>
                {
                    ev.StopPropagation();
                    OnToggleExpand?.Invoke();
                },
                Children =
                [
                    new Text(Expanded ? "收起" : "展开"),
                    new Icon(Expanded ? ArcIcons.ChevronUp : ArcIcons.ChevronDown) { Size = "12px" }
                ]
            },
            new AwA.Arc.Button
            {
                Key = "sc-up",
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                Disabled = Index <= 0,
                OnClick = ev =>
                {
                    ev.StopPropagation();
                    OnMove?.Invoke(-1);
                },
                Children = [new Icon(ArcIcons.ArrowUp) { Size = "12px" }]
            },
            new AwA.Arc.Button
            {
                Key = "sc-dn",
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                Disabled = Index >= TotalCount - 1,
                OnClick = ev =>
                {
                    ev.StopPropagation();
                    OnMove?.Invoke(1);
                },
                Children = [new Icon(ArcIcons.ArrowDown) { Size = "12px" }]
            },
            new ConfirmActionButton
            {
                Key = "sc-del",
                Label = "",
                ConfirmLabel = "确认删除",
                Icon = ArcIcons.Trash2,
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnConfirm = () => OnDelete?.Invoke()
            }
        };

        var cardChildren = new List<Node>(4)
        {
            new Div
            {
                Key = "sc-head",
                Class = "lol-sc-head",
                Children =
                [
                    new Div { Class = "lol-row-wrap lol-grow min-w-0", Children = new NodeList(leftControls) },
                    new Div { Class = "lol-row-tight flex-wrap shrink-0", Children = new NodeList(rightControls) }
                ]
            }
        };

        if (!string.IsNullOrEmpty(bareWarn))
        {
            cardChildren.Add(new Div
            {
                Key = "sc-bare-warn",
                Class = "lol-banner-amber",
                Children =
                [
                    new Icon(ArcIcons.TriangleAlert) { Size = "13px", Class = "shrink-0 lol-amber" },
                    new Text(bareWarn) { Class = "lol-caption lol-amber lol-grow" }
                ]
            });
        }

        if (!Expanded)
        {
            Node previewSummary;
            if (isLobbyTarget)
            {
                previewSummary = new Text("触发行为：自动呼出并切到对局速看面板")
                {
                    Key = "sc-col-prev",
                    Class = "lol-sc-collapsed-preview lol-truncate"
                };
            }
            else if (!validation.Valid)
            {
                previewSummary = new Text($"模板有误：{string.Join("；", validation.Errors)}")
                {
                    Key = "sc-col-prev",
                    Class = "lol-sc-collapsed-preview lol-red lol-truncate"
                };
            }
            else
            {
                string singleLine = string.IsNullOrWhiteSpace(validation.Preview)
                    ? "（空模板）"
                    : validation.Preview.Replace('\r', ' ').Replace('\n', ' ');
                previewSummary = new Text($"发送示例：{singleLine}")
                {
                    Key = "sc-col-prev",
                    Class = "lol-sc-collapsed-preview lol-truncate"
                };
            }
            cardChildren.Add(previewSummary);
            return new Div
            {
                Class = "lol-sc-card",
                Children = new NodeList(cardChildren)
            };
        }

        // 2. Expanded body: Target row + 2-column editor/live-preview split + flat 23-placeholder grid
        var previewLines = _previewLines.Value;
        string? previewErr = _previewError.Value;
        bool previewLoading = _previewLoading.Value;

        var rightPaneChildren = new List<Node>(4)
        {
            new Div
            {
                Key = "sc-prev-head",
                Class = "lol-row-between flex-wrap gap-1",
                Children =
                [
                    new Text(isLobbyTarget ? "触发行为预览" : "实时示例预览") { Class = "lol-caption lol-accent font-semibold" },
                    new AwA.Arc.Button
                    {
                        Key = "sc-prev-btn",
                        Variant = ButtonVariant.Secondary,
                        Size = ControlSize.Small,
                        Disabled = previewLoading || OnPreview is null || isLobbyTarget,
                        OnClick = ev =>
                        {
                            ev.StopPropagation();
                            TriggerInlinePreview();
                        },
                        Children =
                        [
                            new Icon(ArcIcons.RefreshCw) { Size = "11px" },
                            new Text(previewLoading ? "刷新中…" : "用当前对局刷新")
                        ]
                    }
                ]
            }
        };

        if (isLobbyTarget)
        {
            rightPaneChildren.Add(new Text("触发行为：自动呼出并切到对局速看面板")
            {
                Key = "sc-prev-lobby",
                Class = "lol-caption lol-mono"
            });
        }
        else if (!validation.Valid)
        {
            rightPaneChildren.Add(new Text($"模板有误：{string.Join("；", validation.Errors)}")
            {
                Key = "sc-prev-invalid",
                Class = "lol-caption lol-red"
            });
        }
        else
        {
            rightPaneChildren.Add(new Text(string.IsNullOrWhiteSpace(validation.Preview) ? "输入模板后实时预览示例…" : validation.Preview)
            {
                Key = "sc-prev-sample",
                Class = "lol-sc-split-sample lol-mono"
            });
        }

        if (!isLobbyTarget && !string.IsNullOrEmpty(previewErr))
        {
            rightPaneChildren.Add(new Text($"对局预览失败：{previewErr}")
            {
                Key = "sc-prev-err",
                Class = "lol-caption lol-amber"
            });
        }
        else if (!isLobbyTarget && previewLines.Count > 0)
        {
            var lineNodes = previewLines
                .Select((line, li) => (Node)new Text(line) { Key = $"sc-pl-{li}", Class = "lol-caption lol-mono" })
                .ToList();
            rightPaneChildren.Add(new Div
            {
                Key = "sc-prev-lobby-lines",
                Class = "lol-sc-split-preview-body",
                Children =
                [
                    new Text($"当前对局（{previewLines.Count} 行）") { Class = "lol-caption font-semibold" },
                    ..lineNodes
                ]
            });
        }

        var leftPaneChildren = new List<Node>(2)
        {
            new AwA.Arc.Textarea
            {
                Key = "sc-tpl",
                Value = templateVal,
                Rows = 5,
                Invalid = !validation.Valid,
                Placeholder = "输入快捷消息模板，支持换行与下方 {占位符}…",
                ValueChanged = OnTemplateInput
            }
        };
        if (!validation.Valid)
        {
            leftPaneChildren.Add(new Div
            {
                Key = "sc-val-err",
                Class = "lol-banner-amber",
                Children =
                [
                    new Icon(ArcIcons.TriangleAlert) { Size = "13px", Class = "shrink-0 lol-amber" },
                    new Text($"模板校验失败：{string.Join("；", validation.Errors)}") { Class = "lol-caption lol-red lol-grow" }
                ]
            });
        }

        var bodyChildren = new List<Node>(3)
        {
            new Div
            {
                Key = "sc-target-row",
                Class = "lol-row-wrap",
                Children =
                [
                    new Text("发送目标") { Class = "lol-caption font-semibold lol-nowrap" },
                    new AwA.Arc.Select
                    {
                        Size = ControlSize.Small,
                        Options = TargetOptions,
                        Value = sc.Target,
                        Class = "w-44",
                        ValueChanged = v => OnUpdate?.Invoke(item => item.Target = v)
                    },
                    isLobbyTarget
                        ? new Div
                        {
                            Key = "sc-lobby-note",
                            Class = "lol-tag lol-tag-info",
                            Children = [new Text("打开速看面板")]
                        }
                        : new Div()
                ]
            },
            new Div
            {
                Key = "sc-split",
                Class = "lol-sc-split",
                Children =
                [
                    new Div { Key = "sc-split-l", Class = "lol-sc-split-editor", Children = new NodeList(leftPaneChildren) },
                    new Div { Key = "sc-split-r", Class = "lol-sc-split-preview", Children = new NodeList(rightPaneChildren) }
                ]
            }
        };

        // Flat multi-row wrap grid showing ALL 23 placeholders with subtle category color dots (no tabs)
        var fields = ShortcutEngine.Fields;
        var phChips = new List<Node>(fields.Count);
        for (int fi = 0; fi < fields.Count; fi++)
        {
            ShortcutFieldDoc f = fields[fi];
            string fieldKey = f.Key;
            phChips.Add(new Div
            {
                Key = $"ph-{fieldKey}",
                Class = "lol-sc-ph-chip",
                OnClick = ev =>
                {
                    ev.StopPropagation();
                    AppendPlaceholder(fieldKey);
                },
                Children =
                [
                    new Div { Class = CategoryDotClass(fieldKey) },
                    new Text($"{{{fieldKey}}}") { Class = "lol-accent lol-mono text-xs" },
                    new Text(f.Description) { Class = "lol-caption" }
                ]
            });
        }

        var legendNodes = new List<Node>(CategoryLegend.Length + 1);
        for (int li = 0; li < CategoryLegend.Length; li++)
        {
            var cat = CategoryLegend[li];
            legendNodes.Add(new Div
            {
                Key = $"ph-lg-{li}",
                Class = "lol-row-tight",
                Children =
                [
                    new Div { Class = cat.DotClass },
                    new Text(cat.Label) { Class = "lol-caption" }
                ]
            });
        }

        bodyChildren.Add(new Div
        {
            Key = "sc-ph-panel",
            Class = "lol-panel-muted gap-2",
            Children =
            [
                new Div
                {
                    Class = "lol-row-between flex-wrap gap-2",
                    Children =
                    [
                        new Div { Class = "lol-sc-ph-legend", Children = new NodeList(legendNodes) },
                        new Text($"共 {fields.Count} 个占位符 · 点击追加到末尾") { Class = "lol-caption" }
                    ]
                },
                new Div
                {
                    Class = "lol-sc-ph-grid",
                    Children = new NodeList(phChips)
                }
            ]
        });

        cardChildren.Add(new Div
        {
            Key = "sc-body",
            Class = "lol-col gap-2 pt-2 border-t",
            Style = "border-color:var(--lol-border-subtle);",
            Children = new NodeList(bodyChildren)
        });

        return new Div
        {
            Class = "lol-sc-card",
            Children = new NodeList(cardChildren)
        };
    }
}
