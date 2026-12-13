using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Text.RegularExpressions;
using MarantzDesktopControl.Models;

namespace MarantzDesktopControl.Services;

public sealed class MarantzReceiverClient : IDisposable
{
    private static readonly Regex ValueRegex = new("<(?<key>[A-Za-z0-9_]+)><value>(?<value>.*?)</value></\\k<key>>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex NetLineRegex = new("<szLine>\\s*(?<block>.*?)\\s*</szLine>", RegexOptions.Singleline | RegexOptions.Compiled);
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
        using var content = new FormUrlEncodedContent(payload);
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
            MuteState = GetValue(map, "Mute", "UNKNOWN")
        };
    }

    public async Task<NetAudioStatus> GetNetAudioStatusAsync(CancellationToken cancellationToken = default)
    {
        string xml = await GetStringFromReceiverAsync("goform/formNetAudio_StatusXml.xml?ZoneName=MAIN%20ZONE&Login=self", cancellationToken);
        string nowPlaying = ExtractNowPlaying(xml);

        return new NetAudioStatus
        {
            NowPlaying = nowPlaying
        };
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
        string xml = await GetStringFromReceiverAsync($"goform/formMainZone_MainZoneXml.xml?ZoneName={Uri.EscapeDataString(zoneName)}", cancellationToken);
        List<CommandOption> result = new();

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
                "IRADIO" => "Internet Radio",
                "SERVER" => "Media Server",
                "FAVORITES" => "Favorites",
                "PANDORA" => "Pandora",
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

        List<string> menuLines = [];
        Match lineBlock = NetLineRegex.Match(xml);
        if (lineBlock.Success)
        {
            menuLines = LineValueRegex.Matches(lineBlock.Groups["block"].Value)
                .Select(m => WebUtility.HtmlDecode(m.Groups["value"].Value).Trim())
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .ToList();
        }

        return new NetAudioMenu
        {
            NetFunction = GetValue(map, "NetFuncSelect", string.Empty),
            PlaybackStatus = GetValue(map, "NetAudioStatus", string.Empty),
            MenuLines = menuLines,
            CursorLine = int.TryParse(GetValue(map, "CurLine", "0"), out int cl) ? cl : 0,
            TotalLines = int.TryParse(GetValue(map, "TotalLine", "0"), out int tl) ? tl : 0,
            ListLayer = int.TryParse(GetValue(map, "ListLayer", "0"), out int ll) ? ll : 0
        };
    }

    public async Task SendNetAudioCommandAsync(string command, CancellationToken cancellationToken = default)
    {
        Dictionary<string, string> payload = BuildCommandPayload(command);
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

    private static string ExtractNowPlaying(string xml)
    {
        Match lineBlock = NetLineRegex.Match(xml);
        if (!lineBlock.Success)
        {
            return string.Empty;
        }

        string block = lineBlock.Groups["block"].Value;
        List<string> values = LineValueRegex.Matches(block)
            .Select(m => WebUtility.HtmlDecode(m.Groups["value"].Value).Trim())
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
            string value = WebUtility.HtmlDecode(match.Groups["value"].Value).Trim();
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
