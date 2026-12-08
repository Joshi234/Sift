using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Sift.VisualStudio.Core
{
    /// <summary>
    /// Tiny dependency-free JSON reader and string quoter. Objects become Dictionary, arrays List,
    /// numbers double, plus string / bool / null. It is used instead of Newtonsoft.Json or
    /// System.Text.Json so the extension ships no JSON assembly and cannot hit assembly binding
    /// conflicts inside the VS process. The engine protocol only needs a handful of shapes.
    /// </summary>
    internal static class MiniJson
    {
        public static object Parse(string json)
        {
            int i = 0;
            SkipWs(json, ref i);
            object v = ReadValue(json, ref i, 0);
            SkipWs(json, ref i);
            if (i != json.Length) throw new FormatException("Trailing characters in JSON");
            return v;
        }

        private const int MaxDepth = 64;

        private static void SkipWs(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        }

        private static object ReadValue(string s, ref int i, int depth)
        {
            if (i >= s.Length) throw new FormatException("Unexpected end of JSON");
            if (depth > MaxDepth) throw new FormatException("JSON nested too deeply");
            char c = s[i];
            switch (c)
            {
                case '{': return ReadObject(s, ref i, depth);
                case '[': return ReadArray(s, ref i, depth);
                case '"': return ReadString(s, ref i);
                case 't': Expect(s, ref i, "true"); return true;
                case 'f': Expect(s, ref i, "false"); return false;
                case 'n': Expect(s, ref i, "null"); return null;
                default: return ReadNumber(s, ref i);
            }
        }

        private static void Expect(string s, ref int i, string word)
        {
            if (string.CompareOrdinal(s, i, word, 0, word.Length) != 0)
                throw new FormatException("Invalid JSON literal");
            i += word.Length;
        }

        private static Dictionary<string, object> ReadObject(string s, ref int i, int depth)
        {
            var d = new Dictionary<string, object>();
            i++; // {
            SkipWs(s, ref i);
            if (i < s.Length && s[i] == '}') { i++; return d; }
            while (true)
            {
                SkipWs(s, ref i);
                if (i >= s.Length || s[i] != '"') throw new FormatException("Expected string key");
                string key = ReadString(s, ref i);
                SkipWs(s, ref i);
                if (i >= s.Length || s[i] != ':') throw new FormatException("Expected ':'");
                i++;
                SkipWs(s, ref i);
                d[key] = ReadValue(s, ref i, depth + 1);
                SkipWs(s, ref i);
                if (i >= s.Length) throw new FormatException("Unterminated object");
                if (s[i] == ',') { i++; continue; }
                if (s[i] == '}') { i++; return d; }
                throw new FormatException("Expected ',' or '}'");
            }
        }

        private static List<object> ReadArray(string s, ref int i, int depth)
        {
            var l = new List<object>();
            i++; // [
            SkipWs(s, ref i);
            if (i < s.Length && s[i] == ']') { i++; return l; }
            while (true)
            {
                SkipWs(s, ref i);
                l.Add(ReadValue(s, ref i, depth + 1));
                SkipWs(s, ref i);
                if (i >= s.Length) throw new FormatException("Unterminated array");
                if (s[i] == ',') { i++; continue; }
                if (s[i] == ']') { i++; return l; }
                throw new FormatException("Expected ',' or ']'");
            }
        }

        private static string ReadString(string s, ref int i)
        {
            i++; // opening quote
            // Fast path: no escapes before the closing quote.
            int start = i;
            while (i < s.Length && s[i] != '"' && s[i] != '\\') i++;
            if (i >= s.Length) throw new FormatException("Unterminated string");
            if (s[i] == '"')
            {
                string plain = s.Substring(start, i - start);
                i++;
                return plain;
            }

            var sb = new StringBuilder();
            sb.Append(s, start, i - start);
            while (true)
            {
                if (i >= s.Length) throw new FormatException("Unterminated string");
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                if (i >= s.Length) throw new FormatException("Bad escape");
                char e = s[i++];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (i + 4 > s.Length) throw new FormatException("Bad \\u escape");
                        sb.Append((char)int.Parse(s.Substring(i, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                        i += 4;
                        break;
                    default: throw new FormatException("Bad escape");
                }
            }
        }

        private static double ReadNumber(string s, ref int i)
        {
            int start = i;
            while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
            if (start == i) throw new FormatException("Unexpected character '" + s[i] + "'");
            return double.Parse(s.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        // ---- writer ----

        /// <summary>Appends <paramref name="value"/> as a JSON string literal (with quotes).</summary>
        public static void AppendQuoted(StringBuilder sb, string value)
        {
            sb.Append('"');
            for (int k = 0; k < value.Length; k++)
            {
                char c = value[k];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        // ---- typed accessors ----
        public static string Str(Dictionary<string, object> d, string key, string def = "")
        {
            object v;
            return d.TryGetValue(key, out v) && v is string ? (string)v : def;
        }

        public static long Long(Dictionary<string, object> d, string key, long def = 0)
        {
            object v;
            return d.TryGetValue(key, out v) && v is double ? (long)(double)v : def;
        }

        public static int Int(Dictionary<string, object> d, string key, int def = 0)
        {
            return (int)Long(d, key, def);
        }

        public static double Dbl(Dictionary<string, object> d, string key, double def = 0)
        {
            object v;
            return d.TryGetValue(key, out v) && v is double ? (double)v : def;
        }

        public static bool Bool(Dictionary<string, object> d, string key, bool def = false)
        {
            object v;
            return d.TryGetValue(key, out v) && v is bool ? (bool)v : def;
        }

        public static List<object> List(Dictionary<string, object> d, string key)
        {
            object v;
            return d.TryGetValue(key, out v) ? v as List<object> : null;
        }
    }
}
