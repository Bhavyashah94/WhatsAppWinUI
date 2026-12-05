using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using WhatsApp.Protocol.Abstractions;

namespace WhatsApp.Api;

public sealed record LinkPreviewData(
    string MatchedUrl,
    string? CanonicalUrl,
    string? Title,
    string? Description,
    byte[]? ThumbnailBytes,
    bool IsVideo = false,
    byte[]? HqThumbnailBytes = null,
    uint? HqThumbnailWidth = null,
    uint? HqThumbnailHeight = null);

/// <summary>
/// Extracts the first HTTP/HTTPS URL in a message and fetches OpenGraph/HTML metadata
/// (plus optional preview image bytes) over <see cref="IHttpClient"/> for outbound link previews.
/// </summary>
public static partial class LinkPreviewFetcher
{
    private const long MaxHtmlBytes = 2 * 1024 * 1024;
    private const long MaxImageBytes = 1024 * 1024;
    private const int PreferredInlineThumbnailMaxBytes = 64 * 1024;

    private static readonly IReadOnlyDictionary<string, string> LinkPreviewRequestHeaders =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = "WhatsApp/2.25.15.80 A",
            ["Accept"] = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
            ["Accept-Language"] = "en-US,en;q=0.9"
        };

    [GeneratedRegex(@"https?://[^\s<>""'()\[\]]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"<meta\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex MetaTagRegex();

    [GeneratedRegex(@"\b([a-zA-Z_:][-a-zA-Z0-9_:.]*)\s*=\s*(?:""([^""]*)""|'([^']*)')", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex AttrRegex();

    [GeneratedRegex(@"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex TitleTagRegex();

    [GeneratedRegex(@"^https?://i\d*\.ytimg\.com/vi/([A-Za-z0-9_-]{6,})/([^/?#]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex YouTubeThumbRegex();

    [GeneratedRegex(@"(?:^|\.)(youtube\.com|youtu\.be)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex YouTubeHostRegex();

    public static string? ExtractFirstUrl(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        Match m = UrlRegex().Match(text);
        if (!m.Success)
        {
            return null;
        }

        string raw = m.Value.TrimEnd('.', ',', ';', '!', '?');
        return Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri)
            && uri.Scheme is "http" or "https"
            ? raw
            : null;
    }

    public static async Task<LinkPreviewData?> FetchAsync(
        IHttpClient httpClient,
        string text,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        string? urlStr = ExtractFirstUrl(text);
        if (urlStr is null || !Uri.TryCreate(urlStr, UriKind.Absolute, out Uri? url))
        {
            return null;
        }

        if (IsHatchPeerPairingInvitationUrl(url))
        {
            return null;
        }

        ct.ThrowIfCancellationRequested();

        try
        {
            byte[] htmlBytes = await httpClient.GetBytesAsync(
                url,
                LinkPreviewRequestHeaders,
                MaxHtmlBytes,
                truncateAtMaxBytes: true,
                ct).ConfigureAwait(false);
            string html = Encoding.UTF8.GetString(htmlBytes);
            LinkPreviewData parsed = ParseHtml(urlStr, html);

            byte[]? thumb = null;
            byte[]? hqThumb = null;
            uint? hqWidth = parsed.HqThumbnailWidth;
            uint? hqHeight = parsed.HqThumbnailHeight;
            if (!string.IsNullOrWhiteSpace(parsed.CanonicalUrl)
                && TryFindImageUrl(html, url) is Uri imgUri)
            {
                (thumb, hqThumb, uint? imgW, uint? imgH) = await FetchThumbnailsAsync(httpClient, imgUri, ct).ConfigureAwait(false);
                hqWidth = imgW ?? hqWidth;
                hqHeight = imgH ?? hqHeight;
            }

            return parsed with
            {
                ThumbnailBytes = thumb,
                HqThumbnailBytes = hqThumb,
                HqThumbnailWidth = hqWidth,
                HqThumbnailHeight = hqHeight
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task<(byte[]? InlineThumb, byte[]? HqThumb, uint? Width, uint? Height)> FetchThumbnailsAsync(
        IHttpClient httpClient,
        Uri imgUri,
        CancellationToken ct)
    {
        byte[]? hqThumb = null;
        try
        {
            hqThumb = await httpClient.GetBytesAsync(imgUri, MaxImageBytes, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            hqThumb = null;
        }

        uint? width = null;
        uint? height = null;
        if (hqThumb is { Length: > 0 })
        {
            MediaHeaderMetadata meta = MediaHeaderInspector.Inspect(hqThumb);
            width = meta.Width;
            height = meta.Height;
        }

        if (hqThumb is { Length: > PreferredInlineThumbnailMaxBytes }
            && YouTubeThumbRegex().Match(imgUri.AbsoluteUri) is { Success: true } ytMatch
            && !string.Equals(ytMatch.Groups[2].Value, "mqdefault.jpg", StringComparison.OrdinalIgnoreCase))
        {
            var compactUri = new Uri($"https://i.ytimg.com/vi/{ytMatch.Groups[1].Value}/mqdefault.jpg");
            try
            {
                byte[] compact = await httpClient.GetBytesAsync(compactUri, MaxImageBytes, ct).ConfigureAwait(false);
                if (compact.Length > 0 && compact.Length < hqThumb.Length)
                {
                    return (compact, hqThumb, width, height);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Keep original thumbnail if mqdefault fallback fails.
            }
        }
        else if (hqThumb is null
            && YouTubeThumbRegex().Match(imgUri.AbsoluteUri) is { Success: true } ytFallbackMatch
            && !string.Equals(ytFallbackMatch.Groups[2].Value, "mqdefault.jpg", StringComparison.OrdinalIgnoreCase))
        {
            var compactUri = new Uri($"https://i.ytimg.com/vi/{ytFallbackMatch.Groups[1].Value}/mqdefault.jpg");
            try
            {
                byte[] compact = await httpClient.GetBytesAsync(compactUri, MaxImageBytes, ct).ConfigureAwait(false);
                if (compact.Length > 0)
                {
                    MediaHeaderMetadata meta = MediaHeaderInspector.Inspect(compact);
                    return (compact, compact, meta.Width, meta.Height);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Ignore thumbnail fetch failure.
            }
        }

        return (hqThumb, hqThumb, width, height);
    }

    internal static LinkPreviewData ParseHtml(string matchedUrl, string html)
    {
        string? ogTitle = null;
        string? twitterTitle = null;
        string? ogDesc = null;
        string? twitterDesc = null;
        string? ogUrl = null;
        string? metaDesc = null;
        uint? ogImageWidth = null;
        uint? ogImageHeight = null;
        bool hasVideoMeta = false;

        foreach (Match tag in MetaTagRegex().Matches(html))
        {
            string? key = null;
            string? content = null;
            foreach (Match attr in AttrRegex().Matches(tag.Value))
            {
                string name = attr.Groups[1].Value.ToLowerInvariant();
                string val = attr.Groups[2].Success ? attr.Groups[2].Value : attr.Groups[3].Value;
                if (name is "property" or "name")
                {
                    key = val.Trim().ToLowerInvariant();
                }
                else if (name == "content")
                {
                    content = WebUtility.HtmlDecode(val).Trim();
                }
            }

            if (string.IsNullOrEmpty(key) || string.IsNullOrWhiteSpace(content))
            {
                continue;
            }

            switch (key)
            {
                case "og:title": ogTitle ??= content; break;
                case "twitter:title": twitterTitle ??= content; break;
                case "og:description": ogDesc ??= content; break;
                case "twitter:description": twitterDesc ??= content; break;
                case "og:url": ogUrl ??= content; break;
                case "description": metaDesc ??= content; break;
                case "og:image:width" when uint.TryParse(content, out uint w) && w > 0: ogImageWidth ??= w; break;
                case "og:image:height" when uint.TryParse(content, out uint h) && h > 0: ogImageHeight ??= h; break;
                case "og:type" when content.StartsWith("video", StringComparison.OrdinalIgnoreCase):
                case "og:video":
                case "og:video:url":
                case "og:video:secure_url":
                    hasVideoMeta = true;
                    break;
            }
        }

        string? resolvedTitle = ogTitle ?? twitterTitle;
        if (resolvedTitle is null)
        {
            Match tMatch = TitleTagRegex().Match(html);
            if (tMatch.Success)
            {
                string t = WebUtility.HtmlDecode(tMatch.Groups[1].Value).Trim();
                if (!string.IsNullOrWhiteSpace(t))
                {
                    resolvedTitle = t;
                }
            }
        }

        Uri.TryCreate(matchedUrl, UriKind.Absolute, out Uri? matchedUri);
        string resolvedCanonicalUrl = matchedUrl;
        if (ogUrl is not null
            && Uri.TryCreate(matchedUri, ogUrl, out Uri? resolvedOgUri)
            && resolvedOgUri.Scheme is "http" or "https")
        {
            resolvedCanonicalUrl = resolvedOgUri.AbsoluteUri;
        }

        bool isVideo = hasVideoMeta
            || (matchedUri is not null
                && YouTubeHostRegex().IsMatch(matchedUri.Host)
                && (matchedUri.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase)
                    || matchedUri.AbsolutePath.StartsWith("/watch", StringComparison.OrdinalIgnoreCase)
                    || matchedUri.AbsolutePath.StartsWith("/live/", StringComparison.OrdinalIgnoreCase)
                    || matchedUri.AbsolutePath.StartsWith("/shorts/", StringComparison.OrdinalIgnoreCase)));

        return new LinkPreviewData(
            matchedUrl,
            resolvedCanonicalUrl,
            resolvedTitle,
            ogDesc ?? twitterDesc ?? metaDesc,
            ThumbnailBytes: null,
            IsVideo: isVideo,
            HqThumbnailBytes: null,
            HqThumbnailWidth: ogImageWidth,
            HqThumbnailHeight: ogImageHeight);
    }

    private static readonly string[] HatchPeerPairingHosts = ["muse.ai", "meta.ai", "museai.com"];

    internal static bool IsHatchPeerPairingInvitationUrl(Uri uri)
    {
        if (uri.Scheme is not ("http" or "https") || uri.Fragment.Length <= 1)
        {
            return false;
        }

        string path = uri.AbsolutePath.TrimEnd('/');
        if (!string.Equals(path, "/peer/accept", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(path, "/hatch/peer/accept", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string host = uri.Host.TrimEnd('.');
        foreach (string domain in HatchPeerPairingHosts)
        {
            if (host.Equals(domain, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static Uri? TryFindImageUrl(string html, Uri baseUri)
    {
        string? ogImage = null;
        string? ogImageSecure = null;
        string? ogImageUrl = null;
        string? twitterImage = null;
        string? twitterImageSrc = null;
        foreach (Match tag in MetaTagRegex().Matches(html))
        {
            string? key = null;
            string? content = null;
            foreach (Match attr in AttrRegex().Matches(tag.Value))
            {
                string name = attr.Groups[1].Value.ToLowerInvariant();
                string val = attr.Groups[2].Success ? attr.Groups[2].Value : attr.Groups[3].Value;
                if (name is "property" or "name") key = val.Trim().ToLowerInvariant();
                else if (name == "content") content = WebUtility.HtmlDecode(val).Trim();
            }
            if (string.IsNullOrWhiteSpace(content))
            {
                continue;
            }
            switch (key)
            {
                case "og:image": ogImage ??= content; break;
                case "og:image:secure_url": ogImageSecure ??= content; break;
                case "og:image:url": ogImageUrl ??= content; break;
                case "twitter:image": twitterImage ??= content; break;
                case "twitter:image:src": twitterImageSrc ??= content; break;
            }
        }

        string? candidate = ogImage ?? ogImageSecure ?? ogImageUrl ?? twitterImage ?? twitterImageSrc;
        if (candidate is not null
            && Uri.TryCreate(baseUri, candidate, out Uri? abs)
            && abs.Scheme is "http" or "https")
        {
            return abs;
        }
        return null;
    }
}
