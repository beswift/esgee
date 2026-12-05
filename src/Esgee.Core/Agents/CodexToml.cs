using System.Text;

namespace Esgee.Agents;

/// <summary>
/// Just enough TOML to own one table in ~/.codex/config.toml without a TOML
/// library and without disturbing a byte outside it. The file is the user's
/// (and Codex's — it writes trust levels and model choices there), so edits
/// are surgical: find every line belonging to [mcp_servers.esgee] and its
/// subtables, replace or remove exactly those, keep everything else as is.
/// </summary>
/// <remarks>
/// Windows paths go out as TOML literal strings ('C:\Users\…'): a basic
/// string would read \U and \b as escapes — what a shell-printf'd config got
/// wrong once. The scanner tracks multi-line strings and brackets, so a "["
/// inside a string or a multi-line array is never mistaken for a table header.
/// </remarks>
internal static class CodexToml
{
    internal sealed record Analysis(
        bool HasEsgee,
        string? Command,
        string[]? Args,
        IReadOnlyList<(int Start, int End)> Ranges, // inclusive line ranges to replace
        string? Unsupported);

    /// <summary>Our table, rendered. Comment inside the table so it leaves with it.</summary>
    public static string Block(AgentTarget target, string newline = "\n") =>
        "[mcp_servers.esgee]" + newline +
        "# esgee's MCP server. With esgee's tray toggle \"Connect my agents\" on, esgee keeps this table current." + newline +
        $"command = {Str(target.Exe)}" + newline +
        $"args = [{string.Join(", ", target.Args.Select(Str))}]" + newline;

    /// <summary>A TOML string for <paramref name="s"/>: literal (no escapes at
    /// all) whenever possible, else a basic string escaped properly.</summary>
    public static string Str(string s)
    {
        if (!s.Contains('\'') && !s.Any(char.IsControl)) return $"'{s}'";
        var sb = new StringBuilder("\"");
        foreach (var c in s)
        {
            sb.Append(c switch
            {
                '\\' => "\\\\",
                '"' => "\\\"",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ when char.IsControl(c) => $"\\u{(int)c:X4}",
                _ => c.ToString(),
            });
        }
        return sb.Append('"').ToString();
    }

