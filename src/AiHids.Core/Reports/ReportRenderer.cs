using System.Text;
using System.Text.RegularExpressions;
using AiHids.Core.Models;

namespace AiHids.Core.Reports;

public static partial class ReportRenderer
{
    public static string RenderAnalysisMarkdown(AnalysisReport report, AnalysisStatusRecord? status = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# AI-HIDS Analýza snímku");
        sb.AppendLine();
        sb.AppendLine($"> **Upozornění:** Výsledky AI analýzy jsou triage hypotézy pro ověření člověkem, nikoliv automatický verdikt. Hodnocení `{EscapeInlineCode(report.OverallAssessment)}` nikdy neprokazuje nepřítomnost malwaru.");
        sb.AppendLine();
        sb.AppendLine($"- **Case ID:** `{EscapeInlineCode(report.CaseId)}`");
        sb.AppendLine($"- **Schema verze:** `{report.SchemaVersion}`");
        sb.AppendLine($"- **Celkové hodnocení:** `{EscapeInlineCode(report.OverallAssessment)}`");
        if (status is not null)
        {
            sb.AppendLine($"- **Analyzováno (UTC):** `{EscapeInlineCode(status.UpdatedAtUtc)}`");
            sb.AppendLine($"- **Codex CLI verze:** `{EscapeInlineCode(status.CodexVersion ?? "unknown")}`");
            sb.AppendLine($"- **Počet částí vstupu:** `{status.PartCount}`");
        }
        sb.AppendLine();

        sb.AppendLine("## Shrnutí");
        sb.AppendLine();
        sb.AppendLine(SanitizeUntrustedProse(report.Summary));
        sb.AppendLine();

        sb.AppendLine($"## Nálezy ({report.Findings.Count})");
        sb.AppendLine();

        if (report.Findings.Count == 0)
        {
            sb.AppendLine("Nebyly reportovány žádné konkrétní nálezy.");
            sb.AppendLine();
        }
        else
        {
            foreach (AnalysisFinding finding in report.Findings)
            {
                sb.AppendLine($"### [{EscapeInlineCode(finding.Severity.ToUpperInvariant())}] {EscapeInlineCode(finding.Id)} — {EscapeInlineCode(finding.Category)} (confidence: {finding.Confidence:0.00})");
                sb.AppendLine();
                sb.AppendLine($"**Zdůvodnění:** {SanitizeUntrustedProse(finding.Reasoning)}");
                sb.AppendLine();
                sb.AppendLine($"**Alternativní neškodné vysvětlení:** {SanitizeUntrustedProse(finding.BenignExplanation)}");
                sb.AppendLine();

                if (finding.Evidence.Count > 0)
                {
                    sb.AppendLine("**Evidence:**");
                    foreach (EvidenceItem ev in finding.Evidence)
                    {
                        sb.AppendLine($"- `{EscapeInlineCode(ev.Section)}` / `{EscapeInlineCode(ev.RecordId)}` / `{EscapeInlineCode(ev.Field)}`: `{EscapeInlineCode(ev.Value)}`");
                    }
                    sb.AppendLine();
                }

                if (finding.HumanVerification.Count > 0)
                {
                    sb.AppendLine("**Doporučené bezpečné ověření člověkem:**");
                    foreach (string step in finding.HumanVerification)
                    {
                        sb.AppendLine($"- {SanitizeUntrustedProse(step)}");
                    }
                    sb.AppendLine();
                }

                if (finding.MissingData.Count > 0)
                {
                    sb.AppendLine("**Chybějící data:**");
                    foreach (string m in finding.MissingData)
                    {
                        sb.AppendLine($"- {SanitizeUntrustedProse(m)}");
                    }
                    sb.AppendLine();
                }
            }
        }

        sb.AppendLine("## Mezery v pokrytí (Coverage Gaps)");
        sb.AppendLine();
        if (report.CoverageGaps.Count == 0)
        {
            sb.AppendLine("- Žádné neuvedeny.");
        }
        else
        {
            foreach (string gap in report.CoverageGaps)
            {
                sb.AppendLine($"- {SanitizeUntrustedProse(gap)}");
            }
        }
        sb.AppendLine();

        sb.AppendLine("## Omezení (Limitations)");
        sb.AppendLine();
        if (report.Limitations.Count == 0)
        {
            sb.AppendLine("- Žádná neuvedena.");
        }
        else
        {
            foreach (string lim in report.Limitations)
            {
                sb.AppendLine($"- {SanitizeUntrustedProse(lim)}");
            }
        }

        return sb.ToString();
    }

    public static string SanitizeUntrustedProse(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        // Prevent active HTML injection and deceptive Markdown links/images from untrusted model output.
        string sanitized = text
            .Replace("\r\n", "\n")
            .Replace("\r", "\n")
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;");

        // Neutralize Markdown images ![alt](url) and links [text](url)
        sanitized = MarkdownLinkOrImageRegex().Replace(sanitized, m =>
        {
            string prefix = m.Groups[1].Value == "!" ? "[image] " : string.Empty;
            string label = m.Groups[2].Value;
            string target = m.Groups[3].Value;
            return $"{prefix}{label} (`{EscapeInlineCode(target)}`)";
        });

        // Neutralize bare URLs so they are not active clickable links in viewers.
        sanitized = BareUrlRegex().Replace(sanitized, m => $"`{EscapeInlineCode(m.Value)}`");

        return sanitized.Replace("\n", "  \n");
    }

    public static string EscapeInlineCode(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text
            .Replace("\r", " ")
            .Replace("\n", " ")
            .Replace("`", "'")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;");
    }

    [GeneratedRegex(@"(!?)\[([^\]]*)\]\(((?:[^()\s]+|\([^()\s]*\))+(?:\s+""[^""]*"")?)\)", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownLinkOrImageRegex();

    [GeneratedRegex(@"(?<!`)(?:https?|ftp|file|javascript|data|ms-msdt)://[^\s<>`]+|(?<!`)javascript:[^\s<>`]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BareUrlRegex();
}
