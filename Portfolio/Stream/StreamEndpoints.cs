using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.StaticFiles;

namespace Portfolio.Stream;

/// <summary>
/// STREAM, the IPTV dashboard, served from /stream: the single-page app in wwwroot/stream and its small server
/// (stream proxy, stream probe, music search). It is STREAM.Web's Program.cs, moved under one path.
///
/// Browsers can only play a stream with JavaScript (hls.js, mpegts.js) when the stream's server allows
/// cross-origin requests, and most IPTV servers don't. /stream/api/proxy fetches the stream on the page's
/// behalf, and rewrites HLS playlists so their segments, keys and variant playlists also come through it.
/// </summary>
public static class StreamEndpoints
{
    private const string Root = "/stream";

    public static void AddStream(this WebApplicationBuilder builder)
    {
        // Proxied addresses often carry provider logins (get.php?username=…&password=…, /live/user/pass/1.ts),
        // so the HTTP client's per-request logs, which print full addresses, stay off.
        builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
        // On a public site the proxy must not reach the server's own network (cloud metadata, internal services).
        // In development it may, so a tuner or playlist on the home network still works.
        bool publicOnly = !builder.Environment.IsDevelopment();
        builder.Services.AddHttpClient("upstream", c =>
        {
            c.Timeout = Timeout.InfiniteTimeSpan; // live streams never finish; each request is bound to the page's connection
            c.DefaultRequestHeaders.UserAgent.ParseAdd("VLC/3.0.21 LibVLC/3.0.21"); // what the desktop app sent; some providers require it
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = true, MaxAutomaticRedirections = 8,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            ConnectTimeout = TimeSpan.FromSeconds(15), PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            UseProxy = false,
            // Checked where the connection is made, so redirects and names that resolve to a private address are covered too.
            ConnectCallback = (context, token) => ConnectAsync(context.DnsEndPoint, publicOnly, token),
        });
    }

    /// <summary>Serves wwwroot/stream (with index.html for folders). Call before UseRouting.</summary>
    public static void UseStreamFiles(this WebApplication app)
    {
        // .fbx (the games' Mixamo characters and motions) is not a type ASP.NET Core serves by default.
        var contentTypes = new FileExtensionContentTypeProvider();
        contentTypes.Mappings[".fbx"] = "application/octet-stream";
        app.UseWhen(ctx => ctx.Request.Path.StartsWithSegments(Root), branch =>
        {
            branch.UseDefaultFiles();
            branch.UseStaticFiles(new StaticFileOptions
            {
                ContentTypeProvider = contentTypes,
                OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache"
            });
        });
    }

