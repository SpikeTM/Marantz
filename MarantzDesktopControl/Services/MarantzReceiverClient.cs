using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Text.RegularExpressions;
using MarantzDesktopControl.Models;

namespace MarantzDesktopControl.Services;

public sealed class MarantzReceiverClient : IDisposable
{
    private static readonly Regex ValueRegex = new("<(?<key>[A-Za-z0-9_]+)>\\s*<value>(?<value>.*?)</value>\\s*</\\k<key>>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex NetLineRegex = new("<szLine>\\s*(?<block>.*?)\\s*</szLine>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex ChFlagRegex = new("<chFlag>\\s*(?<block>.*?)\\s*</chFlag>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex InputFuncListRegex = new("<InputFuncList>\\s*(?<block>.*?)\\s*</InputFuncList>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex RenameSourceRegex = new("<RenameSource>\\s*(?<block>.*?)\\s*</RenameSource>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex SourceDeleteRegex = new("<SourceDelete>\\s*(?<block>.*?)\\s*</SourceDelete>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex LineValueRegex = new("<value>(?<value>.*?)</value>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex IndexedValueRegex = new("<value\\s+index='(?<index>[^']+)'(?:\\s+table='(?<table>[^']*)')?.*?>(?<value>.*?)</value>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex ListBlockRegex = new("<(?<name>[A-Za-z0-9_]+Lists)>\\s*(?<block>.*?)\\s*</\\k<name>>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex NetCommandRegex = new("<L\\dCol\\d_CMD><value>(?<cmd>[^<]+)</value></L\\dCol\\d_CMD>", RegexOptions.Singleline | RegexOptions.Compiled);

    private readonly HttpClient _httpClient;
    private readonly List<Uri> _candidateBaseUris;
    private readonly SemaphoreSlim _resolveLock = new(1, 1);
    private Uri? _resolvedBaseUri;

    public Uri? ResolvedBaseUri => _resolvedBaseUri;

    public MarantzReceiverClient(string receiverIp)
    {
        if (string.IsNullOrWhiteSpace(receiverIp))
        {
            throw new ArgumentException("Receiver IP is required.", nameof(receiverIp));
        }

        _candidateBaseUris = BuildCandidateBaseUris(receiverIp.Trim());

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            PooledConnectionLifetime = TimeSpan.Zero,
            SslOptions = new SslClientAuthenticationOptions
            {
                // Newer Marantz/Denon receivers (2016+ HEOS models such as NR1510)
                // redirect port 80 to https://<ip>:10443 with an embedded self-signed certificate.
                RemoteCertificateValidationCallback = static (_, _, _, _) => true
            }
        };

        _httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(6)
        };
    }

    private static List<Uri> BuildCandidateBaseUris(string input)
    {
        var uris = new List<Uri>();

        static void AddUnique(List<Uri> list, string raw)
        {
            if (Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri)
                && !list.Any(u => Uri.Compare(u, uri, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0))
            {
                list.Add(uri);
            }
        }

        string host;
        if (input.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || input.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            string normalized = input.TrimEnd('/') + "/";
            AddUnique(uris, normalized);
            host = Uri.TryCreate(normalized, UriKind.Absolute, out Uri? parsed) ? parsed.Host : input;
        }
        else if (Uri.TryCreate($"http://{input.TrimEnd('/')}/", UriKind.Absolute, out Uri? parsedHostPort)
                 && !parsedHostPort.IsDefaultPort)
        {
            string scheme = parsedHostPort.Port is 443 or 10443 ? "https" : "http";
            AddUnique(uris, $"{scheme}://{parsedHostPort.Host}:{parsedHostPort.Port}/");
            host = parsedHostPort.Host;
        }
        else
        {
            host = input.TrimEnd('/');
        }

        // Standard Marantz/Denon receiver endpoints:
        // - Port 8080 (HTTP): 2016+ HEOS-era receivers (NR1510, NR1710, SR5012+, Cinema series)
        // - Port 80   (HTTP): Pre-2016 receivers (SR5010, etc.) or redirect to HTTPS:10443
        // - Port 10443 (HTTPS): Modern HEOS-era receivers with self-signed TLS
        AddUnique(uris, $"http://{host}:8080/");
        AddUnique(uris, $"http://{host}/");
        AddUnique(uris, $"https://{host}:10443/");

        return uris;
    }

    private async Task<Uri> ResolveBaseUriAsync(CancellationToken cancellationToken)
    {
        if (_resolvedBaseUri is not null)
        {
            return _resolvedBaseUri;
        }

        await _resolveLock.WaitAsync(cancellationToken);
        try
        {
            if (_resolvedBaseUri is not null)
            {
                return _resolvedBaseUri;
            }

            if (_candidateBaseUris.Count == 1)
            {
                _resolvedBaseUri = _candidateBaseUris[0];
                return _resolvedBaseUri;
            }

            // Probe all candidate endpoints in parallel and latch onto the first one
            // that returns valid Marantz/Denon receiver XML.
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var probeTasks = _candidateBaseUris
                .Select(uri => TryProbeEndpointAsync(uri, probeCts.Token))
                .ToList();

            Exception? lastError = null;
            while (probeTasks.Count > 0)
            {
                Task<(Uri? BaseUri, Exception? Error)> completed = await Task.WhenAny(probeTasks);
                probeTasks.Remove(completed);

                (Uri? baseUri, Exception? error) = await completed;
                if (baseUri is not null)
                {
                    _resolvedBaseUri = baseUri;
                    probeCts.Cancel();
                    return baseUri;
                }

                if (error is not null)
                {
                    lastError = error;
                }
            }

            if (lastError is not null)
            {
                throw lastError;
            }

            return _candidateBaseUris[0];
        }
        finally
        {
            _resolveLock.Release();
        }
    }

    private async Task<(Uri? BaseUri, Exception? Error)> TryProbeEndpointAsync(Uri baseUri, CancellationToken cancellationToken)
    {
        string[] probePaths =
        [
            "goform/formMainZone_MainZoneXml.xml",
            "goform/formMainZone_MainZoneXmlStatusLite.xml"
        ];

        Exception? lastError = null;
        foreach (string path in probePaths)
        {
            try
            {
                using HttpResponseMessage response = await _httpClient.GetAsync(new Uri(baseUri, path), cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    lastError = new HttpRequestException(
                        $"Response status code does not indicate success: {(int)response.StatusCode} ({response.ReasonPhrase}).",
                        null,
                        response.StatusCode);
                    continue;
                }

                string body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (LooksLikeReceiverXml(body))
                {
                    // If port 80 redirected to https://<ip>:10443/..., latch onto the final scheme+authority.
                    Uri finalUri = response.RequestMessage?.RequestUri is Uri reqUri
                        ? new Uri(reqUri.GetLeftPart(UriPartial.Authority) + "/")
                        : baseUri;
                    return (finalUri, null);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return (null, null);
            }
            catch (Exception ex)
            {
                lastError = ex;
                break; // Connection/SSL error on this baseUri — no need to try second path on same port.
            }
        }

        return (null, lastError);
    }

    private static bool LooksLikeReceiverXml(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        return body.Contains("<item>", StringComparison.OrdinalIgnoreCase)
            && (body.Contains("MasterVolume", StringComparison.OrdinalIgnoreCase)
                || body.Contains("ZonePower", StringComparison.OrdinalIgnoreCase)
                || body.Contains("InputFuncSelect", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<string> GetStringFromReceiverAsync(string relativePath, CancellationToken cancellationToken)
    {
        Uri baseUri = await ResolveBaseUriAsync(cancellationToken);
        return await _httpClient.GetStringAsync(new Uri(baseUri, relativePath), cancellationToken);
    }

    private async Task PostToReceiverAsync(string relativePath, Dictionary<string, string> payload, CancellationToken cancellationToken)
    {
        Uri baseUri = await ResolveBaseUriAsync(cancellationToken);
        // Marantz/Denon goform/index.put.asp expects literal '/' inside cmd values (e.g. PutZone_InputFunction/PANDORA),
        // NOT '%2F' produced by FormUrlEncodedContent.
        string formBody = string.Join("&", payload.Select(kv =>
            $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value).Replace("%2F", "/", StringComparison.OrdinalIgnoreCase)}"));
        using var content = new StringContent(formBody, System.Text.Encoding.UTF8, "application/x-www-form-urlencoded");
        using HttpResponseMessage response = await _httpClient.PostAsync(new Uri(baseUri, relativePath), content, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public async Task<MainZoneStatus> GetMainZoneStatusAsync(CancellationToken cancellationToken = default)
        => await GetZoneStatusAsync("MAIN ZONE", cancellationToken);

    public async Task<MainZoneStatus> GetZoneStatusAsync(string zoneName, CancellationToken cancellationToken = default)
    {
        string xml;
        try
        {
            xml = await GetStringFromReceiverAsync($"goform/formMainZone_MainZoneXml.xml?ZoneName={Uri.EscapeDataString(zoneName)}", cancellationToken);
        }
        catch (HttpRequestException) when (string.Equals(zoneName, "MAIN ZONE", StringComparison.OrdinalIgnoreCase))
        {
            xml = await GetStringFromReceiverAsync("goform/formMainZone_MainZoneXmlStatusLite.xml", cancellationToken);
        }

        Dictionary<string, string> map = ParseValueMap(xml);

        return new MainZoneStatus
        {
            ZoneName = GetValue(map, "RenameZone", zoneName),
            ZonePower = GetValue(map, "ZonePower", "UNKNOWN"),
            InputSource = GetValue(map, "InputFuncSelect", "UNKNOWN"),
            Volume = GetValue(map, "MasterVolume", "--"),
            MuteState = GetValue(map, "Mute", "UNKNOWN"),
            SurroundMode = GetValue(map, "selectSurround", string.Empty)
        };
    }

    public async Task<NetAudioStatus> GetNetAudioStatusAsync(CancellationToken cancellationToken = default)
    {
        string xml = await GetStringFromReceiverAsync("goform/formNetAudio_StatusXml.xml?ZoneName=MAIN%20ZONE&Login=self", cancellationToken);
        Dictionary<string, string> map = ParseValueMap(xml);
        string station = GetValue(map, "NetPlayingTitle", string.Empty);
        bool hasArt = string.Equals(GetValue(map, "Art", "0"), "2", StringComparison.OrdinalIgnoreCase);

        // When the receiver is on the "Now Playing" screen, szLine[1..2] hold Track and Artist.
        string track = string.Empty;
        string artist = string.Empty;
        Match lineBlock = NetLineRegex.Match(xml);
        if (lineBlock.Success)
        {
            List<string> lines = LineValueRegex.Matches(lineBlock.Groups["block"].Value)
                .Select(m => DecodeXmlText(m.Groups["value"].Value))
                .ToList();

            if (lines.Count > 2 && string.Equals(lines[0], "Now Playing", StringComparison.OrdinalIgnoreCase))
            {
                track = lines[1];
                artist = lines[2];
            }
        }

        string trackArtist = string.Join(" - ", new[] { track, artist }.Where(s => !string.IsNullOrWhiteSpace(s)));
        string nowPlaying = !string.IsNullOrWhiteSpace(station) && !string.IsNullOrWhiteSpace(trackArtist)
            ? $"{station} | {trackArtist}"
            : !string.IsNullOrWhiteSpace(station)
                ? station
                : ExtractNowPlaying(xml);

        return new NetAudioStatus
        {
            NowPlaying = nowPlaying,
            Track = track,
            Artist = artist,
            Station = station,
            HasAlbumArt = hasArt
        };
    }

    public async Task<byte[]?> GetAlbumArtBytesAsync(string? externalUrl = null, CancellationToken cancellationToken = default)
    {
        try
        {
            Uri targetUri;
            if (!string.IsNullOrWhiteSpace(externalUrl) && Uri.TryCreate(externalUrl, UriKind.Absolute, out Uri? absUri))
            {
                targetUri = absUri;
            }
            else
            {
                Uri baseUri = await ResolveBaseUriAsync(cancellationToken);
                long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                targetUri = new Uri(baseUri, $"NetAudio/art.asp-jpg?{ts}");
            }

            using HttpResponseMessage response = await _httpClient.GetAsync(targetUri, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            byte[] bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            return bytes.Length > 100 ? bytes : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task SendDirectCommandAsync(string directCommand, CancellationToken cancellationToken = default)
    {
        await GetStringFromReceiverAsync($"goform/formiPhoneAppDirect.xml?{Uri.EscapeDataString(directCommand)}", cancellationToken);
    }

    public async Task SelectNetServiceAsync(string serviceCode, CancellationToken cancellationToken = default)
    {
        // First send the direct AVR command (works reliably across pre-2016 and 2016+ models via HTTP GET).
        try
        {
            await GetStringFromReceiverAsync($"goform/formiPhoneAppDirect.xml?SI{Uri.EscapeDataString(serviceCode)}", cancellationToken);
        }
        catch
        {
            // Fall through to NetAudio/index.put.asp below.
        }

        // Also post to NetAudio/index.put.asp (mirrors the receiver's own Web UI).
        Dictionary<string, string> payload = BuildCommandPayload($"PutZone_InputFunction/{serviceCode}");
        payload["ZoneName"] = "MAIN ZONE";
        await PostToReceiverAsync("NetAudio/index.put.asp", payload, cancellationToken);
    }

    public async Task SendMainZoneCommandAsync(string command, CancellationToken cancellationToken = default)
        => await SendZoneCommandAsync("MAIN ZONE", command, cancellationToken);

    public async Task SendZoneCommandAsync(string zoneName, string command, CancellationToken cancellationToken = default)
    {
        Dictionary<string, string> payload = BuildCommandPayload(command);
        payload["ZoneName"] = zoneName;
        await PostToReceiverAsync("MainZone/index.put.asp", payload, cancellationToken);
    }

    public async Task SendMainZoneCommandsAsync(IEnumerable<string> commands, CancellationToken cancellationToken = default)
    {
        Dictionary<string, string> payload = BuildCommandPayload(commands.ToArray());
        await PostToReceiverAsync("MainZone/index.put.asp", payload, cancellationToken);
    }

    public async Task<IReadOnlyList<CommandOption>> GetDiscoveredSourcesAsync(string zoneName, CancellationToken cancellationToken = default)
    {
        List<CommandOption> result = new();

        // Primary source list: formMainZone_MainZoneXmlStatus.xml has <InputFuncList> + <RenameSource> + <SourceDelete>.
        try
        {
            string statusXml = await GetStringFromReceiverAsync(
                $"goform/formMainZone_MainZoneXmlStatus.xml?ZoneName={Uri.EscapeDataString(zoneName)}",
                cancellationToken);

            Match funcMatch = InputFuncListRegex.Match(statusXml);
            if (funcMatch.Success)
            {
                List<string> rawCodes = LineValueRegex.Matches(funcMatch.Groups["block"].Value)
                    .Select(m => WebUtility.HtmlDecode(m.Groups["value"].Value).Trim())
                    .ToList();

                List<string> renames = [];
                Match renameMatch = RenameSourceRegex.Match(statusXml);
                if (renameMatch.Success)
                {
                    // RenameSource nests <value><value>Name</value></value>.
                    renames = Regex.Matches(renameMatch.Groups["block"].Value, "<value>\\s*(?:<value>)?(?<v>[^<]*)(?:</value>)?\\s*</value>", RegexOptions.Singleline)
                        .Select(m => WebUtility.HtmlDecode(m.Groups["v"].Value).Trim())
                        .ToList();
                }

                List<string> deletes = [];
                Match delMatch = SourceDeleteRegex.Match(statusXml);
                if (delMatch.Success)
                {
                    deletes = LineValueRegex.Matches(delMatch.Groups["block"].Value)
                        .Select(m => m.Groups["value"].Value.Trim())
                        .ToList();
                }

                for (int i = 0; i < rawCodes.Count; i++)
                {
                    if (i < deletes.Count && string.Equals(deletes[i], "DEL", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string rawCode = rawCodes[i];
                    if (string.IsNullOrWhiteSpace(rawCode))
                    {
                        continue;
                    }

                    string cmdCode = MapInputFuncToCommandCode(rawCode);
                    string label = i < renames.Count && !string.IsNullOrWhiteSpace(renames[i])
                        ? renames[i]
                        : rawCode;

                    if (result.All(x => !string.Equals(x.Code, cmdCode, StringComparison.OrdinalIgnoreCase)))
                    {
                        result.Add(new CommandOption { Code = cmdCode, Label = label });
                    }
                }
            }
        }
        catch
        {
            // Fall back to formMainZone_MainZoneXml.xml below.
        }

        if (result.Count > 0)
        {
            return result;
        }

        string xml = await GetStringFromReceiverAsync($"goform/formMainZone_MainZoneXml.xml?ZoneName={Uri.EscapeDataString(zoneName)}", cancellationToken);

        foreach (Match listMatch in ListBlockRegex.Matches(xml))
        {
            string listName = listMatch.Groups["name"].Value;
            if (!string.Equals(listName, "VideoSelectLists", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(listName, "InputFuncList", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (Match valueMatch in IndexedValueRegex.Matches(listMatch.Groups["block"].Value))
            {
                string code = WebUtility.HtmlDecode(valueMatch.Groups["index"].Value).Trim();
                string label = WebUtility.HtmlDecode(valueMatch.Groups["value"].Value).Trim();

                if (string.IsNullOrWhiteSpace(code) || string.Equals(code, "ON", StringComparison.OrdinalIgnoreCase) || string.Equals(code, "OFF", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(label))
                {
                    label = code;
                }

                if (result.All(x => !string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase)))
                {
                    result.Add(new CommandOption { Code = code, Label = label });
                }
            }
        }

        return result;
    }

    private static string MapInputFuncToCommandCode(string rawName) => rawName.Trim().ToUpperInvariant() switch
    {
        "CBL/SAT" => "SAT/CBL",
        "BLU-RAY" => "BD",
        "MEDIA PLAYER" => "MPLAY",
        "IPOD/USB" => "USB/IPOD",
        "NETWORK" => "NET",
        "ONLINE MUSIC" => "NET",
        "TV AUDIO" => "TV",
        "BLUETOOTH" => "BT",
        _ => rawName.Trim().ToUpperInvariant()
    };

    public async Task<IReadOnlyList<CommandOption>> GetNetworkPresetOptionsAsync(CancellationToken cancellationToken = default)
    {
        string xml = await GetStringFromReceiverAsync("goform/formNetAudio_StatusXml.xml?ZoneName=MAIN%20ZONE&Login=self", cancellationToken);
        List<CommandOption> result = new();

        foreach (Match match in NetCommandRegex.Matches(xml))
        {
            string code = WebUtility.HtmlDecode(match.Groups["cmd"].Value).Trim();
            if (string.IsNullOrWhiteSpace(code))
            {
                continue;
            }

            string label = code switch
            {
                "IRADIO" => "TuneIn / Internet Radio",
                "SERVER" => "Media Server",
                "FAVORITES" => "Favorites",
                "PANDORA" => "Pandora",
                "SPOTIFY" => "Spotify",
                "SIRIUSXM" => "SiriusXM",
                _ => code
            };

            if (result.All(x => !string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase)))
            {
                result.Add(new CommandOption { Code = code, Label = label });
            }
        }

        return result;
    }

    public async Task<NetAudioMenu> GetNetAudioMenuAsync(CancellationToken cancellationToken = default)
    {
        string xml = await GetStringFromReceiverAsync(
            "goform/formNetAudio_StatusXml.xml?ZoneName=MAIN%20ZONE&Login=self", cancellationToken);

        Dictionary<string, string> map = ParseValueMap(xml);

        List<string> rawLines = [];
        Match lineBlock = NetLineRegex.Match(xml);
        if (lineBlock.Success)
        {
            rawLines = LineValueRegex.Matches(lineBlock.Groups["block"].Value)
                .Select(m => DecodeXmlText(m.Groups["value"].Value))
                .ToList();
        }

        List<int> flags = [];
        Match flagBlock = ChFlagRegex.Match(xml);
        if (flagBlock.Success)
        {
            flags = LineValueRegex.Matches(flagBlock.Groups["block"].Value)
                .Select(m => int.TryParse(m.Groups["value"].Value.Trim(), out int f) ? f : 0)
                .ToList();
        }

        string title = rawLines.Count > 0 ? rawLines[0] : string.Empty;
        string footer = string.Empty;
        List<string> menuLines = [];
        int cursorLine = 0;

        if (flags.Count == rawLines.Count && flags.Count > 1)
        {
            // Line 0 is the menu header; lines with chFlag != 0 (1=playable, 2=folder, 8=cursor) are selectable items,
            // and (chFlag & 8) != 0 marks the active cursor line.
            for (int i = 1; i < rawLines.Count; i++)
            {
                string text = rawLines[i];
                int flag = flags[i];

                if (flag != 0 && !string.IsNullOrWhiteSpace(text))
                {
                    menuLines.Add(text);
                    if ((flag & 8) != 0)
                    {
                        cursorLine = menuLines.Count;
                    }
                }
                else if (flag == 0 && !string.IsNullOrWhiteSpace(text))
                {
                    footer = text;
                }
            }
        }
        else
        {
            menuLines = rawLines.Where(v => !string.IsNullOrWhiteSpace(v)).ToList();
            cursorLine = int.TryParse(GetValue(map, "CurLine", "0"), out int cl) ? cl : 0;
        }

        bool isTopMenu = string.Equals(GetValue(map, "NetworkNewTop", "0"), "1", StringComparison.OrdinalIgnoreCase);
        int listLayer = map.TryGetValue("ListLayer", out string? rawLayer) && int.TryParse(rawLayer, out int parsedLayer)
            ? parsedLayer
            : (isTopMenu ? 0 : (menuLines.Count > 0 ? 1 : 0));

        return new NetAudioMenu
        {
            NetFunction = GetValue(map, "NetFuncSelect", string.Empty),
            Title = title,
            Footer = footer,
            NowPlayingTitle = GetValue(map, "NetPlayingTitle", string.Empty),
            PlaybackStatus = GetValue(map, "NetAudioStatus", string.Empty),
            MenuLines = menuLines,
            CursorLine = cursorLine,
            TotalLines = map.TryGetValue("TotalLine", out string? rawTotal) && int.TryParse(rawTotal, out int parsedTotal) ? parsedTotal : menuLines.Count,
            ListLayer = listLayer
        };
    }

    public async Task SendNetAudioCommandAsync(string command, CancellationToken cancellationToken = default)
    {
        await SendNetAudioCommandsAsync([command], cancellationToken);
    }

    public async Task SendNetAudioCommandsAsync(IEnumerable<string> commands, CancellationToken cancellationToken = default)
    {
        Dictionary<string, string> payload = BuildCommandPayload(commands.ToArray());
        payload["ZoneName"] = "MAIN ZONE";
        payload["Login"] = "self";
        await PostToReceiverAsync("NetAudio/index.put.asp", payload, cancellationToken);
    }

    private static Dictionary<string, string> BuildCommandPayload(params string[] commands)
    {
        if (commands.Length == 0)
        {
            throw new ArgumentException("At least one command is required.", nameof(commands));
        }

        var payload = new Dictionary<string, string>(StringComparer.Ordinal);
        int index = 0;
        foreach (string command in commands.Where(c => !string.IsNullOrWhiteSpace(c)))
        {
            payload[$"cmd{index}"] = command;
            index++;
        }

        if (index == 0)
        {
            throw new ArgumentException("No valid commands were provided.", nameof(commands));
        }

        payload[$"cmd{index}"] = "aspMainZone_WebUpdateStatus/";
        return payload;
    }

    private static string DecodeXmlText(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        // Marantz XML often double-encodes apostrophes as "&amp;apos;".
        string decoded = WebUtility.HtmlDecode(raw);
        if (decoded.Contains('&'))
        {
            decoded = WebUtility.HtmlDecode(decoded);
        }

        return decoded.Trim();
    }

    private static string ExtractNowPlaying(string xml)
    {
        Match lineBlock = NetLineRegex.Match(xml);
        if (!lineBlock.Success)
        {
            return string.Empty;
        }

        string block = lineBlock.Groups["block"].Value;
        List<string> values = LineValueRegex.Matches(block)
            .Select(m => DecodeXmlText(m.Groups["value"].Value))
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .ToList();

        if (values.Count == 0)
        {
            return string.Empty;
        }

        return string.Join(" | ", values.Take(3));
    }

    private static Dictionary<string, string> ParseValueMap(string xml)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in ValueRegex.Matches(xml))
        {
            string key = match.Groups["key"].Value;
            string value = DecodeXmlText(match.Groups["value"].Value);
            map[key] = value;
        }

        return map;
    }

    private static string GetValue(IReadOnlyDictionary<string, string> map, string key, string fallback)
    {
        return map.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : fallback;
    }

    public void Dispose()
    {
        _httpClient.Dispose();
        _resolveLock.Dispose();
    }
}
