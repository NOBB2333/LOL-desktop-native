namespace LolDesktop.Core.Logic;

public sealed class ErrorQueue
{
    public const int MaxPendingErrors = 8;
    private readonly List<string> _items = [];

    public string? Current => _items.Count > 0 ? _items[0] : null;
    public int PendingCount => Math.Max(0, _items.Count - 1);
    public IReadOnlyList<string> Items => _items;

    public void Push(string message)
    {
        string trimmed = (message ?? "").Trim();
        if (trimmed.Length == 0) return;
        _items.Remove(trimmed);
        _items.Insert(0, trimmed);
        if (_items.Count > MaxPendingErrors)
            _items.RemoveRange(MaxPendingErrors, _items.Count - MaxPendingErrors);
    }

    public void Dismiss()
    {
        if (_items.Count > 0) _items.RemoveAt(0);
    }

    public void Clear() => _items.Clear();
}
