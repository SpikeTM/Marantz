namespace MarantzDesktopControl.Models;

public sealed class NetAudioStatus
{
    public string NowPlaying { get; init; } = string.Empty;
    public string Track { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public string Station { get; init; } = string.Empty;
    public bool HasAlbumArt { get; init; }
    public string AlbumArtUrl { get; init; } = string.Empty;
}
