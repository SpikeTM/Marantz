using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MarantzDesktopControl.Models;

namespace MarantzDesktopControl.Services;

/// <summary>
/// Free Internet Radio search (Radio Browser directory) + direct DLNA/UPnP AVTransport casting
/// for pre-2016 Marantz/Denon receivers (such as SR5010) where vTuner is retired.
/// </summary>
public sealed class RadioBrowserUpnpService
{
    private static readonly string[] RadioBrowserMirrors =
    [
        "https://de1.api.radio-browser.info",
        "https://fi1.api.radio-browser.info",
        "https://at1.api.radio-browser.info"
    ];

    private static readonly HttpClient InternetHttp = CreateHttpClient(TimeSpan.FromSeconds(8));
    private static readonly HttpClient LanHttp = CreateHttpClient(TimeSpan.FromSeconds(4));

    private readonly Dictionary<string, Uri> _avTransportCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _artworkCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> IgnoredArtworkQueries = new(StringComparer.OrdinalIgnoreCase)
    {
        "Media Server", "No active stream", "AirPlay", "Spotify", "Pandora",
        "Online Music", "Favorites", "Internet Radio", "Bluetooth", "iPod/USB",
        "Now Playing", "Tuner", "NET", "SERVER", "IRADIO"
    };

    /// <summary>
    /// Looks up high-resolution (600x600) album artwork for a playing radio track via the public iTunes Search API.
    /// </summary>
    public async Task<string> LookupTrackArtworkUrlAsync(string trackText, string artistText, CancellationToken cancellationToken = default)
    {
        string query = string.Join(" ", new[] { artistText, trackText }.Where(s => !string.IsNullOrWhiteSpace(s))).Trim();
        if (string.IsNullOrWhiteSpace(query)
            || IgnoredArtworkQueries.Contains(query)
            || IgnoredArtworkQueries.Contains(trackText.Trim())
            || query.Contains("MP3", StringComparison.OrdinalIgnoreCase)
            || query.Contains("128k", StringComparison.OrdinalIgnoreCase)
            || query.Contains("192k", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        if (_artworkCache.TryGetValue(query, out string? cached))
        {
            return cached;
        }

        try
        {
            string url = $"https://itunes.apple.com/search?term={Uri.EscapeDataString(query)}&media=music&entity=song&limit=1";
            string json = await InternetHttp.GetStringAsync(url, cancellationToken);
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("results", out JsonElement results)
                && results.ValueKind == JsonValueKind.Array
                && results.GetArrayLength() > 0)
            {
                string art100 = GetString(results[0], "artworkUrl100");
                if (!string.IsNullOrWhiteSpace(art100))
                {
                    string highRes = art100.Replace("100x100bb", "600x600bb", StringComparison.OrdinalIgnoreCase);
                    _artworkCache[query] = highRes;
                    return highRes;
                }
            }
        }
        catch
        {
            // Non-fatal — fall back to station logo or music note placeholder.
        }

        _artworkCache[query] = string.Empty;
        return string.Empty;
    }

    private static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            PooledConnectionLifetime = TimeSpan.Zero,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = static (_, _, _, _) => true
            }
        };

        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DesktopRemoteForMarantzAVR/1.0");
        return client;
    }

    public async Task<IReadOnlyList<StreamingItem>> GetTopStationsAsync(CancellationToken cancellationToken = default)
    {
        string path = "/json/stations/search?limit=40&order=votes&reverse=true&hidebroken=true&codec=MP3";
        return await QueryStationsAsync(path, cancellationToken);
    }

    public async Task<IReadOnlyList<StreamingItem>> SearchStationsAsync(string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return await GetTopStationsAsync(cancellationToken);
        }

        string encoded = Uri.EscapeDataString(query.Trim());
        IReadOnlyList<StreamingItem> byName = await QueryStationsAsync(
            $"/json/stations/search?name={encoded}&limit=40&order=votes&reverse=true&hidebroken=true",
            cancellationToken);

        if (byName.Count > 0)
        {
            return byName;
        }

        // Fall back to genre/tag search (e.g. "jazz", "r&b", "80s", "news").
        return await QueryStationsAsync(
            $"/json/stations/search?tag={encoded}&limit=40&order=votes&reverse=true&hidebroken=true",
            cancellationToken);
    }

    private async Task<IReadOnlyList<StreamingItem>> QueryStationsAsync(string relativePath, CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        foreach (string mirror in RadioBrowserMirrors)
        {
            try
            {
                string json = await InternetHttp.GetStringAsync(mirror + relativePath, cancellationToken);
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var items = new List<StreamingItem>();
                foreach (JsonElement el in doc.RootElement.EnumerateArray())
                {
                    string name = GetString(el, "name").Trim();
                    string url = GetString(el, "url_resolved").Trim();
                    if (string.IsNullOrWhiteSpace(url))
                    {
                        url = GetString(el, "url").Trim();
                    }

                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
                    {
                        continue;
                    }

                    // Skip HLS .m3u8 playlists — legacy DLNA renderers need direct HTTP MP3/AAC streams.
                    if (url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    // Pre-2016 Marantz DLNA renderers (e.g. SR5010) require plain http:// stream URLs.
                    if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string codec = GetString(el, "codec").Trim().ToUpperInvariant();
                    string country = GetString(el, "countrycode").Trim().ToUpperInvariant();
                    string bitrate = GetString(el, "bitrate").Trim();
                    string favicon = GetString(el, "favicon").Trim();

                    string meta = string.Join(" / ", new[]
                    {
                        country,
                        string.IsNullOrWhiteSpace(codec) ? null : codec,
                        bitrate is "" or "0" ? null : $"{bitrate}k"
                    }.Where(s => !string.IsNullOrWhiteSpace(s)));

                    string displayName = string.IsNullOrWhiteSpace(meta) ? name : $"{name}  ({meta})";

                    items.Add(new StreamingItem
                    {
                        Name = displayName,
                        MediaId = url,
                        ContainerId = favicon,
                        ItemType = "radio_upnp",
                        IsPlayable = true,
                        IsContainer = false
                    });
                }

                // Prefer plain HTTP streams first (most reliable on pre-2016 Marantz DLNA renderers).
                return items
                    .OrderBy(i => i.MediaId.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ToList();
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        if (lastError is not null)
        {
            throw new InvalidOperationException($"Radio directory unavailable: {lastError.Message}", lastError);
        }

        return [];
    }

    public async Task PlayStreamOnReceiverAsync(
        string receiverIpOrUrl,
        string streamUrl,
        string stationName,
        string? logoUrl = null,
        CancellationToken cancellationToken = default)
    {
        string host = ExtractHost(receiverIpOrUrl);
        Uri controlUri = await ResolveAvTransportUriAsync(host, cancellationToken);

        // Stop any current DLNA transport cleanly first (ignore errors if already stopped).
        try
        {
            await SendSoapActionAsync(controlUri, "Stop", "<InstanceID>0</InstanceID>", cancellationToken);
        }
        catch
        {
            // Ignore stop failures when idle.
        }

        string safeTitle = WebUtility.HtmlEncode(stationName);
        string safeUrl = WebUtility.HtmlEncode(streamUrl);
        string protocolInfo = streamUrl.EndsWith(".aac", StringComparison.OrdinalIgnoreCase)
            ? "http-get:*:audio/aac:DLNA.ORG_OP=01;DLNA.ORG_CI=0"
            : "http-get:*:audio/mpeg:DLNA.ORG_PN=MP3;DLNA.ORG_OP=01;DLNA.ORG_CI=0";

        string artTag = !string.IsNullOrWhiteSpace(logoUrl)
            ? $"<upnp:albumArtURI>{WebUtility.HtmlEncode(logoUrl)}</upnp:albumArtURI>"
            : string.Empty;

        string rawDidl =
            $"<DIDL-Lite xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\" " +
            $"xmlns:dc=\"http://purl.org/dc/elements/1.1/\" " +
            $"xmlns:upnp=\"urn:schemas-upnp-org:metadata-1-0/upnp/\">" +
            $"<item id=\"0\" parentID=\"-1\" restricted=\"1\">" +
            $"<dc:title>{safeTitle}</dc:title>" +
            $"<upnp:class>object.item.audioItem.musicTrack</upnp:class>" +
            artTag +
            $"<res protocolInfo=\"{protocolInfo}\">{safeUrl}</res>" +
            $"</item></DIDL-Lite>";

        string setUriBody =
            $"<InstanceID>0</InstanceID>" +
            $"<CurrentURI>{safeUrl}</CurrentURI>" +
            $"<CurrentURIMetaData>{WebUtility.HtmlEncode(rawDidl)}</CurrentURIMetaData>";

        await SendSoapActionAsync(controlUri, "SetAVTransportURI", setUriBody, cancellationToken);
        await SendSoapActionAsync(controlUri, "Play", "<InstanceID>0</InstanceID><Speed>1</Speed>", cancellationToken);
    }

    private async Task<Uri> ResolveAvTransportUriAsync(string host, CancellationToken cancellationToken)
    {
        if (_avTransportCache.TryGetValue(host, out Uri? cached))
        {
            return cached;
        }

        string[] descUrls =
        [
            $"http://{host}:8080/description.xml",
            $"http://{host}/description.xml",
            $"http://{host}:60006/upnp/desc/aios_device/aios_device.xml"
        ];

        foreach (string descUrl in descUrls)
        {
            try
            {
                string xml = await LanHttp.GetStringAsync(descUrl, cancellationToken);
                Match serviceMatch = Regex.Match(
                    xml,
                    @"<service>.*?AVTransport:1.*?<controlURL>(?<ctrl>[^<]+)</controlURL>.*?</service>",
                    RegexOptions.Singleline | RegexOptions.IgnoreCase);

                if (serviceMatch.Success)
                {
                    string ctrlPath = serviceMatch.Groups["ctrl"].Value.Trim();
                    Uri controlUri = new(new Uri(descUrl), ctrlPath);
                    _avTransportCache[host] = controlUri;
                    return controlUri;
                }
            }
            catch
            {
                // Try next description URL.
            }
        }

        // Standard Marantz SR5010 default fallback.
        Uri fallback = new($"http://{host}:8080/AVTransport/ctrl");
        _avTransportCache[host] = fallback;
        return fallback;
    }

    private static async Task SendSoapActionAsync(
        Uri controlUri,
        string action,
        string innerArgsXml,
        CancellationToken cancellationToken)
    {
        string soapEnvelope =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
            "<s:Body>" +
            $"<u:{action} xmlns:u=\"urn:schemas-upnp-org:service:AVTransport:1\">" +
            innerArgsXml +
            $"</u:{action}>" +
            "</s:Body>" +
            "</s:Envelope>";

        using var request = new HttpRequestMessage(HttpMethod.Post, controlUri)
        {
            Content = new StringContent(soapEnvelope, Encoding.UTF8, "text/xml")
        };
        request.Headers.Add("SOAPACTION", $"\"urn:schemas-upnp-org:service:AVTransport:1#{action}\"");

        using HttpResponseMessage response = await LanHttp.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            string errBody = await response.Content.ReadAsStringAsync(cancellationToken);
            Match descMatch = Regex.Match(errBody, "<errorDescription>(?<d>[^<]+)</errorDescription>", RegexOptions.IgnoreCase);
            Match codeMatch = Regex.Match(errBody, "<errorCode>(?<c>[^<]+)</errorCode>", RegexOptions.IgnoreCase);
            string detail = descMatch.Success
                ? $"{descMatch.Groups["d"].Value.Trim()} (code {codeMatch.Groups["c"].Value.Trim()})"
                : $"HTTP {(int)response.StatusCode}";
            throw new HttpRequestException($"UPnP {action} failed: {detail}");
        }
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

    private static string GetString(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out JsonElement val))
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
}
