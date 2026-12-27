using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using SkiaSharp;

namespace StorageDb;

/// <summary>
/// Finds a product name and pictures for an EAN using DuckDuckGo's HTML-only search
/// (html.duckduckgo.com): result titles become name suggestions, and the preview image
/// (og:image) of the top result pages becomes picture suggestions.
/// </summary>
public static partial class EanLookup
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var h = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            ConnectCallback = ConnectPublicOnly,
        }) { Timeout = TimeSpan.FromSeconds(10) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0 Safari/537.36");
        h.DefaultRequestHeaders.AcceptLanguage.ParseAdd("cs,en;q=0.8");
        return h;
    }

    // Image URLs come from web pages, so never let them reach this machine or the local network.
    private static async ValueTask<Stream> ConnectPublicOnly(SocketsHttpConnectionContext ctx, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct);
        var ip = addresses.FirstOrDefault(IsPublic)
            ?? throw new HttpRequestException($"Blocked non-public address for {ctx.DnsEndPoint.Host}");
        var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(ip, ctx.DnsEndPoint.Port), ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    private static bool IsPublic(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return !(ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6Multicast);
        var b = ip.GetAddressBytes();
        return !(b[0] == 10 || b[0] == 127 || b[0] == 0 || b[0] >= 224
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 100 && b[1] >= 64 && b[1] <= 127));
    }

    public record Result(string Title, string Url, string Snippet);
    public record Lookup(string Code, List<string> Names, List<string> Images, List<Result> Results);

    public static async Task<Lookup> Find(string code, CancellationToken ct)
    {
        var html = await Search(code, ct);
        var results = ParseResults(html).Take(10).ToList();

        var names = results
            .Select(r => CleanTitle(r.Title, code))
            .Where(n => n.Length >= 3)
            .DistinctBy(n => n.ToLowerInvariant())
            .Take(6)
            .ToList();

        // preview images of the top result pages, fetched in parallel
        var pages = results.Take(5).Select(r => PageImage(r.Url, ct));
        var images = (await Task.WhenAll(pages)).OfType<string>().Distinct().Take(6).ToList();

        return new Lookup(code, names, images, results);
    }

    private static async Task<string> Search(string query, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://html.duckduckgo.com/html/")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["q"] = query, ["kl"] = "cz-cs" }),
        };
        using var res = await Http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadAsStringAsync(ct);
    }

    private static IEnumerable<Result> ParseResults(string html)
    {
        foreach (Match m in ResultRegex().Matches(html))
        {
            var url = DecodeLink(WebUtility.HtmlDecode(m.Groups["href"].Value));
            if (url is null || url.Contains("duckduckgo.com/y.js")) continue;   // ads
            var title = Text(m.Groups["title"].Value);
            var rest = html.AsSpan(m.Index + m.Length, Math.Min(3000, html.Length - m.Index - m.Length)).ToString();
            var snippet = SnippetRegex().Match(rest) is { Success: true } s ? Text(s.Groups[1].Value) : "";
            yield return new Result(title, url, snippet);
        }
    }

    // DuckDuckGo wraps links as //duckduckgo.com/l/?uddg=<encoded target>
    private static string? DecodeLink(string href)
    {
        if (href.StartsWith("//")) href = "https:" + href;
        if (!Uri.TryCreate(href, UriKind.Absolute, out var uri)) return null;
        if (uri.Host.EndsWith("duckduckgo.com") && uri.AbsolutePath.StartsWith("/l/"))
        {
            var q = System.Web.HttpUtility.ParseQueryString(uri.Query)["uddg"];
            return q is not null && Uri.TryCreate(q, UriKind.Absolute, out var target) ? target.ToString() : null;
        }
        return uri.Scheme is "http" or "https" ? uri.ToString() : null;
    }

    private static string Text(string html) =>
        Regex.Replace(WebUtility.HtmlDecode(TagRegex().Replace(html, "")), @"\s+", " ").Trim();

    // "Product name 400 ml - Shop.cz | Category" -> "Product name 400 ml"
    private static string CleanTitle(string title, string code)
    {
        var t = title.Replace(code, "");
        t = Regex.Split(t, @"\s+[-–—|·•:]\s+|\s*\|\s*").FirstOrDefault(p => p.Trim().Length >= 3) ?? t;
        t = Regex.Replace(t, @"\b(EAN|GTIN|kód|code)\b[:\s]*", "", RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"\(\s*\)|\[\s*\]", "");   // brackets left empty by removing the code
        t = Regex.Replace(t, @"\s{2,}", " ");
        return t.Trim(' ', '-', '|', ',', '.', ':');
    }

    private static async Task<string?> PageImage(string url, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(6));
            using var res = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!res.IsSuccessStatusCode || res.Content.Headers.ContentType?.MediaType?.Contains("html") != true) return null;
            // the preview image is in <head>; the first 300 kB is plenty
            var buffer = new byte[300_000];
            await using var stream = await res.Content.ReadAsStreamAsync(cts.Token);
            int read = 0, n;
            while (read < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(read), cts.Token)) > 0) read += n;
            var head = System.Text.Encoding.UTF8.GetString(buffer, 0, read);
            var m = OgImageRegex().Match(head);
            if (!m.Success) m = OgImageRegex2().Match(head);
            if (!m.Success) return null;
            var src = WebUtility.HtmlDecode(m.Groups["src"].Value.Trim());
            return Uri.TryCreate(res.RequestMessage?.RequestUri ?? new Uri(url), src, out var abs)
                && abs.Scheme is "http" or "https" ? abs.ToString() : null;
        }
        catch { return null; }
    }

    /// <summary>Downloads a suggested picture and returns it as a JPEG (max 1600 px), ready to store as a photo.</summary>
    public static async Task<byte[]?> FetchImage(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return null;
        using var res = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!res.IsSuccessStatusCode || res.Content.Headers.ContentType?.MediaType?.StartsWith("image/") != true) return null;
        if (res.Content.Headers.ContentLength > 15_000_000) return null;
        var data = await res.Content.ReadAsByteArrayAsync(ct);
        if (data.Length > 15_000_000) return null;

        using var src = SKBitmap.Decode(data);
        if (src is null) return null;
        var scale = Math.Min(1.0, 1600.0 / Math.Max(src.Width, src.Height));
        using var resized = scale < 1
            ? src.Resize(new SKImageInfo((int)(src.Width * scale), (int)(src.Height * scale)), new SKSamplingOptions(SKCubicResampler.Mitchell))
            : null;
        var bmp = resized ?? src;
        // flatten transparency onto white (product shots are often PNG with alpha)
        using var surface = SKSurface.Create(new SKImageInfo(bmp.Width, bmp.Height));
        surface.Canvas.Clear(SKColors.White);
        using (var image = SKImage.FromBitmap(bmp)) surface.Canvas.DrawImage(image, 0, 0, new SKSamplingOptions(SKFilterMode.Linear));
        using var img = surface.Snapshot();
        return img.Encode(SKEncodedImageFormat.Jpeg, 88).ToArray();
    }

    [GeneratedRegex("""<a[^>]+class="[^"]*result__a[^"]*"[^>]*href="(?<href>[^"]+)"[^>]*>(?<title>.*?)</a>""", RegexOptions.Singleline)]
    private static partial Regex ResultRegex();
    [GeneratedRegex("""class="[^"]*result__snippet[^"]*"[^>]*>(.*?)</(?:a|div|td)>""", RegexOptions.Singleline)]
    private static partial Regex SnippetRegex();
    [GeneratedRegex("<[^>]+>")]
    private static partial Regex TagRegex();
    [GeneratedRegex("""<meta[^>]+(?:property|name)=["'](?:og:image|og:image:url|twitter:image)["'][^>]*content=["'](?<src>[^"']+)["']""", RegexOptions.IgnoreCase)]
    private static partial Regex OgImageRegex();
    [GeneratedRegex("""<meta[^>]+content=["'](?<src>[^"']+)["'][^>]*(?:property|name)=["'](?:og:image|og:image:url|twitter:image)["']""", RegexOptions.IgnoreCase)]
    private static partial Regex OgImageRegex2();
}
