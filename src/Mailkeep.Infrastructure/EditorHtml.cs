using System.Text.RegularExpressions;

namespace Mailkeep.Infrastructure;

public static partial class EditorHtml
{
    /// <summary>A letter's HTML with its wrapper removed, so it can sit inside another page: the doctype,
    /// the html and body tags go, the head's styles stay, and anything that could run is stripped.</summary>
    public static string Fragment(string html)
    {
        var body = MessageHtmlSafety.StripActiveContent(html);
        body = EventAttribute().Replace(body, "");
        body = Regex.Replace(body, @"<!doctype[^>]*>", "", RegexOptions.IgnoreCase);
        body = Regex.Replace(body, @"</?(html|body|head)\b[^>]*>", "", RegexOptions.IgnoreCase);
        body = Regex.Replace(body, @"<meta\b[^>]*>", "", RegexOptions.IgnoreCase);
        body = Regex.Replace(body, @"<title\b[^>]*>.*?</title>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return body;
    }

    public static string Document(string? bodyHtml)
    {
        const string csp = "default-src 'none'; img-src data:; style-src 'unsafe-inline'; font-src data:";
        return "<!doctype html><html><head><meta charset=\"utf-8\"><meta http-equiv=\"Content-Security-Policy\" content=\"" + csp + "\">" + MessageHtmlSafety.NoDnsPrefetch
            + "<style>body{font-family:Arial,sans-serif;font-size:10pt;margin:0;padding:8px;box-sizing:border-box;min-height:100vh;outline:none}</style></head>"
            + "<body contenteditable=\"true\" spellcheck=\"true\">" + Fragment(bodyHtml ?? "") + "</body></html>";
    }

    [GeneratedRegex(@"\s+on[a-z]+\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EventAttribute();
}
