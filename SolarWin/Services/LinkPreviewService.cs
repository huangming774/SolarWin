using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SolarWin.Helpers;

namespace SolarWin.Services;

public sealed record LinkPreviewData(
    string Url,
    string SiteName,
    string Title,
    string Description,
    string? ImageUrl);

/// <summary>Loads a small, cached Open Graph preview for public web URLs.</summary>
public sealed class LinkPreviewService
{
    public const string HttpClientName = "LinkPreview";
    private const int MaxHtmlBytes = 512 * 1024;
    private const int MaxRedirects = 3;
    private const int MaxCacheEntries = 256;
    private static readonly TimeSpan FailureRetryTtl = TimeSpan.FromSeconds(45);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache =
        new(StringComparer.OrdinalIgnoreCase);

    public LinkPreviewService(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    public Task<LinkPreviewData?> GetPreviewAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return Task.FromResult<LinkPreviewData?>(null);
        }

        var key = uri.AbsoluteUri;
        var now = Environment.TickCount64;

        if (_cache.TryGetValue(key, out var existing))
        {
            if (!existing.IsExpired(now))
            {
                return existing.Value.Value;
            }

            _cache.TryRemove(new KeyValuePair<string, CacheEntry>(key, existing));
        }

        if (_cache.Count >= MaxCacheEntries)
        {
            TrimCache(now);
        }

        var entry = _cache.GetOrAdd(key, _ => new CacheEntry(() => LoadPreviewCoreAsync(uri)));
        if (entry.IsExpired(now))
        {
            _cache.TryRemove(new KeyValuePair<string, CacheEntry>(key, entry));
            entry = _cache.GetOrAdd(key, _ => new CacheEntry(() => LoadPreviewCoreAsync(uri)));
        }

        return entry.Value.Value;
    }

    private void TrimCache(long nowTick)
    {
        foreach (var kv in _cache)
        {
            if (kv.Value.IsExpired(nowTick))
            {
                _cache.TryRemove(kv);
            }
        }

        if (_cache.Count >= MaxCacheEntries)
        {
            _cache.Clear();
        }
    }

    private sealed class CacheEntry
    {
        private long _expiresAtTick = long.MaxValue;

        public CacheEntry(Func<Task<LinkPreviewData?>> factory)
        {
            Value = new Lazy<Task<LinkPreviewData?>>(async () =>
            {
                try
                {
                    var result = await factory().ConfigureAwait(false);
                    if (result is null)
                    {
                        Volatile.Write(
                            ref _expiresAtTick,
                            Environment.TickCount64 + (long)FailureRetryTtl.TotalMilliseconds);
                    }

                    return result;
                }
                catch
                {
                    Volatile.Write(
                        ref _expiresAtTick,
                        Environment.TickCount64 + (long)FailureRetryTtl.TotalMilliseconds);
                    return null;
                }
            }, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public Lazy<Task<LinkPreviewData?>> Value { get; }

        public bool IsExpired(long nowTick)
        {
            var exp = Volatile.Read(ref _expiresAtTick);
            return exp != long.MaxValue && nowTick >= exp;
        }
    }

    private async Task<LinkPreviewData?> LoadPreviewCoreAsync(Uri initialUri)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        try
        {
            var current = initialUri;
            using var client = _httpClientFactory.CreateClient(HttpClientName);
            HttpResponseMessage? response = null;

            for (var redirect = 0; redirect <= MaxRedirects; redirect++)
            {
                if (!await IsPublicWebUriAsync(current, timeout.Token).ConfigureAwait(false))
                {
                    return null;
                }

                using var request = HttpClientTransportDefaults.CreateRequest(client, HttpMethod.Get, current);
                request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml;q=0.9");
                response = await client.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        timeout.Token)
                    .ConfigureAwait(false);

                if (!IsRedirect(response.StatusCode))
                {
                    break;
                }

                var location = response.Headers.Location;
                response.Dispose();
                response = null;
                if (location is null || redirect == MaxRedirects)
                {
                    return null;
                }

                current = location.IsAbsoluteUri ? location : new Uri(current, location);
            }

            using (response)
            {
                if (response is null || !response.IsSuccessStatusCode)
                {
                    return null;
                }

                var mediaType = response.Content.Headers.ContentType?.MediaType;
                if (!string.IsNullOrWhiteSpace(mediaType)
                    && !mediaType.Contains("html", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                var html = await ReadLimitedHtmlAsync(response.Content, timeout.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(html))
                {
                    return null;
                }

                return await ParsePreviewAsync(current, html, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException
                                   or OperationCanceledException
                                   or IOException
                                   or SocketException)
        {
            return null;
        }
    }

    private static async Task<string?> ReadLimitedHtmlAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream(capacity: 32 * 1024);
        var chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (buffer.Length <= MaxHtmlBytes)
            {
                var remaining = MaxHtmlBytes + 1 - (int)buffer.Length;
                var read = await stream.ReadAsync(
                        chunk.AsMemory(0, Math.Min(chunk.Length, remaining)),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                buffer.Write(chunk, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        if (buffer.Length > MaxHtmlBytes)
        {
            return null;
        }

        Encoding encoding = Encoding.UTF8;
        var charset = content.Headers.ContentType?.CharSet?.Trim('"', '\'');
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                encoding = Encoding.GetEncoding(charset);
            }
            catch (ArgumentException)
            {
                // Keep UTF-8 fallback.
            }
        }

        return encoding.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static async Task<LinkPreviewData?> ParsePreviewAsync(
        Uri pageUri,
        string html,
        CancellationToken cancellationToken)
    {
        var parsed = HtmlMetadataParser.Parse(html);
        var title = parsed.Title ?? pageUri.Host;
        var description = parsed.Description ?? string.Empty;
        var siteName = parsed.SiteName ?? pageUri.Host;

        string? imageUrl = null;
        if (!string.IsNullOrWhiteSpace(parsed.ImageUrl)
            && Uri.TryCreate(pageUri, WebUtility.HtmlDecode(parsed.ImageUrl), out var imageUri)
            && await IsPublicWebUriAsync(imageUri, cancellationToken).ConfigureAwait(false))
        {
            imageUrl = imageUri.AbsoluteUri;
        }

        return new LinkPreviewData(
            pageUri.AbsoluteUri,
            HtmlMetadataParser.CleanText(siteName, 80),
            HtmlMetadataParser.CleanText(title, 160),
            HtmlMetadataParser.CleanText(description, 320),
            imageUrl);
    }

    private static bool IsRedirect(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.Moved
            or HttpStatusCode.Redirect
            or HttpStatusCode.RedirectMethod
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static async Task<bool> IsPublicWebUriAsync(Uri uri, CancellationToken cancellationToken)
    {
        if (uri.Scheme is not ("http" or "https")
            || !uri.IsDefaultPort
            || string.IsNullOrWhiteSpace(uri.Host)
            || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            return false;
        }

        return addresses.Length > 0 && addresses.All(IsPublicAddress);
    }

    private static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address)
            || address.Equals(IPAddress.Any)
            || address.Equals(IPAddress.IPv6Any)
            || address.IsIPv6LinkLocal
            || address.IsIPv6SiteLocal
            || address.IsIPv6Multicast)
        {
            return false;
        }

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return (bytes[0] & 0xFE) != 0xFC;
        }

        return bytes[0] is not (0 or 10 or 127)
               && !(bytes[0] == 100 && bytes[1] is >= 64 and <= 127)
               && !(bytes[0] == 169 && bytes[1] == 254)
               && !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
               && !(bytes[0] == 192 && bytes[1] == 168)
               && bytes[0] < 224;
    }
}
