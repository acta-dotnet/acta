namespace Acta;

/// <summary>
/// Splits a multi-statement PostgreSQL inline SQL batch into individual top-level statements at unquoted semicolons,
/// so YugabyteDB can run each statement separately inside an explicit transaction block with full query-layer retries.
/// </summary>
internal static class SqlStatementSplitter
{
    public static IReadOnlyList<string> Split(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        var statements = new List<string>();
        var start = 0;
        var hasCode = false;
        var i = 0;
        var length = sql.Length;

        while (i < length)
        {
            var c = sql[i];

            // Single-line comment: -- ... \r or \n
            if (c == '-' && i + 1 < length && sql[i + 1] == '-')
            {
                i += 2;
                while (i < length && sql[i] is not ('\n' or '\r'))
                {
                    i++;
                }

                continue;
            }

            // Nested block comment: /* ... */
            if (c == '/' && i + 1 < length && sql[i + 1] == '*')
            {
                var depth = 1;
                i += 2;
                while (i < length && depth > 0)
                {
                    if (sql[i] == '/' && i + 1 < length && sql[i + 1] == '*')
                    {
                        depth++;
                        i += 2;
                    }
                    else if (sql[i] == '*' && i + 1 < length && sql[i + 1] == '/')
                    {
                        depth--;
                        i += 2;
                    }
                    else
                    {
                        i++;
                    }
                }

                continue;
            }

            // Single-quoted string literal ('...' or E'...').
            if (c == '\'')
            {
                hasCode = true;
                var escaped = i > 0 && sql[i - 1] is 'E' or 'e' && (i == 1 || !IsIdentifierChar(sql[i - 2]));
                i++;
                while (i < length)
                {
                    if (escaped && sql[i] == '\\' && i + 1 < length)
                    {
                        i += 2;
                        continue;
                    }

                    if (sql[i] == '\'')
                    {
                        i++;
                        if (i < length && sql[i] == '\'')
                        {
                            i++;
                            continue;
                        }

                        break;
                    }

                    i++;
                }

                continue;
            }

            // Double-quoted identifier ("...").
            if (c == '"')
            {
                hasCode = true;
                i++;
                while (i < length)
                {
                    if (sql[i] == '"')
                    {
                        i++;
                        if (i < length && sql[i] == '"')
                        {
                            i++;
                            continue;
                        }

                        break;
                    }

                    i++;
                }

                continue;
            }

            // Dollar-quoted string ($$...$$ or $tag$...$tag$); a $ inside an unquoted identifier is not a quote.
            if (c == '$' && (i == 0 || !IsIdentifierChar(sql[i - 1])) && TryMatchDollarTag(sql, i, out var tagEnd))
            {
                hasCode = true;
                var tag = sql.AsSpan(i, tagEnd - i + 1);
                i = tagEnd + 1;
                var closeOffset = sql.AsSpan(i).IndexOf(tag, StringComparison.Ordinal);
                i = closeOffset >= 0 ? i + closeOffset + tag.Length : length;
                continue;
            }

            if (c == ';')
            {
                if (hasCode)
                {
                    statements.Add(sql[start..i].Trim());
                }

                start = i + 1;
                hasCode = false;
                i++;
                continue;
            }

            if (!char.IsWhiteSpace(c))
            {
                hasCode = true;
            }

            i++;
        }

        if (hasCode)
        {
            statements.Add(sql[start..].Trim());
        }

        return statements;
    }

    private static bool TryMatchDollarTag(string sql, int start, out int tagEnd)
    {
        var i = start + 1;
        if (i < sql.Length && sql[i] == '$')
        {
            tagEnd = i;
            return true;
        }

        if (i >= sql.Length || !IsTagStart(sql[i]))
        {
            tagEnd = -1;
            return false;
        }

        i++;
        while (i < sql.Length && IsTagContinue(sql[i]))
        {
            i++;
        }

        if (i < sql.Length && sql[i] == '$')
        {
            tagEnd = i;
            return true;
        }

        tagEnd = -1;
        return false;
    }

    private static bool IsTagStart(char c) => (c is >= 'a' and <= 'z') || (c is >= 'A' and <= 'Z') || c == '_';

    private static bool IsTagContinue(char c) => IsTagStart(c) || (c is >= '0' and <= '9');

    private static bool IsIdentifierChar(char c) => IsTagContinue(c) || c == '$';
}
