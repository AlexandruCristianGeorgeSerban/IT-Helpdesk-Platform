using System.Net;
using System.Text.RegularExpressions;

namespace IT_Helpdesk_Platform.Services
{
    /// <summary>
    /// Strips dangerous scripts, iframes, inline event handlers, and javascript: URIs from rich KB content.
    /// </summary>
    public static class HtmlSanitizerHelper
    {
        private static readonly Regex DangerousTagRegex = new(
            @"<\s*(script|iframe|object|embed|form|style|link|meta)\b[^>]*>[\s\S]*?<\s*/\s*\1\s*>|<\s*(script|iframe|object|embed|form|style|link|meta)\b[^>]*\/?>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex EventHandlerAttrRegex = new(
            @"\s+on\w+\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex DangerousUriRegex = new(
            @"(href|src)\s*=\s*([""'])\s*(?:javascript|vbscript|data\s*:\s*text/html)\s*:[^""']*\2",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static string SanitizeHtml(string? input)
        {
            if (string.IsNullOrWhiteSpace(input)) return string.Empty;

            // If content contains no HTML tags, HTML-encode it so characters like '<' or '&' render safely
            if (!Regex.IsMatch(input, @"<\s*[a-zA-Z!/]"))
            {
                return WebUtility.HtmlEncode(input).Replace("\n", "<br />");
            }

            string sanitized = DangerousTagRegex.Replace(input, string.Empty);
            sanitized = EventHandlerAttrRegex.Replace(sanitized, string.Empty);
            sanitized = DangerousUriRegex.Replace(sanitized, "$1=$2#$2");
            return sanitized;
        }
    }
}
