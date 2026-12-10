using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace RevitMCPBridge2026.AgentFramework
{
    /// <summary>
    /// Reads a saved email (.eml, RFC 822 / MIME) into plain text for Banana Chat: who, when, subject, the message body
    /// and the names of its attachments. Pure .NET, no Revit and no UI, so it is unit tested (tests/UpdateTests/EmlReaderTests.cs).
    /// The body is the text/plain part when there is one, else the HTML part with its tags removed. Attachment content is
    /// not read: an email signature logo would otherwise reach the model as an image on every message.
    /// Never throws on a malformed file; the caller gets whatever could be read.
    /// </summary>
    public static class EmlReader
    {
        public const int MaxChars = 400000;      // same cap as .md/.txt attachments
        private const int MaxDepth = 8;          // nested multiparts
        private static readonly Encoding Latin1 = Encoding.GetEncoding(28591);   // 1 byte <-> 1 char, lossless for structure

        public sealed class Email
        {
            public string Subject = "", From = "", To = "", Cc = "", Date = "", Body = "";
            public List<string> Attachments = new List<string>();
        }

        public static bool IsEmlExtension(string ext) => string.Equals(ext, ".eml", StringComparison.OrdinalIgnoreCase);

        public static Email Parse(byte[] raw)
        {
            var mail = new Email();
            try
            {
                if (raw == null || raw.Length == 0) return mail;
                var text = Latin1.GetString(raw);
                SplitHeaders(text, out var headers, out var body);
                mail.Subject = DecodeWords(Get(headers, "subject"));
                mail.From = DecodeWords(Get(headers, "from"));
                mail.To = DecodeWords(Get(headers, "to"));
                mail.Cc = DecodeWords(Get(headers, "cc"));
                mail.Date = Get(headers, "date");
                string plain = null, html = null;
                Walk(headers, body, mail.Attachments, ref plain, ref html, 0);
                mail.Body = Tidy(plain ?? (html != null ? HtmlToText(html) : ""));
            }
            catch { /* a damaged file still yields the parts read so far */ }
            return mail;
        }

        /// <summary>The text that is attached to the chat message.</summary>
        public static string ToText(Email m, int maxChars = MaxChars)
        {
            var sb = new StringBuilder();
            sb.Append("Email: ").AppendLine(string.IsNullOrWhiteSpace(m.Subject) ? "(no subject)" : m.Subject);
            if (m.From.Length > 0) sb.Append("From: ").AppendLine(m.From);
            if (m.To.Length > 0) sb.Append("To: ").AppendLine(m.To);
            if (m.Cc.Length > 0) sb.Append("Cc: ").AppendLine(m.Cc);
            if (m.Date.Length > 0) sb.Append("Date: ").AppendLine(m.Date);
            if (m.Attachments.Count > 0)
                sb.Append("Attachments (names only, content not included): ").AppendLine(string.Join(", ", m.Attachments));
            sb.AppendLine();
            sb.Append(m.Body.Length > 0 ? m.Body : "(no readable text in this email)");
            var s = sb.ToString();
            return s.Length > maxChars ? s.Substring(0, maxChars) : s;
        }

        // ------------------------------------------------------------------ structure

        private static void Walk(Dictionary<string, string> headers, string body, List<string> attachments,
                                 ref string plain, ref string html, int depth)
        {
            var ctype = Get(headers, "content-type");
            var media = MediaType(ctype);
            var disposition = Get(headers, "content-disposition");
            var fileName = DecodeWords(Param(disposition, "filename") ?? Param(ctype, "name") ?? "");
            var isAttachment = disposition.TrimStart().StartsWith("attachment", StringComparison.OrdinalIgnoreCase);

            if (media.StartsWith("multipart/", StringComparison.Ordinal))
            {
                var boundary = Param(ctype, "boundary");
                if (string.IsNullOrEmpty(boundary) || depth >= MaxDepth) return;
                foreach (var part in SplitParts(body, boundary))
                {
                    SplitHeaders(part, out var ph, out var pb);
                    Walk(ph, pb, attachments, ref plain, ref html, depth + 1);
                }
                return;
            }
            if (isAttachment || (fileName.Length > 0 && !media.StartsWith("text/", StringComparison.Ordinal)))
            {
                attachments.Add(fileName.Length > 0 ? fileName : media);
                return;
            }
            if (media == "message/rfc822") { attachments.Add("(forwarded email)"); return; }
            if (media != "text/plain" && media != "text/html") return;

            var content = DecodeBody(body, Get(headers, "content-transfer-encoding"), Param(ctype, "charset"));
            if (media == "text/plain") { if (plain == null) plain = content; }
            else if (html == null) html = content;
        }

        private static void SplitHeaders(string text, out Dictionary<string, string> headers, out string body)
        {
            headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            text = text.TrimStart('\r', '\n');
            var m = Regex.Match(text, "\r?\n\r?\n");
            var head = m.Success ? text.Substring(0, m.Index) : text;
            body = m.Success ? text.Substring(m.Index + m.Length) : "";
            if (!m.Success && !Regex.IsMatch(head, @"^[!-9;-~]+:")) { body = text; return; }   // no headers at all
            string name = null; var value = new StringBuilder();
            foreach (var line in head.Split('\n'))
            {
                var l = line.TrimEnd('\r');
                if (l.Length > 0 && (l[0] == ' ' || l[0] == '\t')) { value.Append(' ').Append(l.Trim()); continue; }   // folded
                if (name != null && !headers.ContainsKey(name)) headers[name] = value.ToString().Trim();
                var colon = l.IndexOf(':');
                if (colon <= 0) { name = null; continue; }
                name = l.Substring(0, colon).Trim(); value.Clear(); value.Append(l.Substring(colon + 1));
            }
            if (name != null && !headers.ContainsKey(name)) headers[name] = value.ToString().Trim();
        }

        private static IEnumerable<string> SplitParts(string body, string boundary)
        {
            var marker = "--" + boundary;
            var parts = new List<string>();
            int pos = body.IndexOf(marker, StringComparison.Ordinal);
            while (pos >= 0)
            {
                var start = pos + marker.Length;
                if (start + 1 < body.Length && body[start] == '-' && body[start + 1] == '-') break;   // closing marker
                var next = body.IndexOf(marker, start, StringComparison.Ordinal);
                var chunk = next >= 0 ? body.Substring(start, next - start) : body.Substring(start);
                var nl = chunk.IndexOf('\n');                                                        // rest of the boundary line
                parts.Add(nl >= 0 ? chunk.Substring(nl + 1) : "");
                pos = next;
            }
            return parts;
        }

        private static string Get(Dictionary<string, string> h, string name) => h.TryGetValue(name, out var v) ? v : "";

        private static string MediaType(string contentType)
        {
            if (string.IsNullOrWhiteSpace(contentType)) return "text/plain";
            var semi = contentType.IndexOf(';');
            return (semi >= 0 ? contentType.Substring(0, semi) : contentType).Trim().ToLowerInvariant();
        }

        private static string Param(string header, string name)
        {
            if (string.IsNullOrEmpty(header)) return null;
            var m = Regex.Match(header, @"(?:^|;)\s*" + Regex.Escape(name) + @"\*?\s*=\s*(?:""([^""]*)""|([^;\s]+))", RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            var v = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            var star = Regex.Match(v, @"^[\w-]*'[\w-]*'(.*)$");                                      // RFC 2231: utf-8''name%20here
            if (star.Success) { try { v = Uri.UnescapeDataString(star.Groups[1].Value); } catch { } }
            return v;
        }

        // ------------------------------------------------------------------ decoding

        private static string DecodeBody(string body, string transferEncoding, string charset)
        {
            byte[] bytes;
            switch ((transferEncoding ?? "").Trim().ToLowerInvariant())
            {
                case "base64": bytes = FromBase64(body); break;
                case "quoted-printable": bytes = FromQuotedPrintable(body, false); break;
                default: bytes = Latin1.GetBytes(body); break;
            }
            return Charset(charset).GetString(bytes);
        }

        private static byte[] FromBase64(string s)
        {
            var clean = new StringBuilder(s.Length);
            foreach (var c in s) if (char.IsLetterOrDigit(c) || c == '+' || c == '/') clean.Append(c);
            while (clean.Length % 4 != 0) clean.Append('=');
            try { return Convert.FromBase64String(clean.ToString()); } catch { return new byte[0]; }
        }

        private static byte[] FromQuotedPrintable(string s, bool headerForm)
        {
            var o = new List<byte>(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                var c = s[i];
                if (headerForm && c == '_') { o.Add(0x20); continue; }
                if (c != '=') { o.Add((byte)c); continue; }
                if (i + 1 < s.Length && s[i + 1] == '\n') { i += 1; continue; }                                  // soft break, LF
                if (i + 2 < s.Length && s[i + 1] == '\r' && s[i + 2] == '\n') { i += 2; continue; }              // soft break, CRLF
                if (i + 2 < s.Length && Uri.IsHexDigit(s[i + 1]) && Uri.IsHexDigit(s[i + 2]))
                { o.Add(Convert.ToByte(s.Substring(i + 1, 2), 16)); i += 2; continue; }
                o.Add((byte)c);
            }
            return o.ToArray();
        }

        private static Encoding Charset(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return Encoding.UTF8;
            name = name.Trim().Trim('"').ToLowerInvariant();
            if (name == "utf-8" || name == "utf8" || name == "us-ascii" || name == "ascii") return Encoding.UTF8;
            try { return Encoding.GetEncoding(name); }
            catch { return Latin1; }   // windows-125x and iso-8859-x are not registered on .NET 8 without the code pages provider
        }

        /// <summary>RFC 2047 encoded words in a header: =?utf-8?B?...?= and =?utf-8?Q?...?=</summary>
        public static string DecodeWords(string header)
        {
            if (string.IsNullOrEmpty(header) || header.IndexOf("=?", StringComparison.Ordinal) < 0) return header ?? "";
            header = Regex.Replace(header, @"(\?=)\s+(=\?)", "$1$2");                                 // adjacent words join
            return Regex.Replace(header, @"=\?([^?\s]+)\?([bBqQ])\?([^?]*)\?=", m =>
            {
                try
                {
                    var bytes = char.ToLowerInvariant(m.Groups[2].Value[0]) == 'b' ? FromBase64(m.Groups[3].Value) : FromQuotedPrintable(m.Groups[3].Value, true);
                    return Charset(m.Groups[1].Value).GetString(bytes);
                }
                catch { return m.Value; }
            });
        }

        public static string HtmlToText(string html)
        {
            if (string.IsNullOrEmpty(html)) return "";
            var s = Regex.Replace(html, @"<(script|style|head)\b[^>]*>.*?</\1\s*>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            s = Regex.Replace(s, @"<!--.*?-->", "", RegexOptions.Singleline);
            s = Regex.Replace(s, @"<\s*br\s*/?\s*>", "\n", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"<\s*li\b[^>]*>", "\n- ", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"</\s*(p|div|tr|h[1-6]|table|blockquote|ul|ol)\s*>", "\n", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"</\s*t[dh]\s*>", "\t", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"<[^>]+>", "");
            return WebUtility.HtmlDecode(s);
        }

        private static string Tidy(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r\n", "\n").Replace('\r', '\n').Replace(' ', ' ');
            var lines = s.Split('\n').Select(l => l.TrimEnd());
            s = string.Join("\n", lines);
            s = Regex.Replace(s, @"\n{3,}", "\n\n");
            return s.Trim();
        }
    }
}
