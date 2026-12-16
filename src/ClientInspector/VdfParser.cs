using System.Text;

namespace BdoKoreanPatcher.ClientInspector;

/// <summary>
/// Minimal read-only parser for Valve KeyValues (VDF / ACF) files such as
/// libraryfolders.vdf and appmanifest_*.acf.
/// </summary>
public static class VdfParser
{
    public sealed class VdfObject : Dictionary<string, object>
    {
        public VdfObject() : base(StringComparer.OrdinalIgnoreCase) { }

        public string? GetString(string key) =>
            TryGetValue(key, out var val) ? val as string : null;

        public VdfObject? GetObject(string key) =>
            TryGetValue(key, out var val) ? val as VdfObject : null;
    }

    public static VdfObject Parse(string content)
    {
        var tokens = Tokenize(content);
        int index = 0;
        var root = new VdfObject();

        while (index < tokens.Count)
        {
            if (tokens[index] == "}")
            {
                throw new FormatException("Unexpected '}' at top level of VDF content.");
            }

            string key = tokens[index++];
            if (index >= tokens.Count)
            {
                throw new FormatException($"Unexpected end of VDF after key '{key}'.");
            }

            if (tokens[index] == "{")
            {
                index++; // consume '{'
                root[key] = ParseObject(tokens, ref index);
            }
            else
            {
                root[key] = tokens[index++];
            }
        }

        return root;
    }

    private static VdfObject ParseObject(List<string> tokens, ref int index)
    {
        var obj = new VdfObject();
        while (index < tokens.Count)
        {
            string token = tokens[index++];
            if (token == "}")
            {
                return obj;
            }

            if (token == "{")
            {
                throw new FormatException("Unexpected '{' where a VDF key was expected.");
            }

            if (index >= tokens.Count)
            {
                throw new FormatException($"Unexpected end of VDF after key '{token}'.");
            }

            if (tokens[index] == "{")
            {
                index++; // consume '{'
                obj[token] = ParseObject(tokens, ref index);
            }
            else if (tokens[index] == "}")
            {
                throw new FormatException($"Missing value for VDF key '{token}'.");
            }
            else
            {
                obj[token] = tokens[index++];
            }
        }

        throw new FormatException("Unterminated VDF object (missing '}').");
    }

    private static List<string> Tokenize(string content)
    {
        var tokens = new List<string>();
        int i = 0;
        int len = content.Length;

        while (i < len)
        {
            char c = content[i];

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            // Line comment //
            if (c == '/' && i + 1 < len && content[i + 1] == '/')
            {
                i += 2;
                while (i < len && content[i] != '\n') i++;
                continue;
            }

            if (c == '{' || c == '}')
            {
                tokens.Add(c.ToString());
                i++;
                continue;
            }

            if (c == '"')
            {
                i++; // skip opening quote
                var sb = new StringBuilder();
                bool closed = false;
                while (i < len)
                {
                    if (content[i] == '\\' && i + 1 < len)
                    {
                        char next = content[i + 1];
                        sb.Append(next switch
                        {
                            '\\' => '\\',
                            '"' => '"',
                            'n' => '\n',
                            't' => '\t',
                            _ => next
                        });
                        i += 2;
                    }
                    else if (content[i] == '"')
                    {
                        i++;
                        closed = true;
                        break;
                    }
                    else
                    {
                        sb.Append(content[i++]);
                    }
                }

                if (!closed)
                {
                    throw new FormatException("Unterminated quoted string in VDF content.");
                }

                tokens.Add(sb.ToString());
                continue;
            }

            // Unquoted token
            int start = i;
            while (i < len && !char.IsWhiteSpace(content[i]) && content[i] != '{' && content[i] != '}' && content[i] != '"')
            {
                i++;
            }
            tokens.Add(content[start..i]);
        }

        return tokens;
    }
}
