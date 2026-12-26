using System.Net;
using System.Net.Http;

namespace Mailkeep.WinForms;

/// <summary>Fetches a letter's remote pictures and writes them into the page, so the pane shows a letter
/// whose pictures are its own. The program does the fetching, as the client this is modelled on did: the
/// page's runtime is a separate program with its own standing at the firewall, and on a machine that lets
/// only named programs out it may be refused where this one is allowed. Only pictures from the sites the
/// reader allowed are fetched; anything else stays blocked by the page's own policy.</summary>
internal static class RemoteImageFetcher
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false, // A proxy could resolve the origin again after address validation.
        UseCookies = false,
        ConnectCallback = RemoteImageConnection.ConnectAsync
    })
    {
        Timeout = TimeSpan.FromSeconds(12)
    };
    private const long MaxBytes = 8 * 1024 * 1024;
    internal const int MaxPictures = 48;
    internal const int MaxInlineChars = 4 * 1024 * 1024;
    private static readonly SemaphoreSlim Slots = new(6);
    private static readonly RemoteImageCache Cache = new();

    static RemoteImageFetcher()
    {
        Client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Mailkeep/1.0");
        Client.DefaultRequestHeaders.Accept.ParseAdd("image/*,*/*;q=0.5");
    }

    /// <summary>The HTML with every allowed remote picture inlined as data; one that cannot be fetched is
    /// left as it was, for the page's policy to deal with.</summary>
    public static async Task<string> InlineAsync(string html, IReadOnlyCollection<string> allowedOrigins, CancellationToken cancellationToken = default,
        IProgress<string>? progress = null)
    {
        var allowed = allowedOrigins.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var urls = RemoteImages.Urls(html)
            .Where(url => RemoteImages.TryOrigin(url, out var origin) && allowed.Contains(origin)).Take(MaxPictures).ToArray();
        if (urls.Length == 0) return html;

        var fetched = new Dictionary<string, string>(StringComparer.Ordinal);
        var retainedChars = 0;
        await Task.WhenAll(urls.Select(async url =>
        {
            await Slots.WaitAsync(cancellationToken);
            try
            {
                var data = await FetchAsync(url, allowed, cancellationToken);
                if (data is not null)
                    lock (fetched)
                    {
                        if (data.Length > MaxInlineChars - retainedChars) return;
                        retainedChars += data.Length;
                        fetched[url] = data;
                        if (urls.Length <= 8 || fetched.Count == 1)
                            progress?.Report(RemoteImages.InlinePictures(html, fetched));
                    }
            }
            finally { Slots.Release(); }
        }));
        cancellationToken.ThrowIfCancellationRequested();
        if (fetched.Count == 0) return html;

        return RemoteImages.InlinePictures(html, fetched);
    }

    private static async Task<string?> FetchAsync(string url, IReadOnlySet<string> allowed, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Cache.Get(url, allowed) is { } cached) return cached;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            cancellationToken = timeout.Token;
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var current = new Uri(url);
            for (var redirects = 0; redirects <= 5; redirects++)
            {
                if (!RemoteImages.TryOrigin(current.AbsoluteUri, out var origin) || !allowed.Contains(origin)) return null;
                visited.Add(origin);
                using var response = await Client.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                {
                    if (response.Headers.Location is not { } location) return null;
                    var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                    if (current.Scheme == "https" && next.Scheme == "http") return null;
                    current = next;
                    continue;
                }
                if (!response.IsSuccessStatusCode) return null;
                var type = response.Content.Headers.ContentType?.MediaType ?? "";
                if (!type.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return null;
                if (response.Content.Headers.ContentLength is > MaxBytes) return null;
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                var bytes = await RemoteImageCache.ReadBoundedAsync(stream, MaxBytes, cancellationToken);
                if (bytes is null) return null;
                var data = "data:" + type + ";base64," + Convert.ToBase64String(bytes);
                Cache.Add(url, data, visited.ToArray());
                return data;
            }
            return null;
        }
        catch (Exception) { return null; }
    }

}
