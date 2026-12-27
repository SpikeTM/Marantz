namespace MarantzDesktopControl.Models;

public sealed class StreamingItem
{
    public string Name { get; init; } = string.Empty;
    public int SourceId { get; init; }
    public string ContainerId { get; init; } = string.Empty;
    public string MediaId { get; init; } = string.Empty;
    public bool IsContainer { get; init; }
    public bool IsPlayable { get; init; }
    public string ItemType { get; init; } = string.Empty;
    public int LegacyIndex { get; init; }

    public string DisplayLabel => IsContainer && !IsPlayable
        ? $"[Folder] {Name}"
        : Name;

    public override string ToString() => DisplayLabel;
}
