using System;
using System.Text;
using RevitMCPBridge2026.AgentFramework;
using Xunit;

namespace RevitMCPBridge.UpdateTests
{
    // 2026-12-10: a saved email (.eml) dropped on Banana Chat is read into text: who, when, subject, body, attachment names.
    public class EmlReaderTests
    {
        private static EmlReader.Email P(string eml) => EmlReader.Parse(Encoding.UTF8.GetBytes(eml.Replace("\r\n", "\n").Replace("\n", "\r\n")));

        [Fact]
        public void A_plain_email_gives_headers_and_body()
        {
            var m = P("From: Dana Engineer <dana@example.com>\nTo: arch@example.com\nCc: pm@example.com\nSubject: Beam at grid C\nDate: Thu, 10 Dec 2026 09:15:00 -0800\n\nPlease change the beam at grid C to a 5.25 x 11.875 PSL.\n\nThanks,\nDana\n");
            Assert.Equal("Beam at grid C", m.Subject);
            Assert.Equal("Dana Engineer <dana@example.com>", m.From);
            Assert.Equal("pm@example.com", m.Cc);
            Assert.Contains("5.25 x 11.875 PSL", m.Body);
            var t = EmlReader.ToText(m);
            Assert.StartsWith("Email: Beam at grid C", t);
            Assert.Contains("From: Dana Engineer", t);
            Assert.Contains("Date: Thu, 10 Dec 2026", t);
            Assert.DoesNotContain("Attachments", t);
        }

        [Fact]
        public void Folded_headers_and_encoded_subjects_are_decoded()
        {
            var m = P("Subject: =?UTF-8?B?UmV2aXNlZCBzdGFpciDigJMgb3B0aW9uIEI=?=\nFrom: =?utf-8?Q?Jos=C3=A9_Ruiz?= <jose@example.com>\nTo: a@example.com,\n b@example.com\n\nbody\n");
            Assert.Equal("Revised stair – option B", m.Subject);
            Assert.Equal("José Ruiz <jose@example.com>", m.From);
            Assert.Equal("a@example.com, b@example.com", m.To);
        }

        [Fact]
        public void Quoted_printable_bodies_lose_their_soft_breaks()
        {
            var m = P("Subject: qp\nContent-Type: text/plain; charset=\"utf-8\"\nContent-Transfer-Encoding: quoted-printable\n\nThe header over the opening is 3=C2=BD\" x 9=C2=BC\" and the note is long enough to wr=\nap onto a second line.\n");
            Assert.Contains("3½\" x 9¼\"", m.Body);
            Assert.Contains("long enough to wrap onto a second line.", m.Body);
        }

        [Fact]
        public void Base64_bodies_are_decoded()
        {
            var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("Move the heat pump to the north side.\r\nKeep 24\" clear."));
            var m = P("Subject: b64\nContent-Type: text/plain; charset=utf-8\nContent-Transfer-Encoding: base64\n\n" + b64.Substring(0, 40) + "\n" + b64.Substring(40) + "\n");
            Assert.Equal("Move the heat pump to the north side.\nKeep 24\" clear.", m.Body);
        }

        private const string Alt =
            "Subject: alt\nMIME-Version: 1.0\nContent-Type: multipart/alternative; boundary=\"b1\"\n\npreamble\n" +
            "--b1\nContent-Type: text/plain; charset=utf-8\n\nPlain version of the note.\n" +
            "--b1\nContent-Type: text/html; charset=utf-8\n\n<html><body><p>HTML version</p></body></html>\n--b1--\nepilogue\n";

        [Fact]
        public void Multipart_alternative_prefers_the_plain_text_part()
        {
            var m = P(Alt);
            Assert.Equal("Plain version of the note.", m.Body);
        }

        [Fact]
        public void An_html_only_email_is_stripped_to_text()
        {
            var m = P("Subject: html\nContent-Type: text/html; charset=utf-8\n\n<html><head><style>p{color:red}</style></head><body><p>Window W3 &amp; W4 change to 3'-0&quot; wide.</p><div>Second line<br>third line</div><ul><li>one</li><li>two</li></ul><script>x()</script></body></html>\n");
            Assert.Contains("Window W3 & W4 change to 3'-0\" wide.", m.Body);
            Assert.Contains("Second line\nthird line", m.Body);
            Assert.Contains("- one", m.Body);
            Assert.DoesNotContain("color:red", m.Body);
            Assert.DoesNotContain("x()", m.Body);
            Assert.DoesNotContain("<", m.Body);
        }

