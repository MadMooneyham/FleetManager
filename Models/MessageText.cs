using System.Globalization;
using System.Text;

namespace FleetConsole.Models;

/// <summary>
/// Text for msg.exe on a target. The remote end is Windows PowerShell 5.1, which pipes strings
/// to native programs as ASCII: anything else arrives as '?'. Rather than let a pasted curly
/// quote or an accented name turn into question marks on someone's screen, the text is reduced
/// to its plain equivalent here, and the send dialog shows exactly what will be sent.
/// </summary>
public static class MessageText
{
    public const int MaxLength = 1000;

    private static readonly Dictionary<char, string> Typographic = new()
    {
        ['‘'] = "'", ['’'] = "'", ['‚'] = "'", ['‛'] = "'",
        ['“'] = "\"", ['”'] = "\"", ['„'] = "\"", ['‟'] = "\"",
        ['–'] = "-", ['—'] = "-", ['−'] = "-", ['…'] = "...",
        [' '] = " ", ['•'] = "*", ['·'] = "*",
        ['ß'] = "ss", ['æ'] = "ae", ['Æ'] = "AE", ['œ'] = "oe", ['Œ'] = "OE",
        ['ø'] = "o", ['Ø'] = "O", ['ł'] = "l", ['Ł'] = "L",
    };

    public static string ToPlain(string? text)
    {
        var s = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (Typographic.TryGetValue(ch, out var rep)) { sb.Append(rep); continue; }
            if (ch == '\n' || ch == '\t' || (ch >= ' ' && ch < 127)) { sb.Append(ch); continue; }
            // é -> e + combining accent -> e. Whatever has no plain form becomes '?', visibly,
            // in the dialog's preview before anything is sent.
            var basic = ch.ToString().Normalize(NormalizationForm.FormD)
                          .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray();
            sb.Append(basic.Length == 1 && basic[0] < 127 && basic[0] >= ' ' ? basic[0] : '?');
        }
        var plain = sb.ToString().Replace("\n", "\r\n");
        return plain.Length > MaxLength ? plain[..MaxLength] : plain;
    }

    /// <summary>True when ToPlain changed something the operator should look at (not just line endings).</summary>
    public static bool ChangesText(string? text) =>
        ToPlain(text).Replace("\r\n", "\n") != (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();
}
