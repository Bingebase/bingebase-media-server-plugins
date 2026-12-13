// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Bingebase.MediaServers.Core
{
    /// <summary>
    /// A small JSON reader and writer, so the core needs no package (Jellyfin and Emby load plugins
    /// into their own process, and a pinned JSON package is a known trap there). Objects parse to
    /// <see cref="Dictionary{TKey,TValue}"/> of string to object, arrays to <see cref="List{T}"/> of
    /// object, numbers to long (no fraction or exponent) or double, plus string, bool and null.
    /// </summary>
    public static class Json
    {
        public static string Serialize(object? value)
        {
            var builder = new StringBuilder();
            Write(builder, value);
            return builder.ToString();
        }

        /// <summary>Parses one JSON value. Throws <see cref="FormatException"/> on bad input.</summary>
        public static object? Parse(string text)
        {
            if (text == null)
            {
                throw new FormatException("No JSON text");
            }

            var reader = new Reader(text);
            reader.SkipSpace();
            var value = reader.ReadValue(0);
            reader.SkipSpace();
            if (!reader.AtEnd)
            {
                throw new FormatException("Unexpected text after the JSON value at " + reader.Position);
            }

            return value;
        }

        /// <summary>Parses a JSON object; null when the text is not one (never throws).</summary>
        public static Dictionary<string, object?>? TryParseObject(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            try
            {
                return Parse(text!) as Dictionary<string, object?>;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        private static void Write(StringBuilder b, object? value)
        {
            switch (value)
            {
                case null:
                    b.Append("null");
                    return;
                case string s:
                    WriteString(b, s);
                    return;
                case bool flag:
                    b.Append(flag ? "true" : "false");
                    return;
                case int i:
                    b.Append(i.ToString(CultureInfo.InvariantCulture));
                    return;
                case long l:
                    b.Append(l.ToString(CultureInfo.InvariantCulture));
                    return;
                case double d:
                    if (double.IsNaN(d) || double.IsInfinity(d))
                    {
                        b.Append("null");
                    }
                    else if (Math.Abs(d % 1) < double.Epsilon && Math.Abs(d) < 9e15)
                    {
                        b.Append(((long)d).ToString(CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        b.Append(d.ToString("R", CultureInfo.InvariantCulture));
                    }

                    return;
                case IDictionary<string, object?> map:
                    b.Append('{');
                    var first = true;
                    foreach (var pair in map)
                    {
                        if (!first)
                        {
                            b.Append(',');
                        }

                        first = false;
                        WriteString(b, pair.Key);
                        b.Append(':');
                        Write(b, pair.Value);
                    }

                    b.Append('}');
                    return;
                case IEnumerable list:
                    b.Append('[');
                    var firstItem = true;
                    foreach (var item in list)
                    {
                        if (!firstItem)
                        {
                            b.Append(',');
                        }

                        firstItem = false;
                        Write(b, item);
                    }

                    b.Append(']');
                    return;
                default:
                    throw new ArgumentException("Cannot write " + value.GetType().Name + " as JSON");
            }
        }

        private static void WriteString(StringBuilder b, string s)
        {
            b.Append('"');
            foreach (var c in s)
            {
                switch (c)
                {
                    case '"': b.Append("\\\""); break;
                    case '\\': b.Append("\\\\"); break;
                    case '\n': b.Append("\\n"); break;
                    case '\r': b.Append("\\r"); break;
                    case '\t': b.Append("\\t"); break;
                    case '\b': b.Append("\\b"); break;
                    case '\f': b.Append("\\f"); break;
                    default:
                        if (c < 0x20 || c == (char)0x2028 || c == (char)0x2029)
                        {
                            b.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            b.Append(c);
                        }

                        break;
                }
            }

            b.Append('"');
        }

        private sealed class Reader
        {
            private const int MaxDepth = 64;
            private readonly string _text;
            private int _pos;

            public Reader(string text)
            {
                _text = text;
            }

            public bool AtEnd => _pos >= _text.Length;

            public int Position => _pos;

            public void SkipSpace()
            {
                while (_pos < _text.Length && (_text[_pos] == ' ' || _text[_pos] == '\t' || _text[_pos] == '\n' || _text[_pos] == '\r'))
                {
                    _pos++;
                }
            }

            public object? ReadValue(int depth)
            {
                if (depth > MaxDepth)
                {
                    throw new FormatException("JSON nested too deeply");
                }

                if (AtEnd)
                {
                    throw new FormatException("Unexpected end of JSON");
                }

                var c = _text[_pos];
                switch (c)
                {
                    case '{': return ReadObject(depth);
                    case '[': return ReadArray(depth);
                    case '"': return ReadString();
                    case 't': Expect("true"); return true;
                    case 'f': Expect("false"); return false;
                    case 'n': Expect("null"); return null;
                    default:
                        if (c == '-' || (c >= '0' && c <= '9'))
                        {
                            return ReadNumber();
                        }

                        throw new FormatException("Unexpected character '" + c + "' at " + _pos);
                }
            }

            private void Expect(string word)
            {
                if (string.CompareOrdinal(_text, _pos, word, 0, word.Length) != 0)
                {
                    throw new FormatException("Expected " + word + " at " + _pos);
                }

                _pos += word.Length;
            }

            private Dictionary<string, object?> ReadObject(int depth)
            {
                var result = new Dictionary<string, object?>(StringComparer.Ordinal);
                _pos++;
                SkipSpace();
                if (!AtEnd && _text[_pos] == '}')
                {
                    _pos++;
                    return result;
                }

                while (true)
                {
                    SkipSpace();
                    if (AtEnd || _text[_pos] != '"')
                    {
                        throw new FormatException("Expected a key at " + _pos);
                    }

                    var key = ReadString();
                    SkipSpace();
                    if (AtEnd || _text[_pos] != ':')
                    {
                        throw new FormatException("Expected ':' at " + _pos);
                    }

                    _pos++;
                    SkipSpace();
                    result[key] = ReadValue(depth + 1);
                    SkipSpace();
                    if (AtEnd)
                    {
                        throw new FormatException("Unexpected end of object");
                    }

                    if (_text[_pos] == ',')
                    {
                        _pos++;
                        continue;
                    }

                    if (_text[_pos] == '}')
                    {
                        _pos++;
                        return result;
                    }

                    throw new FormatException("Expected ',' or '}' at " + _pos);
                }
            }

            private List<object?> ReadArray(int depth)
            {
                var result = new List<object?>();
                _pos++;
                SkipSpace();
                if (!AtEnd && _text[_pos] == ']')
                {
                    _pos++;
                    return result;
                }

                while (true)
                {
                    SkipSpace();
                    result.Add(ReadValue(depth + 1));
                    SkipSpace();
                    if (AtEnd)
                    {
                        throw new FormatException("Unexpected end of array");
                    }

                    if (_text[_pos] == ',')
                    {
                        _pos++;
                        continue;
                    }

                    if (_text[_pos] == ']')
                    {
                        _pos++;
                        return result;
                    }

                    throw new FormatException("Expected ',' or ']' at " + _pos);
                }
            }

            private string ReadString()
            {
                _pos++;
                var b = new StringBuilder();
                while (true)
                {
                    if (AtEnd)
                    {
                        throw new FormatException("Unterminated string");
                    }

                    var c = _text[_pos++];
                    if (c == '"')
                    {
                        return b.ToString();
                    }

                    if (c != '\\')
                    {
                        if (c < 0x20)
                        {
                            throw new FormatException("Control character in string");
                        }

                        b.Append(c);
                        continue;
                    }

                    if (AtEnd)
                    {
                        throw new FormatException("Unterminated escape");
                    }

                    var e = _text[_pos++];
                    switch (e)
                    {
                        case '"': b.Append('"'); break;
                        case '\\': b.Append('\\'); break;
                        case '/': b.Append('/'); break;
                        case 'b': b.Append('\b'); break;
                        case 'f': b.Append('\f'); break;
                        case 'n': b.Append('\n'); break;
                        case 'r': b.Append('\r'); break;
                        case 't': b.Append('\t'); break;
                        case 'u':
                            if (_pos + 4 > _text.Length)
                            {
                                throw new FormatException("Short unicode escape");
                            }

                            b.Append((char)int.Parse(_text.Substring(_pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                            _pos += 4;
                            break;
                        default:
                            throw new FormatException("Unknown escape \\" + e);
                    }
                }
            }

            private object ReadNumber()
            {
                var start = _pos;
                if (_text[_pos] == '-')
                {
                    _pos++;
                }

                var isInteger = true;
                while (_pos < _text.Length)
                {
                    var c = _text[_pos];
                    if (c >= '0' && c <= '9')
                    {
                        _pos++;
                    }
                    else if (c == '.' || c == 'e' || c == 'E' || c == '+' || c == '-')
                    {
                        isInteger = false;
                        _pos++;
                    }
                    else
                    {
                        break;
                    }
                }

                var token = _text.Substring(start, _pos - start);
                if (isInteger && long.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole))
                {
                    return whole;
                }

                if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var real))
                {
                    return real;
                }

                throw new FormatException("Bad number '" + token + "'");
            }
        }
    }

    /// <summary>Typed reads from a parsed JSON object that never throw.</summary>
    public static class JsonRead
    {
        public static string? Str(IDictionary<string, object?>? map, string key)
        {
            return map != null && map.TryGetValue(key, out var value) ? value as string : null;
        }

        public static long? Long(IDictionary<string, object?>? map, string key)
        {
            if (map == null || !map.TryGetValue(key, out var value))
            {
                return null;
            }

            switch (value)
            {
                case long l: return l;
                case double d when Math.Abs(d % 1) < double.Epsilon && Math.Abs(d) < 9e15: return (long)d;
                case string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed): return parsed;
                default: return null;
            }
        }

        public static bool? Bool(IDictionary<string, object?>? map, string key)
        {
            return map != null && map.TryGetValue(key, out var value) && value is bool b ? b : (bool?)null;
        }

        public static Dictionary<string, object?>? Obj(IDictionary<string, object?>? map, string key)
        {
            return map != null && map.TryGetValue(key, out var value) ? value as Dictionary<string, object?> : null;
        }

        public static List<object?>? Arr(IDictionary<string, object?>? map, string key)
        {
            return map != null && map.TryGetValue(key, out var value) ? value as List<object?> : null;
        }
    }
}