    public static void MapStream(this WebApplication app)
    {
        var api = app.MapGroup(Root + "/api");
        // The proxy is for STREAM's own pages: requests another site makes (an embed, a script) are refused.
        api.AddEndpointFilter(async (context, next) =>
        {
            string site = context.HttpContext.Request.Headers["Sec-Fetch-Site"].ToString();
            return site.Length == 0 || site == "same-origin" || site == "none" ? await next(context) : Results.StatusCode(403);
        });

        api.MapGet("/health", () => Results.Json(new { ok = true, app = "STREAM", proxy = true }));

        // Music: search, playlists and albums, the home screen's recommendations and "songs like this one" for the
        // Music page (wwwroot/stream/music), which a page can't ask YouTube Music for itself.
        var music = STREAM.MusicCatalog.CreateClient();
        api.MapGet("/music/search", async (string? q) =>
        {
            try { return Results.Json(await STREAM.MusicCatalog.SearchAsync(music, q ?? "")); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException)
            { return Results.Json(new { error = "Search isn't available right now. Check the connection and try again." }); }
        });
        api.MapGet("/music/home", async () =>
        {
            try { return Results.Json(new { sections = await STREAM.MusicCatalog.HomeAsync(music) }); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException)
            { return Results.Json(new { error = "Recommendations aren't available right now. Search still works if you're connected." }); }
        });
        api.MapGet("/music/collection", async (string? id) =>
        {
            STREAM.MusicCatalog.CollectionDetail? detail = null;
            try { detail = await STREAM.MusicCatalog.CollectionAsync(music, id ?? ""); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException) { }
            return detail == null ? Results.Json(new { error = "This list couldn't be opened. Check the connection and try again." }) : Results.Json(detail);
        });
        api.MapGet("/music/radio", async (string? id) =>
        {
            try { return Results.Json(new { items = await STREAM.MusicCatalog.RadioAsync(music, id ?? "") }); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException)
            { return Results.Json(new { items = Array.Empty<STREAM.MusicCatalog.Track>() }); }
        });

        api.MapGet("/proxy", async (HttpContext ctx, IHttpClientFactory factory, string url, int? hls) =>
        {
            if (!TryTarget(ctx, url, out var target)) { ctx.Response.StatusCode = 400; await ctx.Response.WriteAsync("Only absolute http/https addresses can be proxied."); return; }
            var http = factory.CreateClient("upstream");
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            if (ctx.Request.Headers.Range.Count > 0) request.Headers.TryAddWithoutValidation("Range", ctx.Request.Headers.Range.ToString());
            HttpResponseMessage response;
            try { response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted); }
            catch (OperationCanceledException) { return; }
            catch (HttpRequestException ex) { ctx.Response.StatusCode = 502; await ctx.Response.WriteAsync("Upstream unavailable: " + ex.Message); return; }
            using (response)
            {
                var finalUri = response.RequestMessage?.RequestUri ?? target; // relative playlist entries resolve against the redirected address
                string contentType = response.Content.Headers.ContentType?.ToString() ?? "";
                ctx.Response.StatusCode = (int)response.StatusCode;
                ctx.Response.Headers.CacheControl = "no-store";
                await using var body = await response.Content.ReadAsStreamAsync(ctx.RequestAborted);

                bool rewrite = hls == 1 && response.IsSuccessStatusCode && !IsMediaType(contentType);
                byte[] head = Array.Empty<byte>();
                if (rewrite && !IsPlaylistType(contentType) && !finalUri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
                {
                    // Unlabeled (octet-stream, text/plain): look at the first bytes before deciding.
                    head = await ReadUpTo(body, 7, ctx.RequestAborted);
                    rewrite = Encoding.ASCII.GetString(head).StartsWith("#EXTM3U", StringComparison.Ordinal);
                }
                if (rewrite)
                {
                    using var reader = new StreamReader(body, Encoding.UTF8);
                    string text = Encoding.UTF8.GetString(head) + await reader.ReadToEndAsync(ctx.RequestAborted);
                    ctx.Response.ContentType = "application/vnd.apple.mpegurl";
                    await ctx.Response.WriteAsync(RewritePlaylist(text, finalUri, ctx.Request.PathBase + Root + "/api/proxy"), ctx.RequestAborted);
                    return;
                }
                if (contentType.Length > 0) ctx.Response.ContentType = contentType;
                if (head.Length == 0 && response.Content.Headers.ContentLength is long length) ctx.Response.ContentLength = length;
                if (response.Content.Headers.ContentRange != null) ctx.Response.Headers.ContentRange = response.Content.Headers.ContentRange.ToString();
                if (response.Headers.AcceptRanges.Count > 0) ctx.Response.Headers.AcceptRanges = string.Join(",", response.Headers.AcceptRanges);
                try
                {
                    if (head.Length > 0) await ctx.Response.Body.WriteAsync(head, ctx.RequestAborted);
                    await body.CopyToAsync(ctx.Response.Body, 64 * 1024, ctx.RequestAborted);
                }
                catch (OperationCanceledException) { }
                catch (IOException) { } // the player closed the connection, or the upstream dropped it
            }
        });

        // Reads the first bytes of a stream to tell the page which player to use when the address doesn't say.
        api.MapGet("/probe", async (HttpContext ctx, IHttpClientFactory factory, string url) =>
        {
            if (!TryTarget(ctx, url, out var target)) return Results.BadRequest(new { ok = false, kind = "unknown" });
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                using var response = await factory.CreateClient("upstream").GetAsync(target, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                string type = response.Content.Headers.ContentType?.MediaType ?? "";
                if (!response.IsSuccessStatusCode) return Results.Json(new { ok = false, status = (int)response.StatusCode, contentType = type, kind = "unknown" });
                await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
                byte[] head = await ReadUpTo(body, 400, timeout.Token);
                return Results.Json(new { ok = true, status = (int)response.StatusCode, contentType = type, kind = Sniff(head, type) });
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
            { return Results.Json(new { ok = false, status = 0, contentType = "", kind = "unknown" }); }
        });

        // Imports the desktop app's library (playlists, favorites, watch history, scores, themes) and its OMDb key
        // from where the desktop app keeps them: %LOCALAPPDATA%/IPTVDashboard and Windows Credential Manager.
        // Only when the site runs on your own PC in development, for requests addressed to localhost: the
        // deployed site has no such endpoint, and the page then simply starts with an empty library.
        if (app.Environment.IsDevelopment())
            api.MapGet("/desktop-import", (HttpContext ctx) =>
            {
                if (!IsLocalRequest(ctx)) return Results.StatusCode(403);
                string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IPTVDashboard");
                static System.Text.Json.Nodes.JsonNode? Read(string path)
                {
                    try { return File.Exists(path) ? System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)) : null; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; }
                }
                var settings = Read(Path.Combine(folder, "settings.json"));
                if (settings == null) return Results.Json(new { found = false });
                ctx.Response.Headers.CacheControl = "no-store";
                return Results.Json(new
                {
                    found = true,
                    settings,
                    watchHistory = Read(Path.Combine(folder, "watch-history.json")),
                    games = Read(Path.Combine(folder, "games.json")),
                    radioFavorites = Read(Path.Combine(folder, "radio", "radio-favorites.json")),
                    omdbKey = OperatingSystem.IsWindows() ? CredentialStore.Read("STREAM.IPTV/OMDb") : "",
                });
            });
    }

    private static async ValueTask<System.IO.Stream> ConnectAsync(DnsEndPoint endPoint, bool publicOnly, CancellationToken token)
    {
        Exception? failure = null;
        foreach (var address in await Dns.GetHostAddressesAsync(endPoint.Host, token))
        {
            if (publicOnly && !IsPublicAddress(address)) continue;
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endPoint.Port), token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                socket.Dispose();
                if (ex is OperationCanceledException) throw;
                failure = ex;
            }
        }
        throw new HttpRequestException(failure == null ? "That address can't be reached from here." : failure.Message, failure);
    }

    /// <summary>False for loopback, private, link-local (cloud metadata), carrier-grade NAT, multicast and unspecified addresses.</summary>
    internal static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return false;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = address.GetAddressBytes();
            return !(b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 192 && b[1] == 0 && b[2] == 0)
                || (b[0] == 198 && (b[1] == 18 || b[1] == 19)));
        }
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;
        return !(address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal || address.IsIPv6Multicast
            || address.Equals(IPAddress.IPv6None));
    }

    private static bool IsLocalRequest(HttpContext ctx)
    {
        var remote = ctx.Connection.RemoteIpAddress;
        string host = ctx.Request.Host.Host;
        return remote != null && IPAddress.IsLoopback(remote) && (host == "localhost" || host == "127.0.0.1" || host == "[::1]" || host == "::1");
    }

    private static bool TryTarget(HttpContext ctx, string url, out Uri target)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out target!) || (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps)) return false;
        // Don't let the proxy call itself.
        var self = ctx.Request.Host;
        int selfPort = self.Port ?? (ctx.Request.IsHttps ? 443 : 80);
        return !(target.Port == selfPort && (target.IsLoopback || target.Host.Equals(self.Host, StringComparison.OrdinalIgnoreCase)));
    }

    private static async Task<byte[]> ReadUpTo(System.IO.Stream body, int count, CancellationToken token)
    {
        var buffer = new byte[count]; int read = 0;
        while (read < count)
        {
            int n = await body.ReadAsync(buffer.AsMemory(read, count - read), token);
            if (n == 0) break;
            read += n;
        }
        return buffer[..read];
    }

    private static bool IsPlaylistType(string type) => type.Contains("mpegurl", StringComparison.OrdinalIgnoreCase);
    private static bool IsMediaType(string type) => type.StartsWith("video/", StringComparison.OrdinalIgnoreCase) || type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) && !IsPlaylistType(type);

    private static string Proxied(Uri baseUri, string reference, string proxyPath) =>
        Uri.TryCreate(baseUri, reference.Trim(), out var absolute) && (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps)
            ? proxyPath + "?hls=1&url=" + Uri.EscapeDataString(absolute.ToString()) : reference;

    private static string RewritePlaylist(string text, Uri baseUri, string proxyPath)
    {
        var output = new StringBuilder(text.Length + 1024);
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            string trimmed = line.Trim();
            if (trimmed.Length == 0) output.Append(line);
            else if (trimmed.StartsWith('#')) output.Append(Regex.Replace(line, "URI=\"([^\"]+)\"", m => "URI=\"" + Proxied(baseUri, m.Groups[1].Value, proxyPath) + "\""));
            else output.Append(Proxied(baseUri, trimmed, proxyPath));
            output.Append('\n');
        }
        return output.ToString();
    }

    private static string Sniff(byte[] b, string type)
    {
        string ascii = Encoding.ASCII.GetString(b);
        if (ascii.TrimStart('﻿', ' ', '\r', '\n').StartsWith("#EXTM3U") || IsPlaylistType(type)) return "hls";
        if (b.Length >= 189 && b[0] == 0x47 && b[188] == 0x47) return "mpegts";
        if (type.Equals("video/mp2t", StringComparison.OrdinalIgnoreCase)) return "mpegts";
        if (ascii.StartsWith("FLV")) return "flv";
        if (b.Length >= 8 && ascii.Substring(4, 4) is "ftyp" or "moov" or "free" or "mdat") return "native";
        if (b.Length >= 4 && b[0] == 0x1A && b[1] == 0x45 && b[2] == 0xDF && b[3] == 0xA3) return "native"; // Matroska / WebM
        if (ascii.StartsWith("ID3") || ascii.StartsWith("OggS") || (b.Length >= 2 && b[0] == 0xFF && (b[1] & 0xE0) == 0xE0)) return "native"; // MP3, AAC (ADTS), Ogg
        if (type.StartsWith("video/") || type.StartsWith("audio/")) return "native";
        return "unknown";
    }
}
