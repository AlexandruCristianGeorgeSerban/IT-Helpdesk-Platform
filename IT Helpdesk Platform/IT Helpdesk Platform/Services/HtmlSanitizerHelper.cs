using System.Net;
using System.Text.RegularExpressions;
using Ganss.Xss;

namespace IT_Helpdesk_Platform.Services
{
    /// <summary>
    /// Sanitizes rich Knowledge Base HTML content using AngleSharp-backed HtmlSanitizer to prevent XSS.
    /// </summary>
    public static class HtmlSanitizerHelper
    {
        private static readonly string[] DisallowedTags = { "script", "iframe", "object", "embed", "form", "style", "link", "meta", "svg" };

        private static readonly Regex HtmlTagPresenceRegex = new(
            @"<\s*[a-zA-Z!/]",
            RegexOptions.Compiled);

        public static string SanitizeHtml(string? input)
        {
            if (string.IsNullOrWhiteSpace(input)) return string.Empty;

            // If content contains no HTML tags, HTML-encode it so characters like '<' or '&' render safely
            if (!HtmlTagPresenceRegex.IsMatch(input))
            {
                return WebUtility.HtmlEncode(input).Replace("\n", "<br />");
            }

            var sanitizer = new HtmlSanitizer();
            foreach (var tag in DisallowedTags)
            {
                sanitizer.AllowedTags.Remove(tag);
            }
            sanitizer.AllowedSchemes.Clear();
            sanitizer.AllowedSchemes.Add("http");
            sanitizer.AllowedSchemes.Add("https");
            sanitizer.AllowedSchemes.Add("mailto");

            return sanitizer.Sanitize(input);
        }
    }
}
