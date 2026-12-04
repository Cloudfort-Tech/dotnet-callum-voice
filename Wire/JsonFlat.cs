using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Callum.Voice.Wire
{
    /// <summary>
    /// Flat-object JSON reader for the relay's control messages.
    ///
    /// The v2 layer deliberately avoids System.Text.Json: Unity's .NET Standard
    /// profile does not ship it, and the messages the relay sends are single-level
    /// objects, so a small reader keeps the same source files valid on MAUI,
    /// Unity (Mono and IL2CPP), and netstandard consumers.
    /// </summary>
    public sealed class JsonFlat
    {
        readonly Dictionary<string, object?>? _values;

        JsonFlat(Dictionary<string, object?> values) { _values = values; }
        JsonFlat() { }

        /// <summary>False when the text is not a JSON object; every getter then returns its fallback.</summary>
        public bool IsValid => _values is not null;

        public static JsonFlat Parse(string? json)
        {
            if (json is null) return Invalid;
            int pos = 0;
            var obj = TryReadObject(json, ref pos);
            return obj ?? Invalid;
        }

        static readonly JsonFlat Invalid = new JsonFlat();

        // ── Accessors ─────────────────────────────────────────────

        public string? GetString(string key, string? fallback = null)
        {
            object? v;
            if (_values is null || !_values.TryGetValue(key, out v)) return fallback;
            var s = v as string;
            return s ?? fallback;
        }

        public double GetNumber(string key, double fallback = 0)
        {
            object? v;
            if (_values is null || !_values.TryGetValue(key, out v)) return fallback;
            if (v is double) return (double)v;
            if (v is long) return (long)v;
            return fallback;
        }

        public int GetInt(string key, int fallback = 0)
        {
            object? v;
            if (_values is null || !_values.TryGetValue(key, out v)) return fallback;
            if (v is long) return (int)(long)v;
            if (v is double) return (int)Math.Round((double)v);
            return fallback;
        }

        public long GetLong(string key, long fallback = 0)
        {
            object? v;
            if (_values is null || !_values.TryGetValue(key, out v)) return fallback;
            if (v is long) return (long)v;
            if (v is double) return (long)Math.Round((double)v);
            return fallback;
        }

        public float GetFloat(string key, float fallback = 0)
            => (float)GetNumber(key, fallback);

        public bool GetBool(string key, bool fallback = false)
        {
            object? v;
            if (_values is null || !_values.TryGetValue(key, out v)) return fallback;
            if (v is bool) return (bool)v;
            if (v is long) return (long)v != 0;
            return fallback;
        }

        public string[] GetStringArray(string key)
        {
            object? v;
            if (_values is null || !_values.TryGetValue(key, out v)) return Array.Empty<string>();
            var list = v as List<object>;
            if (list is null) return Array.Empty<string>();

            var outList = new List<string>(list.Count);
            for (int i = 0; i < list.Count; i++)
            {
                var s = list[i] as string;
                if (s != null) outList.Add(s);
            }
            return outList.ToArray();
        }

        public bool Has(string key) => _values != null && _values.ContainsKey(key);

        // ── Writer helpers (so callers never hand-escape) ────────

        public static string Quote(string? value)
        {
            if (string.IsNullOrEmpty(value)) return "\"\"";
            var sb = new StringBuilder(value.Length + 2);
            sb.Append('"');
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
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
            return sb.ToString();
        }

        public static string Number(double value)
            => value.ToString("0.####", CultureInfo.InvariantCulture);

        // ── Parser ────────────────────────────────────────────────

        static JsonFlat? TryReadObject(string s, ref int i)
        {
            SkipWhitespace(s, ref i);
            if (s is null || i >= s.Length || s[i] != '{') return null;
            i++;

            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            SkipWhitespace(s, ref i);
            if (i < s.Length && s[i] == '}') { i++; return new JsonFlat(map); }

            while (i < s.Length)
            {
                SkipWhitespace(s, ref i);
                if (i >= s.Length || s[i] != '"') return null;

                string? key;
                if (!TryReadString(s, ref i, out key) || key is null) return null;

                SkipWhitespace(s, ref i);
                if (i >= s.Length || s[i] != ':') return null;
                i++;

                object? value;
                if (!TryReadValue(s, ref i, out value)) return null;
                map[key] = value;

                SkipWhitespace(s, ref i);
                if (i >= s.Length) return null;
                if (s[i] == ',') { i++; continue; }
                if (s[i] == '}') { i++; return new JsonFlat(map); }
                return null;
            }
            return null;
        }

        static bool TryReadValue(string s, ref int i, out object? value)
        {
            value = null;
            SkipWhitespace(s, ref i);
            if (i >= s.Length) return false;

            switch (s[i])
            {
                case '"':
                    string? str;
                    if (!TryReadString(s, ref i, out str)) return false;
                    value = str;
                    return true;

                case '{':
                    // Nested objects are structural but not needed by callers: parse
                    // them so the outer offsets stay correct, then discard.
                    return TryReadObject(s, ref i) != null;

                case '[':
                    i++;
                    var items = new List<object>();
                    SkipWhitespace(s, ref i);
                    if (i < s.Length && s[i] == ']') { i++; value = items; return true; }
                    while (i < s.Length)
                    {
                        object? item;
                        if (!TryReadValue(s, ref i, out item)) return false;
                        if (item != null) items.Add(item);
                        SkipWhitespace(s, ref i);
                        if (i >= s.Length) return false;
                        if (s[i] == ',') { i++; continue; }
                        if (s[i] == ']') { i++; value = items; return true; }
                        return false;
                    }
                    return false;

                case 't':
                    if (!Consume(s, ref i, "true")) return false;
                    value = true;
                    return true;

                case 'f':
                    if (!Consume(s, ref i, "false")) return false;
                    value = false;
                    return true;

                case 'n':
                    if (!Consume(s, ref i, "null")) return false;
                    value = null;
                    return true;

                default:
                    return TryReadNumber(s, ref i, out value);
            }
        }

        static bool TryReadNumber(string s, ref int i, out object? value)
        {
            value = null;
            int start = i;
            bool isFloat = false;

            if (i < s.Length && (s[i] == '-' || s[i] == '+')) i++;
            while (i < s.Length)
            {
                char c = s[i];
                if (c >= '0' && c <= '9') { i++; continue; }
                if (c == '.' || c == 'e' || c == 'E' || c == '-' || c == '+') { isFloat |= c == '.' || c == 'e' || c == 'E'; i++; continue; }
                break;
            }
            if (i == start) return false;

            string text = s.Substring(start, i - start);
            long l;
            if (!isFloat && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out l))
            {
                value = l;
                return true;
            }

            double d;
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out d))
            {
                value = d;
                return true;
            }
            return false;
        }

        static bool TryReadString(string s, ref int i, out string? value)
        {
            value = null;
            if (i >= s.Length || s[i] != '"') return false;
            i++;

            var sb = new StringBuilder();
            while (i < s.Length)
            {
                char c = s[i++];
                if (c == '"') { value = sb.ToString(); return true; }
                if (c != '\\') { sb.Append(c); continue; }
                if (i >= s.Length) return false;

                char esc = s[i++];
                switch (esc)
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
                        if (i + 4 > s.Length) return false;
                        int code;
                        if (!int.TryParse(s.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code)) return false;
                        sb.Append((char)code);
                        i += 4;
                        break;
                    default:
                        return false;
                }
            }
            return false;
        }

        static bool Consume(string s, ref int i, string literal)
        {
            if (i + literal.Length > s.Length) return false;
            for (int n = 0; n < literal.Length; n++)
                if (s[i + n] != literal[n]) return false;
            i += literal.Length;
            return true;
        }

        static void SkipWhitespace(string s, ref int i)
        {
            while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\n' || s[i] == '\r')) i++;
        }
    }
}
