using System.Text;

namespace Gatevio.Web.Services;

/// <summary>
/// The page every document this product hands out is printed on.
///
/// Extracted when the second one arrived. A stylesheet copied into two generators
/// drifts: one gets a fix, the other keeps the bug, and a customer with both open
/// sees two documents that claim to come from the same system and do not look like
/// it. The shell is also the place the two standing statements live — no plates,
/// no enforcement — so neither document can be produced without them.
/// </summary>
public static class DocumentShell
{
    public static StringBuilder Open(string title)
    {
        var sb = new StringBuilder();
        sb.Append("""
<!DOCTYPE html>
<html lang="en"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
""");
        sb.Append($"<title>{Escape(title)}</title>\n");
        sb.Append("""
<style>
  @page { margin: 18mm 16mm; }
  body { font: 11pt/1.55 Georgia, 'Times New Roman', serif; color: #1a1d21;
         max-width: 190mm; margin: 0 auto; padding: 24px; }
  h1 { font-size: 20pt; margin: 0 0 4px; line-height: 1.25; }
  h2 { font-size: 13pt; margin: 30px 0 10px; padding-bottom: 5px;
       border-bottom: 1px solid #d4d8de; }
  h3 { font-size: 11pt; margin: 18px 0 6px; }
  .sub { color: #5b626b; font-size: 10pt; margin-bottom: 20px; }
  .lede { font-size: 12pt; background: #f6f7f9; border-left: 3px solid #2f6fdb;
          padding: 12px 16px; margin: 18px 0; }
  table { border-collapse: collapse; width: 100%; margin: 10px 0; font-size: 10pt; }
  th { text-align: left; font-weight: 600; border-bottom: 1.5px solid #c8ccd3;
       padding: 6px 8px; font-size: 9pt; letter-spacing: .03em;
       text-transform: uppercase; color: #5b626b; }
  td { border-bottom: 1px solid #e8eaee; padding: 6px 8px; vertical-align: top; }
  td.n, th.n { text-align: right; font-variant-numeric: tabular-nums; }
  .warn { border: 1px solid #c9a227; background: #fdf8e8; padding: 12px 16px;
          margin: 10px 0; }
  .warn b { display: block; margin-bottom: 4px; }
  .muted { color: #5b626b; }
  .small { font-size: 9pt; }
  ul { margin: 8px 0; padding-left: 20px; }
  li { margin-bottom: 7px; }
  .up { color: #0a6b3d; } .down { color: #0a6b3d; } .flat { color: #5b626b; }
  footer { margin-top: 34px; padding-top: 10px; border-top: 1px solid #d4d8de;
           color: #5b626b; font-size: 9pt; }
  @media print { .warn { break-inside: avoid; } table { break-inside: auto; } }
</style></head><body>
""");
        return sb;
    }

    public static void Close(StringBuilder sb, string customerName, DateTime generatedUtc, string what)
    {
        sb.Append($"<footer>Gatevio · {Escape(customerName)} · generated "
                + $"{generatedUtc:yyyy-MM-dd HH:mm} UTC<br>"
                + $"{Escape(what)} It contains no licence plates and no identification of any "
                + "individual, and Gatevio is not an enforcement system.</footer>\n</body></html>");
    }

    public static string Escape(string s) => s
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
}
