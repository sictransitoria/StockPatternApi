using StockPatternApi.Helpers;
using StockPatternApi.Models;
using System.Net;
using System.Net.Mail;
using System.Text;
using System.Text.Json;

namespace StockPatternApi.Services
{
    public class EmailService
    {
        /// <summary>
        /// Backward-compatible sender: serializes the payload as indented JSON in a plain-text/pre body.
        /// Prefer <see cref="SendSetupsDigest"/> for setup digest emails.
        /// </summary>
        public void SendEmail(object tickerData)
        {
            DateTime currentDate = DateTime.Now;
            string formattedDate = currentDate.ToString("M/d/yyyy");
            string bodyJson = JsonSerializer.Serialize(tickerData, new JsonSerializerOptions
            {
                WriteIndented = true,
                MaxDepth = 10
            });

            string htmlBody =
                "<!DOCTYPE html><html><body style=\"margin:0;padding:16px;background:#f5f5f5;font-family:Segoe UI,Arial,sans-serif;\">" +
                "<pre style=\"white-space:pre-wrap;word-wrap:break-word;background:#fff;border:1px solid #ddd;padding:16px;border-radius:4px;font-size:13px;color:#222;\">" +
                WebUtility.HtmlEncode(bodyJson) +
                "</pre></body></html>";

            SendHtmlMail(
                subject: "Set Ups for " + formattedDate,
                htmlBody: htmlBody);
        }

        /// <summary>
        /// Sends a visually styled HTML digest of published stock setups.
        /// </summary>
        public void SendSetupsDigest(IEnumerable<StockSetups> setups, DateTime generatedAt, string? subtitle = null)
        {
            // B Falling Wedge setups are never emailed (Michael, 2026-10-13).
            var list = setups?.Where(s => !(s.Signal ?? "").StartsWith("B Falling Wedge", StringComparison.Ordinal)).ToList() ?? new List<StockSetups>();
            int count = list.Count;
            string datePart = generatedAt.ToString("M/d/yyyy");
            string subject = $"Surrender Flow — Setups for {datePart}";
            if (count > 0)
                subject = $"StockPatternAPIBot Setups — {datePart} ({count})";

            string effectiveSubtitle = string.IsNullOrWhiteSpace(subtitle)
                ? "falling wedge breakout with volume confirmation and R:R >= 2.0"
                : subtitle.Trim();

            string htmlBody = BuildSetupsDigestHtml(list, generatedAt, effectiveSubtitle);
            SendHtmlMail(subject, htmlBody);
        }

        private static string BuildSetupsDigestHtml(List<StockSetups> setups, DateTime generatedAt, string subtitle)
        {
            var sb = new StringBuilder();
            int count = setups.Count;
            string generatedLocal = generatedAt.ToString("M/d/yyyy h:mm:ss tt");
            string encodedSubtitle = WebUtility.HtmlEncode(subtitle);
            string versionLabel = GetAppVersionLabel();

            const string font = "-apple-system,BlinkMacSystemFont,'Segoe UI',Helvetica,Arial,sans-serif";
            const string text = "#0b0b0f";
            const string sub = "#5c5c6b";
            const string pageBg = "#e8ecff";
            const string cardBg = "#ffffff";
            const string cardBorder = "#dde1f2";
            const string cardRadius = "24px";
            const string cardShadow = "0 12px 40px rgba(31,38,135,0.16)";

            sb.Append("<!DOCTYPE html>");
            sb.Append("<html lang=\"en\"><head><meta charset=\"utf-8\"/>");
            sb.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"/>");
            sb.Append("<meta name=\"color-scheme\" content=\"light dark\"/>");
            sb.Append("<meta name=\"supported-color-schemes\" content=\"light dark\"/>");
            sb.Append("<title>Surrender Flow Strategy — Stock Setups</title>");
            sb.Append("<style>");
            sb.Append("@media (prefers-color-scheme: dark) {");
            sb.Append("  .email-page { background-color:#0a0c18 !important; }");
            sb.Append("  .email-card { background-color:#2a2a36 !important; border-color:#3a3a4a !important; }");
            sb.Append("  .email-title, .email-ticker, .email-metric-val, .email-empty-title { color:#f5f5f7 !important; }");
            sb.Append("  .email-sub, .email-meta, .email-footer, .email-empty-body, .email-metric-label { color:#a8a8b3 !important; }");
            sb.Append("  .email-pill { background-color:#eceef8 !important; border-color:#3a3a4a !important; color:#f5f5f7 !important; }");
            sb.Append("  .email-row-good { background-color:#1e3d28 !important; border-color:#2a4a34 !important; }");
            sb.Append("  .email-row-warn { background-color:#3d2e14 !important; border-color:#4a3a1e !important; }");
            sb.Append("  .email-row-coil { background-color:#1a2a44 !important; border-color:#243552 !important; }");
            sb.Append("}");
            sb.Append("</style></head>");

