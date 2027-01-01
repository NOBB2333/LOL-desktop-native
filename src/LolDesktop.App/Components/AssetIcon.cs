using AwAUI.UI;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Cached LCU/CDragon icon component with synchronous PeekSource() (zero flicker on re-render)
/// and clean monogram fallback when offline or unavailable.
/// </summary>
public sealed partial class AssetIcon : Component
{
    public ILolBackend? Backend { get; set; }
    public string Kind { get; set; } = "champion";
    public long AssetId { get; set; }
    public string? AssetPath { get; set; }
    public string Label { get; set; } = "";
    public string Size { get; set; } = "md"; // sm | md | lg | xl | item
    public bool Round { get; set; }
    public bool Dimmed { get; set; }

    protected override bool PropsEqual(Component other) => other is AssetIcon o
        && ReferenceEquals(Backend, o.Backend)
        && string.Equals(Kind, o.Kind, StringComparison.Ordinal)
        && AssetId == o.AssetId
        && string.Equals(AssetPath, o.AssetPath, StringComparison.Ordinal)
        && string.Equals(Size, o.Size, StringComparison.Ordinal)
        && Round == o.Round
        && Dimmed == o.Dimmed
        && string.Equals(Label, o.Label, StringComparison.Ordinal);

    protected override void AdoptProps(Component other)
    {
        var o = (AssetIcon)other;
        Backend = o.Backend;
        Kind = o.Kind;
        AssetId = o.AssetId;
        AssetPath = o.AssetPath;
        Label = o.Label;
        Size = o.Size;
        Round = o.Round;
        Dimmed = o.Dimmed;
        TriggerLoadIfNeeded();
    }

    private readonly State<ImageSource?> _source = new((ImageSource?)null);
    private ILolBackend? _loadedBackend;
    private string _loadedKey = "";
    private string _sourceKey = "";
    private int _loadGeneration;
    private bool _mounted;

    protected override void OnMount()
    {
        _mounted = true;
        TriggerLoadIfNeeded();
    }

    protected override void OnUnmount() => _mounted = false;

    private void TriggerLoadIfNeeded()
    {
        if (Backend is null || (AssetId <= 0 && string.IsNullOrWhiteSpace(AssetPath)))
        {
            _loadGeneration++;
            _loadedBackend = null;
            _loadedKey = "";
            _sourceKey = "";
            if (_source.Peek() is not null) _source.Value = null;
            return;
        }

        string key = UiAssetCache.KeyFor(Kind, AssetId, AssetPath);
        ImageSource? cached = UiAssetCache.PeekSource(key);
        if (cached is not null)
        {
            _loadGeneration++;
            _loadedBackend = Backend;
            _loadedKey = key;
            _sourceKey = key;
            if (!ReferenceEquals(_source.Peek(), cached)) _source.Value = cached;
            return;
        }

        // Wait until mounted so an in-flight completion can never be dropped while _mounted == false
        // after latching _loadedKey.
        if (!_mounted)
        {
            if (_sourceKey != key)
            {
                _loadGeneration++;
                _loadedBackend = null;
                _loadedKey = "";
                _sourceKey = "";
                if (_source.Peek() is not null) _source.Value = null;
            }
            return;
        }

        if (_loadedKey == key && ReferenceEquals(_loadedBackend, Backend)) return;

        int gen = ++_loadGeneration;
        _loadedBackend = Backend;
        _loadedKey = key;
        if (_sourceKey != key)
        {
            _sourceKey = "";
            if (_source.Peek() is not null) _source.Value = null;
        }

        ILolBackend backend = Backend;
        string kind = Kind;
        long id = AssetId;
        string? path = AssetPath;
        _ = Task.Run(async () =>
        {
            ImageSource? loaded = await UiAssetCache.GetOrLoadAsync(backend, kind, id, path).ConfigureAwait(false);
            UiDispatcher.Post(() =>
            {
                if (gen != _loadGeneration) return;
                if (loaded is not null)
                {
                    if (!_mounted)
                    {
                        _loadedKey = "";
                        _loadedBackend = null;
                        return;
                    }
                    _sourceKey = key;
                    _source.Value = loaded;
                }
                else
                {
                    // Clear latch on transient null so subsequent AdoptProps/OnMount calls can retry.
                    _loadedKey = "";
                    _loadedBackend = null;
                }
            });
        });
    }

    protected override Node Build()
    {
        string sizeCls = Size switch
        {
            "2xs" => "lol-icon-2xs",
            "xs" => "lol-icon-xs",
            "sm" => "lol-icon-sm",
            "lg" => "lol-icon-lg",
            "xl" => "lol-icon-xl",
            "item" => "lol-item-slot",
            _ => "lol-icon-md"
        };
        string frameCls = Round ? $"lol-icon-frame lol-icon-round {sizeCls}" : $"lol-icon-frame {sizeCls}";

        // Always read _source.Value to preserve reactive subscription, then fall back to the shared cache.
        ImageSource? stateSrc = _source.Value;
        string key = Backend is not null && (AssetId > 0 || !string.IsNullOrWhiteSpace(AssetPath))
            ? UiAssetCache.KeyFor(Kind, AssetId, AssetPath)
            : "";
        ImageSource? src = (stateSrc is not null && _sourceKey == key) ? stateSrc : null;
        if (src is null && key.Length > 0)
            src = UiAssetCache.PeekSource(key);
        if (src is not null)
        {
            return new Div
            {
                Class = frameCls,
                Children =
                [
                    new AwAUI.UI.Image
                    {
                        Source = src,
                        Class = Dimmed ? "w-full h-full opacity-45" : "w-full h-full"
                    }
                ]
            };
        }

        string monogram = string.IsNullOrWhiteSpace(Label)
            ? (AssetId > 0 ? (AssetId % 100).ToString() : "·")
            : Label.Trim()[..Math.Min(1, Label.Trim().Length)];
        return new Div
        {
            Class = frameCls,
            Children = [new Text(monogram) { Class = "lol-caption font-bold" }]
        };
    }
}
