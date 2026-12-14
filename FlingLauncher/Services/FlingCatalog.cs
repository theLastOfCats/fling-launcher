using System.Globalization;
using System.Text;
using HtmlAgilityPack;

namespace FlingLauncher.Services;

/// <summary>One trainer row from the FLiNG A–Z index.</summary>
public sealed record CatalogEntry(string Title, Uri PageUrl, string Slug);

/// <summary>Parses https://flingtrainer.com/all-trainers/ and searches it. One session index after the
/// first successful load; refreshed only on explicit Refresh (coalescing concurrent requests).</summary>
public static class FlingCatalog
{
    public const string AllTrainersUrl = "https://flingtrainer.com/all-trainers/";
    public const string Host = "flingtrainer.com";
    public const int MaxMatches = 30;
    public const long MaxHtmlBytes = 4 * 1024 * 1024;

    public sealed class CatalogFormatException : Exception
    {
        public CatalogFormatException(string message) : base(message) { }
    }

    /// <summary>Parses the A–Z page: `.az-listing .letter-section ul.az-columns li a[href]`.
    /// A missing list/container or zero accepted entries is a site-format error (not an empty state).</summary>
    public static List<CatalogEntry> ParseIndex(string html)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var listing = doc.DocumentNode.SelectSingleNode("//div[contains(concat(' ', normalize-space(@class), ' '), ' az-listing ')]");
        if (listing == null) throw new CatalogFormatException("Site format changed: no .az-listing container on the A–Z page.");
        var links = listing.SelectNodes(".//a[@href]");
        if (links == null || links.Count == 0)
            throw new CatalogFormatException("Site format changed: no trainer links inside .az-listing.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<CatalogEntry>();
        foreach (var a in links)
        {
            var href = a.GetAttributeValue("href", "");
            if (href.Length == 0) continue;
            if (!TryAcceptTrainerUrl(href, out var url, out var slug)) continue;
            if (!seen.Add(url!.ToString())) continue;
            var title = a.InnerText is { Length: > 0 } t
                ? NormalizeWhitespace(HtmlEntity.DeEntitize(t))
                : "";
            if (title.Length == 0) continue;
            entries.Add(new CatalogEntry(title, url!, slug!));
        }
        if (entries.Count == 0)
            throw new CatalogFormatException("Site format changed: no trainer links accepted from .az-listing.");
        return entries;
    }

    /// <summary>Accepts only exact-origin, queryless /trainer/&lt;slug&gt;/ with a safe slug. Rejects queries.</summary>
    public static bool TryAcceptTrainerUrl(string href, out Uri? pageUrl, out string? slug)
    {
        pageUrl = null; slug = null;
        if (!Uri.TryCreate(href, UriKind.Absolute, out var uri)) return false;
        if (!uri.Host.Equals(Host, StringComparison.OrdinalIgnoreCase)) return false;
        if (uri.Scheme != "https" || uri.Port != 443) return false;
        if (uri.Query is { Length: > 0 } || uri.UserInfo is { Length: > 0 }) return false;
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 2 || segments[0] != "trainer") return false;
        var candidate = segments[1];
        if (!IsValidSlug(candidate)) return false;
        var rebuilt = $"https://{Host}/trainer/{candidate}/";
        pageUrl = new Uri(rebuilt);
        slug = candidate;
        return true;
    }

    /// <summary>Slug: ASCII alphanumeric, '-', '_'; digits-only allowed; no empty.</summary>
    public static bool IsValidSlug(string slug)
    {
        if (slug.Length == 0) return false;
        return slug.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    }

    /// <summary>Collapses runs of whitespace (incl. HTML entities leftovers) to single spaces and trims.</summary>
    public static string NormalizeWhitespace(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool pendingSpace = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch)) { pendingSpace = sb.Length > 0; continue; }
            if (pendingSpace) { sb.Append(' '); pendingSpace = false; }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>Search key: strips trademark/copyright symbols before NFKC, Unicode lowercase,
    /// punctuators/spaces collapsed to single spaces (preserving non-Latin letters), and only a
    /// trailing ' trainer' stripped from titles.</summary>
    public static string SearchKey(string text)
    {
        // Strip symbols like ™/®/© before NFKC so ™ does not expand to "tm".
        var pre = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            pre.Append(CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.OtherSymbol ? ' ' : ch);
        }
        var nfkc = pre.ToString().Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var sb = new StringBuilder(nfkc.Length);
        foreach (var ch in nfkc)
        {
            if (ch == ' ' || CharUnicodeInfo.GetUnicodeCategory(ch) is UnicodeCategory.SpaceSeparator)
                sb.Append(' ');
            else if (CharUnicodeInfo.GetUnicodeCategory(ch) is not (UnicodeCategory.ConnectorPunctuation
                or UnicodeCategory.DashPunctuation or UnicodeCategory.OpenPunctuation
                or UnicodeCategory.ClosePunctuation or UnicodeCategory.InitialQuotePunctuation
                or UnicodeCategory.FinalQuotePunctuation or UnicodeCategory.OtherPunctuation
                or UnicodeCategory.MathSymbol or UnicodeCategory.OtherSymbol))
                sb.Append(ch);
            else sb.Append(' ');
        }
        var collapsed = NormalizeWhitespace(sb.ToString());
        const string suffix = " trainer";
        return collapsed.Length > suffix.Length && collapsed.EndsWith(suffix, StringComparison.Ordinal)
            ? collapsed[..^suffix.Length].TrimEnd()
            : collapsed;
    }

    /// <summary>Searches the session index: exact normalized match first, then all query tokens as
    /// title substrings; ties ordered by normalized title then URL. Empty query = empty result.</summary>
    public static IReadOnlyList<CatalogEntry> Search(IReadOnlyList<CatalogEntry> entries, string query)
    {
        var q = SearchKey(query).Trim();
        if (q.Length == 0) return [];
        var keyed = entries
            .Select(e => (Entry: e, Key: SearchKey(e.Title)))
            .Where(x => x.Key.Length > 0)
            .ToList();
        var results = new List<CatalogEntry>();
        // 1) exact normalized matches (multiple entries may share a normalized title)
        results.AddRange(keyed.Where(x => x.Key == q).Select(x => x.Entry));
        if (results.Count == 0)
        {
            // 2) every query token must appear as a substring of the normalized title
            var tokens = q.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (tokens.Length == 0) return [];
            results.AddRange(keyed
                .Where(x => tokens.All(t => x.Key.Contains(t, StringComparison.Ordinal)))
                .OrderBy(x => x.Key, StringComparer.Ordinal)
                .ThenBy(x => x.Entry.PageUrl.ToString(), StringComparer.Ordinal)
                .Select(x => x.Entry));
        }
        else
        {
            results.Sort((a, b) =>
            {
                var ka = SearchKey(a.Title); var kb = SearchKey(b.Title);
                var c = string.Compare(ka, kb, StringComparison.Ordinal);
                return c != 0 ? c : string.Compare(a.PageUrl.ToString(), b.PageUrl.ToString(), StringComparison.Ordinal);
            });
        }
        return results.Count <= MaxMatches ? results : results.Take(MaxMatches).ToList();
    }
}