            sb.Append("<body class=\"email-page\" style=\"margin:0;padding:0;background:").Append(pageBg)
              .Append(";font-family:").Append(font).Append(";color:").Append(text).Append(";\">");

            // Solid page color first, then the lavender-to-pink gradient for clients that support it.
            sb.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" class=\"email-page\" style=\"background:")
              .Append(pageBg).Append(";background:linear-gradient(135deg,#e8ecff,#fdeffb);padding:24px 12px;\">");
            sb.Append("<tr><td align=\"center\">");
            sb.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"max-width:680px;border-collapse:separate;\">");

            // Header card with SF badge
            sb.Append("<tr><td class=\"email-card\" style=\"background:").Append(cardBg)
              .Append(";border:1px solid ").Append(cardBorder).Append(";border-radius:").Append(cardRadius)
              .Append(";box-shadow:").Append(cardShadow).Append(";padding:18px 22px;\">");
            sb.Append("<table role=\"presentation\" cellpadding=\"0\" cellspacing=\"0\"><tr>");
            sb.Append("<td width=\"40\" height=\"40\" valign=\"middle\" align=\"center\" style=\"width:40px;height:40px;background:#0a84ff;background:linear-gradient(145deg,#7aa2ff,#0a84ff);border-radius:12px;color:#ffffff;font-size:14px;font-weight:700;letter-spacing:0.02em;line-height:40px;text-align:center;\">SF</td>");
            sb.Append("<td valign=\"middle\" style=\"padding-left:12px;\">");
            sb.Append("<div class=\"email-title\" style=\"color:").Append(text).Append(";font-size:22px;font-weight:700;letter-spacing:-0.01em;line-height:1.2;\">Surrender Flow Strategy</div>");
            sb.Append("<div class=\"email-sub\" style=\"color:").Append(sub).Append(";font-size:12.5px;margin-top:4px;\">Stock Setups</div>");
            sb.Append("</td></tr></table>");
            sb.Append("<div style=\"margin-top:12px;\">");
            sb.Append("<span class=\"email-pill\" style=\"display:inline-block;background:#f3f5ff;border:1px solid ").Append(cardBorder)
              .Append(";color:").Append(text).Append(";font-size:11.5px;font-weight:600;letter-spacing:0.04em;padding:3px 11px;border-radius:999px;\">");
            sb.Append(encodedSubtitle);
            sb.Append("</span></div>");
            sb.Append("</td></tr>");

            sb.Append(SpacerRow(16));

            // Meta card
            sb.Append("<tr><td class=\"email-card\" style=\"background:").Append(cardBg)
              .Append(";border:1px solid ").Append(cardBorder).Append(";border-radius:").Append(cardRadius)
              .Append(";box-shadow:").Append(cardShadow).Append(";padding:14px 22px;\">");
            sb.Append("<div class=\"email-meta\" style=\"font-size:13px;color:").Append(sub).Append(";line-height:1.5;\">");
            sb.Append("Generated <strong style=\"color:").Append(text).Append(";\">").Append(WebUtility.HtmlEncode(generatedLocal)).Append("</strong>");
            sb.Append(" &nbsp;·&nbsp; ");
            sb.Append("<strong style=\"color:").Append(text).Append(";\">").Append(count).Append("</strong> setup").Append(count == 1 ? "" : "s");
            sb.Append(" &nbsp;·&nbsp; ");
            sb.Append(encodedSubtitle);
            sb.Append("</div></td></tr>");

            sb.Append(SpacerRow(16));

            // Body card
            sb.Append("<tr><td class=\"email-card\" style=\"background:").Append(cardBg)
              .Append(";border:1px solid ").Append(cardBorder).Append(";border-radius:").Append(cardRadius)
              .Append(";box-shadow:").Append(cardShadow).Append(";padding:20px 22px;\">");

            if (count == 0)
            {
                sb.Append("<div style=\"text-align:center;padding:28px 8px;\">");
                sb.Append("<div class=\"email-empty-title\" style=\"font-size:18px;font-weight:600;color:").Append(text).Append(";margin-bottom:8px;\">No setups published</div>");
                sb.Append("<div class=\"email-empty-body\" style=\"font-size:14px;line-height:1.5;color:").Append(sub).Append(";\">The scan completed successfully, but no falling wedge breakout setups with volume confirmation and R:R >= 2.0 met the publish criteria this run. Check back after the next market session.</div>");
                sb.Append("</div>");
            }
            else
            {
                for (int i = 0; i < setups.Count; i++)
                {
                    AppendSetupCard(sb, setups[i]);
                    if (i < setups.Count - 1)
                        sb.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\"><tr><td style=\"height:10px;font-size:0;line-height:0;\">&nbsp;</td></tr></table>");
                }
            }

            sb.Append("</td></tr>");

            sb.Append(SpacerRow(16));

            // Footer card
            sb.Append("<tr><td class=\"email-card email-footer\" style=\"background:").Append(cardBg)
              .Append(";border:1px solid ").Append(cardBorder).Append(";border-radius:").Append(cardRadius)
              .Append(";box-shadow:").Append(cardShadow).Append(";padding:14px 22px;text-align:center;color:")
              .Append(sub).Append(";font-size:12px;\">");
            sb.Append("© 2026 Surrender Flow Strategy · ").Append(WebUtility.HtmlEncode(versionLabel));
            sb.Append("</td></tr>");

            sb.Append("</table></td></tr></table>");
            sb.Append("</body></html>");
            return sb.ToString();
        }

        private static string SpacerRow(int pixels)
        {
            return "<tr><td style=\"height:" + pixels + "px;font-size:0;line-height:0;\">&nbsp;</td></tr>";
        }

        private static string GetAppVersionLabel()
        {
            // Assembly version from the csproj <Version> (1.1.0 displays as v1.1). Avoid GetCustomAttribute
            // here: walking assembly attributes can pull in ASP.NET types we don't need to send mail.
            return AppVersion.LabelFromAssemblyName();
        }

        private static void GetSignalColors(string signal, out string rowBg, out string rowClass, out string pillSolid, out string pillGradient, out string pillFg)
        {
            if (signal.Contains("Triggered", StringComparison.OrdinalIgnoreCase))
            {
                rowBg = "#fff6e5";
                rowClass = "email-row-warn";
                pillSolid = "#ff9f0a";
                pillGradient = "linear-gradient(145deg,#ffd60a,#ff9f0a)";
                pillFg = "#3a2500";
                return;
            }

            if (signal.Contains("Coil & Go", StringComparison.OrdinalIgnoreCase))
            {
                rowBg = "#e8f1ff";
                rowClass = "email-row-coil";
                pillSolid = "#0a84ff";
                pillGradient = "#0a84ff";
                pillFg = "#ffffff";
                return;
            }

            rowBg = "#e8f8ed";
            rowClass = "email-row-good";
            pillSolid = "#34c759";
            pillGradient = "linear-gradient(145deg,#5fe07f,#34c759)";
            pillFg = "#05290f";
        }

        private static void AppendSetupCard(StringBuilder sb, StockSetups s)
        {
            GetSignalColors(s.Signal ?? "", out string rowBg, out string rowClass, out string pillSolid, out string pillGradient, out string pillFg);

            sb.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" class=\"").Append(rowClass)
              .Append("\" style=\"border-collapse:separate;border:1px solid #dde1f2;border-radius:16px;background:")
              .Append(rowBg).Append(";\">");
            sb.Append("<tr><td style=\"padding:14px 16px;\">");

            sb.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\"><tr>");
            sb.Append("<td valign=\"middle\" class=\"email-ticker\" style=\"font-size:16px;font-weight:700;color:#0b0b0f;letter-spacing:-0.01em;padding:0 8px 0 0;\">");
            sb.Append(WebUtility.HtmlEncode(s.Ticker ?? ""));
            sb.Append("</td>");
            sb.Append("<td valign=\"middle\" align=\"right\" style=\"text-align:right;\">");
            sb.Append("<span style=\"display:inline-block;background:").Append(pillSolid)
              .Append(";background:").Append(pillGradient)
              .Append(";color:").Append(pillFg)
              .Append(";font-size:11px;font-weight:600;letter-spacing:0.03em;padding:4px 10px;border-radius:999px;line-height:1.3;\">");
            sb.Append(WebUtility.HtmlEncode(s.Signal ?? ""));
            sb.Append("</span>");
            sb.Append("</td></tr></table>");

            sb.Append("<div class=\"email-meta\" style=\"font-size:12px;color:#5c5c6b;margin:6px 0 12px 0;\">");
            sb.Append(WebUtility.HtmlEncode(s.Date.ToString("M/d/yyyy h:mm:ss tt")));
            sb.Append("</div>");

            sb.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\">");
            sb.Append("<tr>");
            AppendMetric(sb, "Risk/Share", s.RiskPerShare.ToString("F2"));
            AppendMetric(sb, "Reward/Share", s.RewardPerShare.ToString("F2"));
            AppendMetric(sb, "R:R", s.RewardToRisk.ToString("F2"), bold: true);
            sb.Append("</tr><tr>");
            AppendMetric(sb, "Take Profit", s.TakeProfit.ToString("F2"));
            AppendMetric(sb, "Stop Loss", s.StopLoss.ToString("F2"));
            sb.Append("<td></td>");
            sb.Append("</tr></table>");

            sb.Append("</td></tr></table>");
        }

        private static void AppendMetric(StringBuilder sb, string label, string value, bool bold = false)
        {
            string weight = bold ? "700" : "400";
            sb.Append("<td valign=\"top\" style=\"padding:0 8px 8px 0;width:33%;\">");
            sb.Append("<div class=\"email-metric-label\" style=\"font-size:10px;font-weight:600;letter-spacing:0.04em;text-transform:uppercase;color:#5c5c6b;margin:0 0 2px 0;\">");
            sb.Append(WebUtility.HtmlEncode(label));
            sb.Append("</div>");
            sb.Append("<div class=\"email-metric-val\" style=\"font-size:14px;font-weight:").Append(weight).Append(";color:#0b0b0f;\">");
            sb.Append(WebUtility.HtmlEncode(value));
            sb.Append("</div></td>");
        }

        private void SendHtmlMail(string subject, string htmlBody)
        {
            string fromEmail = Keys.EMAIL_FROM;
            string toEmail = Keys.EMAIL_TO;

            using var smtpClient = new SmtpClient(Keys.SMTP_SERVER, Keys.Port)
            {
                Credentials = new NetworkCredential(fromEmail, Keys.EMAIL_PASSWORD),
                EnableSsl = true
            };

            using var mail = new MailMessage(fromEmail, toEmail, subject, htmlBody)
            {
                IsBodyHtml = true
            };

            try
            {
                smtpClient.Send(mail);
            }
            catch (SmtpException ex)
            {
                throw new Exception("Failed to send email: " + ex.Message);
            }
        }
    }
}