    public static string WithEsgee(string text, AgentTarget target)
    {
        var (lines, nl, trailingNewline) = Split(text);
        var doc = Analyze(lines);
        var block = Block(target, nl).TrimEnd('\r', '\n').Split(nl);

        if (doc.Ranges.Count == 0)
        {
            while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1])) lines.RemoveAt(lines.Count - 1);
            if (lines.Count > 0) lines.Add("");
            lines.AddRange(block);
            return Join(lines, nl, trailingNewline: true);
        }

        var at = doc.Ranges[0].Start;
        foreach (var (start, end) in doc.Ranges.Reverse()) lines.RemoveRange(start, end - start + 1);
        lines.InsertRange(at, block);
        return Join(lines, nl, trailingNewline);
    }

    public static string WithoutEsgee(string text)
    {
        var (lines, nl, trailingNewline) = Split(text);
        var doc = Analyze(lines);
        foreach (var (start, end) in doc.Ranges.Reverse())
        {
            lines.RemoveRange(start, end - start + 1);
            // Don't leave a double blank where the table was.
            if (start < lines.Count && start > 0 &&
                string.IsNullOrWhiteSpace(lines[start]) && string.IsNullOrWhiteSpace(lines[start - 1]))
                lines.RemoveAt(start);
        }
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1])) lines.RemoveAt(lines.Count - 1);
        return Join(lines, nl, trailingNewline: lines.Count > 0);
    }

    public static Analysis Analyze(string text) => Analyze(Split(text).Lines);

    private static Analysis Analyze(IReadOnlyList<string> lines)
    {
        var ranges = new List<(int, int)>();
        string? multiline = null;      // open """ or ''' across lines
        var depth = 0;                 // open [ / { of a value across lines
        string[] table = [];           // current table path; [] = root
        int? blockStart = null;
        var lastContent = -1;
        string? command = null;
        string[]? args = null;
        var hasEsgee = false;
        string? unsupported = null;
        StringBuilder? argsValue = null; // an args array still being read

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var inEsgee = blockStart is not null;

            if (multiline is not null)
            {
                var close = line.IndexOf(multiline, StringComparison.Ordinal);
                if (inEsgee) lastContent = i;
                argsValue?.Append('\n').Append(line);
                if (close < 0) continue;
                multiline = null;
                Scan(line[(close + 3)..], ref depth, ref multiline);
                FinishArgs();
                continue;
            }

            var trimmed = line.TrimStart();
            if (depth == 0 && trimmed.StartsWith('['))
            {
                var path = Header(trimmed);
                var isEsgee = path is { Length: >= 2 } && path[0] == "mcp_servers" && path[1] == "esgee";
                if (blockStart is not null && !isEsgee)
                {
                    ranges.Add((blockStart.Value, lastContent));
                    blockStart = null;
                }
                if (isEsgee)
                {
                    hasEsgee = true;
                    blockStart ??= i;
                    lastContent = i;
                }
                table = path ?? ["?"];
                continue;
            }

            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                // Blank lines and comments after the table's last key belong
                // to whatever comes next; inside an open array they're ours.
                if (depth > 0) argsValue?.Append('\n').Append(line);
                continue;
            }

            if (inEsgee) lastContent = i;

            if (depth > 0)
            {
                argsValue?.Append('\n').Append(line);
                Scan(line, ref depth, ref multiline);
                FinishArgs();
                continue;
            }

            var key = KeyPath(trimmed, out var eq);
            if (key is not null && eq >= 0)
            {
                // Shapes that define esgee where a separate [mcp_servers.esgee]
                // table would be a duplicate key — Codex would refuse the whole
                // file. Never write around those; report them instead.
                if ((table.Length == 0 && key.Length >= 1 && key[0] == "mcp_servers" &&
                     (key.Length == 1 || key[1] == "esgee")) ||
                    (table is ["mcp_servers"] && key[0] == "esgee"))
                {
                    hasEsgee = true;
                    unsupported ??= $"config.toml defines esgee as \"{trimmed.Split('=')[0].Trim()} = ...\"; " +
                                    "esgee only edits an [mcp_servers.esgee] table, so it left the file alone";
                }

                var value = trimmed[(eq + 1)..];
                if (table is ["mcp_servers", "esgee"] && key is ["command"]) command = StringValue(value);
                if (table is ["mcp_servers", "esgee"] && key is ["args"]) argsValue = new StringBuilder(value);
                Scan(value, ref depth, ref multiline);
                FinishArgs();
            }
        }

        if (blockStart is not null) ranges.Add((blockStart.Value, lastContent));
        return new(hasEsgee, command, args, ranges, unsupported);

        void FinishArgs()
        {
            if (argsValue is null || depth > 0 || multiline is not null) return;
            args = StringArray(argsValue.ToString());
            argsValue = null;
        }
    }

    /// <summary>Follows strings and brackets through one line's value text.</summary>
    private static void Scan(string s, ref int depth, ref string? multiline)
    {
        for (var j = 0; j < s.Length; j++)
        {
            var c = s[j];
            if (c == '#') return;
            if (c is '"' or '\'')
            {
                if (j + 2 < s.Length && s[j + 1] == c && s[j + 2] == c)
                {
                    var delim = new string(c, 3);
                    var close = s.IndexOf(delim, j + 3, StringComparison.Ordinal);
                    if (close < 0) { multiline = delim; return; }
                    j = close + 2;
                    continue;
                }
                for (j++; j < s.Length && s[j] != c; j++)
                    if (c == '"' && s[j] == '\\') j++;
                continue;
            }
            if (c is '[' or '{') depth++;
            else if (c is ']' or '}') depth = Math.Max(0, depth - 1);
        }
    }

    /// <summary>"[a.b]" / "[[a.b]]" → ["a","b"]; null if it isn't a header.</summary>
    private static string[]? Header(string trimmed)
    {
        var inner = trimmed.StartsWith("[[") ? trimmed[2..] : trimmed[1..];
        var parts = KeyParts(inner, out var end);
        if (parts is null || end >= inner.Length || inner[end] != ']') return null;
        return parts;
    }

    /// <summary>The dotted key at the start of a key/value line, and the index
    /// of its '=' (−1 when the line isn't key = value).</summary>
    private static string[]? KeyPath(string trimmed, out int eq)
    {
        eq = -1;
        var parts = KeyParts(trimmed, out var end);
        if (parts is null || end >= trimmed.Length || trimmed[end] != '=') return null;
        eq = end;
        return parts;
    }

    private static string[]? KeyParts(string s, out int end)
    {
        var parts = new List<string>();
        var i = 0;
        while (true)
        {
            while (i < s.Length && s[i] is ' ' or '\t') i++;
            if (i >= s.Length) { end = i; return null; }
            string part;
            if (s[i] is '"' or '\'')
            {
                var q = s[i];
                var sb = new StringBuilder();
                for (i++; i < s.Length && s[i] != q; i++)
                {
                    if (q == '"' && s[i] == '\\' && i + 1 < s.Length) { sb.Append(s[++i]); continue; }
                    sb.Append(s[i]);
                }
                if (i >= s.Length) { end = i; return null; }
                i++;
                part = sb.ToString();
            }
            else
            {
                var start = i;
                while (i < s.Length && (char.IsAsciiLetterOrDigit(s[i]) || s[i] is '_' or '-')) i++;
                if (i == start) { end = i; return null; }
                part = s[start..i];
            }
            parts.Add(part);
            while (i < s.Length && s[i] is ' ' or '\t') i++;
            if (i < s.Length && s[i] == '.') { i++; continue; }
            end = i;
            return [.. parts];
        }
    }

    /// <summary>A single-line string value ('…' or "…"), or null.</summary>
    private static string? StringValue(string value)
    {
        var s = value.TrimStart();
        var i = 0;
        return ReadString(s, ref i);
    }

    /// <summary>["a", 'b'] (possibly across lines, with comments) → strings; null if not that shape.</summary>
    private static string[]? StringArray(string value)
    {
        var s = value.Trim();
        if (!s.StartsWith('[')) return null;
        var items = new List<string>();
        var i = 1;
        while (true)
        {
            SkipBlank(s, ref i);
            if (i >= s.Length) return null;
            if (s[i] == ']') return [.. items];
            if (ReadString(s, ref i) is not { } item) return null;
            items.Add(item);
            SkipBlank(s, ref i);
            if (i < s.Length && s[i] == ',') i++;
        }
    }

    private static void SkipBlank(string s, ref int i)
    {
        while (i < s.Length)
        {
            if (char.IsWhiteSpace(s[i])) i++;
            else if (s[i] == '#') { while (i < s.Length && s[i] != '\n') i++; }
            else return;
        }
    }

    private static string? ReadString(string s, ref int i)
    {
        if (i >= s.Length || s[i] is not ('"' or '\'')) return null;
        var q = s[i];
        if (i + 2 < s.Length && s[i + 1] == q && s[i + 2] == q) return null; // multi-line: not ours
        var sb = new StringBuilder();
        for (i++; i < s.Length && s[i] != q; i++)
        {
            if (q == '\'' || s[i] != '\\') { sb.Append(s[i]); continue; }
            if (++i >= s.Length) return null;
            switch (s[i])
            {
                case 'n': sb.Append('\n'); break;
                case 't': sb.Append('\t'); break;
                case 'r': sb.Append('\r'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'e': sb.Append('\u001b'); break;
                case 'u' when i + 4 < s.Length:
                    sb.Append((char)Convert.ToInt32(s.Substring(i + 1, 4), 16)); i += 4; break;
                case 'U' when i + 8 < s.Length:
                    sb.Append(char.ConvertFromUtf32(Convert.ToInt32(s.Substring(i + 1, 8), 16))); i += 8; break;
                default: sb.Append(s[i]); break;
            }
        }
        if (i >= s.Length) return null;
        i++;
        return sb.ToString();
    }

    private static (List<string> Lines, string Newline, bool TrailingNewline) Split(string text)
    {
        if (text.Length == 0) return ([], "\n", true);
        var nl = text.Contains("\r\n") ? "\r\n" : "\n";
        var trailing = text.EndsWith('\n');
        var body = !trailing ? text : text.EndsWith(nl) ? text[..^nl.Length] : text[..^1];
        return ([.. body.Split(nl)], nl, trailing);
    }

    private static string Join(List<string> lines, string nl, bool trailingNewline) =>
        string.Join(nl, lines) + (trailingNewline && lines.Count > 0 ? nl : "");
}
