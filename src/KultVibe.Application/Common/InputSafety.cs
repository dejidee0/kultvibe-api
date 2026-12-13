using System.Text;
using System.Text.RegularExpressions;

namespace KultVibe.Application.Common;

/// <summary>
/// Allow-list sanitiser for admin-written rich text (tournament rules, schedule, prizes). The format is the
/// small markdown subset the site renders (headings, lists, **bold**, links); everything else is plain text.
/// HTML tags and control characters are removed, and a link is kept only if it points to a site path,
/// https or mailto. Used before storing and again when the text is sent out.
/// </summary>
public static partial class RichTextSanitizer
{
    [GeneratedRegex(@"<\s*/?\s*[a-zA-Z!?][^>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTag();

    [GeneratedRegex(@"\[([^\]]*)\]\(((?:[^()\s]|\([^()\s]*\))*)\)", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownLink();

    public static string? Sanitize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Replace("\r\n", "\n").Replace('\r', '\n');
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
            if (c is '\n' or '\t' || (!char.IsControl(c) && c is not ('\u200B' or '\u200E' or '\u200F' or '\u202A' or '\u202B' or '\u202C' or '\u202D' or '\u202E' or '\uFEFF')))
                sb.Append(c);
        text = sb.ToString();
        // Repeat until stable so nested or split tags cannot reassemble.
        string previous;
        do { previous = text; text = HtmlTag().Replace(text, string.Empty); } while (text != previous);
        text = MarkdownLink().Replace(text, m => IsSafeLink(m.Groups[2].Value) ? m.Value : m.Groups[1].Value);
        text = text.Trim();
        return text.Length == 0 ? null : text;
    }

    public static bool IsSafeLink(string href)
        => (href.StartsWith('/') && !href.StartsWith("//") && !href.Contains('\\'))
           || href.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
           || href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Image type from the first bytes of the file (magic numbers), never from the name or the claimed type.</summary>
public static class ImageSignature
{
    public const int BytesNeeded = 12;

    /// <returns>"jpg", "png", "webp" or null.</returns>
    public static string? Detect(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF) return "jpg";
        if (head.Length >= 8 && head[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return "png";
        if (head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8)) return "webp";
        return null;
    }
}

/// <summary>URL allow-lists: https only, and the host must be on the list (or a subdomain of an entry).</summary>
public static class UrlAllowList
{
    /// <summary>Where match evidence may link to (video, clips and screenshots).</summary>
    public static readonly string[] EvidenceHosts =
    {
        "youtube.com", "youtu.be", "twitch.tv", "x.com", "twitter.com", "tiktok.com", "instagram.com", "facebook.com", "fb.watch",
        "imgur.com", "res.cloudinary.com", "drive.google.com", "discord.com", "cdn.discordapp.com", "media.discordapp.net", "streamable.com", "kick.com",
    };

    public static bool IsAllowed(string? url, IEnumerable<string> hosts, int maxLength = 500)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > maxLength) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        var host = uri.IdnHost.ToLowerInvariant();
        return hosts.Any(h => host == h || host.EndsWith("." + h, StringComparison.Ordinal));
    }
}
