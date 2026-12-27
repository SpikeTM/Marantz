using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MarantzDesktopControl.Models;

namespace MarantzDesktopControl.Services;

/// <summary>
/// Lightweight local HEOS CLI client over TCP port 1255 for 2016+ Marantz/Denon receivers
/// (e.g., NR1510, NR1710, SR5012+, Cinema series).
/// </summary>
public sealed class HeosClient : IDisposable
{
    public const int HeosPort = 1255;

    public const int SourcePandora = 1;
    public const int SourceTuneIn = 3;
    public const int SourceSpotify = 4;
    public const int SourceFavorites = 1028;

    private readonly string _host;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private TcpClient? _tcpClient;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private long? _playerId;
    private bool? _isAvailable;

    public bool IsAvailable => _isAvailable == true;

    public HeosClient(string receiverIpOrUrl)
    {
        _host = ExtractHost(receiverIpOrUrl);
    }

    private static string ExtractHost(string input)
    {
        string trimmed = input.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return uri.Host;
        }

        if (Uri.TryCreate($"http://{trimmed}", UriKind.Absolute, out Uri? parsed) && !string.IsNullOrWhiteSpace(parsed.Host))
        {
            return parsed.Host;
        }

        return trimmed;
    }

    public async Task<bool> CheckAvailabilityAsync(CancellationToken cancellationToken = default)
    {
        if (_isAvailable.HasValue)
        {
            return _isAvailable.Value;
        }

        try
        {
            long? pid = await EnsurePlayerIdAsync(cancellationToken);
            _isAvailable = pid.HasValue;
        }
        catch
        {
            _isAvailable = false;
        }

        return _isAvailable.Value;
    }

    public async Task<NetAudioStatus> GetNowPlayingAsync(CancellationToken cancellationToken = default)
    {
        long? pid = await EnsurePlayerIdAsync(cancellationToken);
        if (!pid.HasValue)
        {
            return new NetAudioStatus();
        }

        using JsonDocument? doc = await SendCommandAsync($"heos://player/get_now_playing_media?pid={pid.Value}", cancellationToken);
        if (doc is null || !doc.RootElement.TryGetProperty("payload", out JsonElement payload) || payload.ValueKind != JsonValueKind.Object)
        {
            return new NetAudioStatus();
        }

        string song = GetJsonString(payload, "song");
        string artist = GetJsonString(payload, "artist");
        string station = GetJsonString(payload, "station");
        string album = GetJsonString(payload, "album");
        string imageUrl = GetJsonString(payload, "image_url");

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(station)) parts.Add(station);
        if (!string.IsNullOrWhiteSpace(song)) parts.Add(song);
        if (!string.IsNullOrWhiteSpace(artist) && !parts.Contains(artist, StringComparer.OrdinalIgnoreCase)) parts.Add(artist);
        else if (parts.Count == 0 && !string.IsNullOrWhiteSpace(album)) parts.Add(album);

        return new NetAudioStatus
        {
            NowPlaying = string.Join(" | ", parts.Take(3)),
            Track = song,
            Artist = string.IsNullOrWhiteSpace(artist) ? album : artist,
            Station = station,
            HasAlbumArt = !string.IsNullOrWhiteSpace(imageUrl),
            AlbumArtUrl = imageUrl
        };
    }

    public async Task<string> GetNowPlayingTextAsync(CancellationToken cancellationToken = default)
        => (await GetNowPlayingAsync(cancellationToken)).NowPlaying;

    public async Task SetPlayStateAsync(string state, CancellationToken cancellationToken = default)
    {
        long pid = await RequirePlayerIdAsync(cancellationToken);
        using JsonDocument? _ = await SendCommandAsync($"heos://player/set_play_state?pid={pid}&state={Uri.EscapeDataString(state)}", cancellationToken);
    }

    public async Task PlayNextAsync(CancellationToken cancellationToken = default)
    {
        long pid = await RequirePlayerIdAsync(cancellationToken);
        using JsonDocument? _ = await SendCommandAsync($"heos://player/play_next?pid={pid}", cancellationToken);
    }

    public async Task PlayPreviousAsync(CancellationToken cancellationToken = default)
    {
        long pid = await RequirePlayerIdAsync(cancellationToken);
        using JsonDocument? _ = await SendCommandAsync($"heos://player/play_previous?pid={pid}", cancellationToken);
    }

    public async Task<IReadOnlyList<StreamingItem>> BrowseAsync(
        int sourceId,
        string? containerId = null,
        CancellationToken cancellationToken = default)
    {
        string cmd = string.IsNullOrWhiteSpace(containerId)
            ? $"heos://browse/browse?sid={sourceId}"
            : $"heos://browse/browse?sid={sourceId}&cid={Uri.EscapeDataString(containerId)}";

        using JsonDocument? doc = await SendCommandAsync(cmd, cancellationToken);
        return ParseBrowseItems(doc, sourceId, containerId);
    }

    public async Task<IReadOnlyList<StreamingItem>> SearchTuneInAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return await BrowseAsync(SourceTuneIn, null, cancellationToken);
        }

        // HEOS TuneIn search criterion id is typically 3 (Stations); query dynamically if needed.
        int scid = 3;
        try
        {
            using JsonDocument? criteriaDoc = await SendCommandAsync(
                $"heos://browse/get_search_criteria?sid={SourceTuneIn}", cancellationToken);
            if (criteriaDoc is not null
                && criteriaDoc.RootElement.TryGetProperty("payload", out JsonElement criteriaArr)
                && criteriaArr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in criteriaArr.EnumerateArray())
                {
                    if (item.TryGetProperty("scid", out JsonElement scidEl) && scidEl.TryGetInt32(out int found))
                    {
                        scid = found;
                        break;
                    }
                }
            }
        }
        catch
        {
            // Fall back to default scid=3.
        }

        string cmd = $"heos://browse/search?sid={SourceTuneIn}&search={Uri.EscapeDataString(query.Trim())}&scid={scid}";
        using JsonDocument? doc = await SendCommandAsync(cmd, cancellationToken);
        return ParseBrowseItems(doc, SourceTuneIn, null);
    }

    public async Task PlayItemAsync(StreamingItem item, CancellationToken cancellationToken = default)
    {
        long pid = await RequirePlayerIdAsync(cancellationToken);

        if (item.SourceId == SourceFavorites && !string.IsNullOrWhiteSpace(item.MediaId))
        {
            using JsonDocument? _ = await SendCommandAsync(
                $"heos://browse/play_preset?pid={pid}&preset={Uri.EscapeDataString(item.MediaId)}",
                cancellationToken);
            return;
        }

        var sb = new StringBuilder($"heos://browse/play_stream?pid={pid}&sid={item.SourceId}");
        if (!string.IsNullOrWhiteSpace(item.ContainerId))
        {
            sb.Append("&cid=").Append(Uri.EscapeDataString(item.ContainerId));
        }

        if (!string.IsNullOrWhiteSpace(item.MediaId))
        {
            sb.Append("&mid=").Append(Uri.EscapeDataString(item.MediaId));
        }

        using JsonDocument? _2 = await SendCommandAsync(sb.ToString(), cancellationToken);
    }

    private static IReadOnlyList<StreamingItem> ParseBrowseItems(JsonDocument? doc, int sourceId, string? parentCid)
    {
        var items = new List<StreamingItem>();
        if (doc is null
            || !doc.RootElement.TryGetProperty("payload", out JsonElement payload)
            || payload.ValueKind != JsonValueKind.Array)
        {
            return items;
        }

        foreach (JsonElement el in payload.EnumerateArray())
        {
            string name = GetJsonString(el, "name");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            string cid = GetJsonString(el, "cid");
            if (string.IsNullOrWhiteSpace(cid) && !string.IsNullOrWhiteSpace(parentCid))
            {
                cid = parentCid;
            }

            items.Add(new StreamingItem
            {
                Name = name,
                SourceId = sourceId,
                ContainerId = cid,
                MediaId = GetJsonString(el, "mid"),
                IsContainer = string.Equals(GetJsonString(el, "container"), "yes", StringComparison.OrdinalIgnoreCase),
                IsPlayable = string.Equals(GetJsonString(el, "playable"), "yes", StringComparison.OrdinalIgnoreCase),
                ItemType = GetJsonString(el, "type")
            });
        }

        return items;
    }

    private async Task<long> RequirePlayerIdAsync(CancellationToken cancellationToken)
    {
        long? pid = await EnsurePlayerIdAsync(cancellationToken);
        return pid ?? throw new InvalidOperationException("No HEOS player found on this receiver.");
    }

    private async Task<long?> EnsurePlayerIdAsync(CancellationToken cancellationToken)
    {
        if (_playerId.HasValue)
        {
            return _playerId.Value;
        }

        using JsonDocument? doc = await SendCommandAsync("heos://player/get_players", cancellationToken);
        if (doc is null
            || !doc.RootElement.TryGetProperty("payload", out JsonElement payload)
            || payload.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        long? fallbackPid = null;
        foreach (JsonElement player in payload.EnumerateArray())
        {
            if (!player.TryGetProperty("pid", out JsonElement pidEl) || !pidEl.TryGetInt64(out long pid))
            {
                continue;
            }

            fallbackPid ??= pid;
            string ip = GetJsonString(player, "ip");
            if (string.Equals(ip, _host, StringComparison.OrdinalIgnoreCase))
            {
                _playerId = pid;
                return pid;
            }
        }

        _playerId = fallbackPid;
        return _playerId;
    }

    private async Task<JsonDocument?> SendCommandAsync(string command, CancellationToken cancellationToken)
    {
        await _ioLock.WaitAsync(cancellationToken);
        try
        {
            await EnsureConnectedAsync(cancellationToken);
            if (_writer is null || _reader is null)
            {
                return null;
            }

            await _writer.WriteLineAsync(command.AsMemory(), cancellationToken);
            await _writer.FlushAsync(cancellationToken);

            // HEOS may send "command under process" before the actual JSON payload, or unsolicited event lines.
            string expectedCmd = ExtractCommandPath(command);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

            for (int i = 0; i < 12; i++)
            {
                string? line = await _reader.ReadLineAsync(timeoutCts.Token);
                if (line is null)
                {
                    ResetConnection();
                    return null;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(line);
                }
                catch
                {
                    continue;
                }

                if (!doc.RootElement.TryGetProperty("heos", out JsonElement heosEl))
                {
                    doc.Dispose();
                    continue;
                }

                string respCmd = GetJsonString(heosEl, "command");
                string message = GetJsonString(heosEl, "message");

                if (!string.IsNullOrEmpty(expectedCmd)
                    && !string.Equals(respCmd, expectedCmd, StringComparison.OrdinalIgnoreCase))
                {
                    doc.Dispose();
                    continue;
                }

                if (message.Contains("command under process", StringComparison.OrdinalIgnoreCase))
                {
                    doc.Dispose();
                    continue;
                }

                string result = GetJsonString(heosEl, "result");
                if (string.Equals(result, "fail", StringComparison.OrdinalIgnoreCase))
                {
                    doc.Dispose();
                    throw new InvalidOperationException($"HEOS error: {message}");
                }

                return doc;
            }

            return null;
        }
        catch
        {
            ResetConnection();
            throw;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private static string ExtractCommandPath(string command)
    {
        string stripped = command.StartsWith("heos://", StringComparison.OrdinalIgnoreCase)
            ? command["heos://".Length..]
            : command;
        int q = stripped.IndexOf('?');
        return q >= 0 ? stripped[..q] : stripped;
    }

    private async Task EnsureConnectedAsync(CancellationToken cancellationToken)
    {
        if (_tcpClient is { Connected: true } && _reader is not null && _writer is not null)
        {
            return;
        }

        ResetConnection();

        var tcp = new TcpClient();
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connectCts.CancelAfter(TimeSpan.FromSeconds(2));
        await tcp.ConnectAsync(_host, HeosPort, connectCts.Token);

        NetworkStream stream = tcp.GetStream();
        _tcpClient = tcp;
        _reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true)
        {
            NewLine = "\r\n"
        };
    }

    private void ResetConnection()
    {
        try { _writer?.Dispose(); } catch { }
        try { _reader?.Dispose(); } catch { }
        try { _tcpClient?.Dispose(); } catch { }
        _writer = null;
        _reader = null;
        _tcpClient = null;
    }

    private static string GetJsonString(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out JsonElement val))
        {
            return string.Empty;
        }

        return val.ValueKind switch
        {
            JsonValueKind.String => val.GetString() ?? string.Empty,
            JsonValueKind.Number => val.GetRawText(),
            _ => string.Empty
        };
    }

    public void Dispose()
    {
        ResetConnection();
        _ioLock.Dispose();
    }
}