        [Fact]
        public void Attachments_are_listed_by_name_and_their_content_is_left_out()
        {
            var m = P(
                "Subject: with files\nContent-Type: multipart/mixed; boundary=outer\n\n" +
                "--outer\nContent-Type: multipart/alternative; boundary=inner\n\n" +
                "--inner\nContent-Type: text/plain\n\nSee the attached redlines.\n" +
                "--inner\nContent-Type: text/html\n\n<p>See the attached redlines.</p>\n--inner--\n" +
                "--outer\nContent-Type: application/pdf; name=\"A2.1 redlines.pdf\"\nContent-Disposition: attachment; filename=\"A2.1 redlines.pdf\"\nContent-Transfer-Encoding: base64\n\nJVBERi0xLjcKSEVMTE8=\n" +
                "--outer\nContent-Type: image/png; name=\"logo.png\"\nContent-ID: <logo>\nContent-Transfer-Encoding: base64\n\niVBORw0KGgo=\n" +
                "--outer\nContent-Type: text/plain; name=\"notes.txt\"\nContent-Disposition: attachment; filename*=utf-8''site%20notes.txt\n\nSECRET-ATTACHMENT-TEXT\n" +
                "--outer--\n");
            Assert.Equal("See the attached redlines.", m.Body);
            Assert.Equal(new[] { "A2.1 redlines.pdf", "logo.png", "site notes.txt" }, m.Attachments);
            var t = EmlReader.ToText(m);
            Assert.Contains("Attachments (names only, content not included): A2.1 redlines.pdf, logo.png, site notes.txt", t);
            Assert.DoesNotContain("SECRET-ATTACHMENT-TEXT", t);
            Assert.DoesNotContain("JVBERi0", t);
        }

        [Fact]
        public void Unix_line_endings_read_the_same()
        {
            var m = EmlReader.Parse(Encoding.UTF8.GetBytes(Alt));   // LF only
            Assert.Equal("alt", m.Subject);
            Assert.Equal("Plain version of the note.", m.Body);
        }

        [Fact]
        public void A_legacy_charset_does_not_throw()
        {
            var raw = Encoding.GetEncoding(28591).GetBytes("Subject: latin\r\nContent-Type: text/plain; charset=windows-1252\r\n\r\nCafé at 12° slope\r\n");
            var m = EmlReader.Parse(raw);
            Assert.Equal("Café at 12° slope", m.Body);
        }

        [Fact]
        public void Long_text_is_capped_and_an_empty_email_says_so()
        {
            var m = P("Subject: long\n\n" + new string('x', 5000));
            Assert.Equal(1000, EmlReader.ToText(m, 1000).Length);
            var empty = EmlReader.ToText(P("Subject: nothing\nContent-Type: multipart/mixed; boundary=z\n\n--z\nContent-Type: application/pdf; name=a.pdf\n\nAAAA\n--z--\n"));
            Assert.Contains("(no readable text in this email)", empty);
            Assert.Contains("a.pdf", empty);
        }

        [Theory]
        [InlineData("")]
        [InlineData("not an email at all")]
        [InlineData("Content-Type: multipart/mixed\n\nno boundary given")]
        [InlineData("Content-Type: multipart/mixed; boundary=q\n\n--q\n--q\n--q")]
        [InlineData("Subject: =?utf-8?B?!!!?=\nContent-Transfer-Encoding: base64\n\n@@@@")]
        public void Damaged_input_never_throws(string eml)
        {
            var m = EmlReader.Parse(Encoding.UTF8.GetBytes(eml));
            Assert.NotNull(EmlReader.ToText(m));
            Assert.NotNull(EmlReader.Parse(null));
        }

        // Point BM_EML_SAMPLE at a real saved email to see exactly what Banana Chat would receive. Skipped when unset.
        [Fact]
        public void A_real_file_reads_without_error_when_one_is_given()
        {
            var path = Environment.GetEnvironmentVariable("BM_EML_SAMPLE");
            if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return;
            var m = EmlReader.Parse(System.IO.File.ReadAllBytes(path));
            var t = EmlReader.ToText(m);
            Assert.StartsWith("Email: ", t);
            var dump = Environment.GetEnvironmentVariable("BM_EML_DUMP");
            if (!string.IsNullOrEmpty(dump)) System.IO.File.WriteAllText(dump, t);
        }

        [Fact]
        public void Only_the_eml_extension_is_an_email()
        {
            Assert.True(EmlReader.IsEmlExtension(".eml"));
            Assert.True(EmlReader.IsEmlExtension(".EML"));
            Assert.False(EmlReader.IsEmlExtension(".msg"));
            Assert.False(EmlReader.IsEmlExtension(".txt"));
        }
    }
}
