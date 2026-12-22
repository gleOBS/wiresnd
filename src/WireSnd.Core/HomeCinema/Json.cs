using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace WireSnd.Core.HomeCinema
{
    public enum JsonType { Null, Bool, Number, String, Array, Object }

    /// <summary>A JSON value: null, bool, number (double), string, array or object with insertion-ordered keys.</summary>
    public sealed class JsonValue
    {
        public static readonly JsonValue Null = new JsonValue(JsonType.Null);

        public JsonType Type { get; }
        readonly bool boolValue;
        readonly double numberValue;
        readonly string stringValue;
        readonly List<JsonValue> items;
        readonly List<KeyValuePair<string, JsonValue>> props;
        readonly Dictionary<string, int> index;

        JsonValue(JsonType t)
        {
            Type = t;
            if (t == JsonType.Array) items = new List<JsonValue>();
            if (t == JsonType.Object) { props = new List<KeyValuePair<string, JsonValue>>(); index = new Dictionary<string, int>(StringComparer.Ordinal); }
        }

        JsonValue(bool b) : this(JsonType.Bool) { boolValue = b; }
        JsonValue(double n) : this(JsonType.Number) { numberValue = n; }
        JsonValue(string s) : this(JsonType.String) { stringValue = s; }

        public static JsonValue From(bool b) => new JsonValue(b);
        public static JsonValue From(double n) => new JsonValue(n);
        public static JsonValue From(string s) => s == null ? Null : new JsonValue(s);
        public static JsonValue NewArray() => new JsonValue(JsonType.Array);
        public static JsonValue NewObject() => new JsonValue(JsonType.Object);

        public bool AsBool => Type == JsonType.Bool ? boolValue : throw new InvalidOperationException("not a bool");
        public double AsNumber => Type == JsonType.Number ? numberValue : throw new InvalidOperationException("not a number");
        public string AsString => Type == JsonType.String ? stringValue : throw new InvalidOperationException("not a string");

        /// <summary>Array items (empty for non-arrays).</summary>
        public IReadOnlyList<JsonValue> Items => (IReadOnlyList<JsonValue>)items ?? Array.Empty<JsonValue>();
        /// <summary>Object members in insertion order (empty for non-objects).</summary>
        public IReadOnlyList<KeyValuePair<string, JsonValue>> Properties => (IReadOnlyList<KeyValuePair<string, JsonValue>>)props ?? Array.Empty<KeyValuePair<string, JsonValue>>();
        public int Count => items?.Count ?? props?.Count ?? 0;

        public JsonValue this[int i] => items != null ? items[i] : throw new InvalidOperationException("not an array");

        /// <summary>Member of an object, or null (C# null) when absent or when this is not an object.</summary>
        public JsonValue this[string key] => index != null && index.TryGetValue(key, out var i) ? props[i].Value : null;

        public JsonValue Add(JsonValue v)
        {
            if (items == null) throw new InvalidOperationException("not an array");
            items.Add(v ?? Null);
            return this;
        }

        /// <summary>Sets a member; an existing key keeps its position.</summary>
        public JsonValue Set(string key, JsonValue v)
        {
            if (props == null) throw new InvalidOperationException("not an object");
            if (key == null) throw new ArgumentNullException(nameof(key));
            var kv = new KeyValuePair<string, JsonValue>(key, v ?? Null);
            if (index.TryGetValue(key, out var i)) props[i] = kv;
            else { index[key] = props.Count; props.Add(kv); }
            return this;
        }

        public override string ToString() => Json.Write(this, false);
    }

    /// <summary>Minimal strict JSON (RFC 8259) reader and writer, culture-invariant.</summary>
    public static class Json
    {
        const int MaxDepth = 256;

        public static JsonValue Parse(string text)
        {
            if (text == null) throw new ArgumentNullException(nameof(text));
            var p = new Parser(text);
            p.SkipWs();
            var v = p.Value(0);
            p.SkipWs();
            if (p.Pos < text.Length) throw p.Error("unexpected text after the value");
            return v;
        }

        public static string Write(JsonValue value, bool indent = true)
        {
            var sb = new StringBuilder();
            WriteValue(sb, value ?? JsonValue.Null, indent, 0);
            return sb.ToString();
        }

        static void WriteValue(StringBuilder sb, JsonValue v, bool indent, int depth)
        {
            switch (v.Type)
            {
                case JsonType.Null: sb.Append("null"); break;
                case JsonType.Bool: sb.Append(v.AsBool ? "true" : "false"); break;
                case JsonType.Number:
                    double n = v.AsNumber;
                    if (double.IsNaN(n) || double.IsInfinity(n)) throw new ArgumentException("JSON cannot hold NaN or Infinity");
                    sb.Append(n.ToString("R", CultureInfo.InvariantCulture));
                    break;
                case JsonType.String: WriteString(sb, v.AsString); break;
                case JsonType.Array:
                    if (v.Count == 0) { sb.Append("[]"); break; }
                    sb.Append('[');
                    for (int i = 0; i < v.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        NewLine(sb, indent, depth + 1);
                        WriteValue(sb, v[i], indent, depth + 1);
                    }
                    NewLine(sb, indent, depth);
                    sb.Append(']');
                    break;
                case JsonType.Object:
                    if (v.Count == 0) { sb.Append("{}"); break; }
                    sb.Append('{');
                    bool first = true;
                    foreach (var kv in v.Properties)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        NewLine(sb, indent, depth + 1);
                        WriteString(sb, kv.Key);
                        sb.Append(indent ? ": " : ":");
                        WriteValue(sb, kv.Value, indent, depth + 1);
                    }
                    NewLine(sb, indent, depth);
                    sb.Append('}');
                    break;
            }
        }

        static void NewLine(StringBuilder sb, bool indent, int depth)
        {
            if (!indent) return;
            sb.Append('\n').Append(' ', depth * 2);
        }

        static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        sealed class Parser
        {
            readonly string s;
            public int Pos;

            public Parser(string text) { s = text; }

            public FormatException Error(string msg) => new FormatException("JSON: " + msg + " at position " + Pos.ToString(CultureInfo.InvariantCulture));

            public void SkipWs()
            {
                while (Pos < s.Length && (s[Pos] == ' ' || s[Pos] == '\t' || s[Pos] == '\n' || s[Pos] == '\r')) Pos++;
            }

            void Expect(char c)
            {
                if (Pos >= s.Length || s[Pos] != c) throw Error("expected '" + c + "'");
                Pos++;
            }

            public JsonValue Value(int depth)
            {
                if (depth > MaxDepth) throw Error("nesting is too deep");
                if (Pos >= s.Length) throw Error("unexpected end of input");
                char c = s[Pos];
                switch (c)
                {
                    case '{': return Object(depth);
                    case '[': return Array(depth);
                    case '"': return JsonValue.From(String());
                    case 't': Literal("true"); return JsonValue.From(true);
                    case 'f': Literal("false"); return JsonValue.From(false);
                    case 'n': Literal("null"); return JsonValue.Null;
                    default:
                        if (c == '-' || (c >= '0' && c <= '9')) return JsonValue.From(Number());
                        throw Error("unexpected character '" + c + "'");
                }
            }

            void Literal(string word)
            {
                if (string.CompareOrdinal(s, Pos, word, 0, word.Length) != 0) throw Error("invalid literal");
                Pos += word.Length;
            }

            JsonValue Object(int depth)
            {
                var o = JsonValue.NewObject();
                Pos++;
                SkipWs();
                if (Pos < s.Length && s[Pos] == '}') { Pos++; return o; }
                while (true)
                {
                    SkipWs();
                    if (Pos >= s.Length || s[Pos] != '"') throw Error("expected a member name");
                    string key = String();
                    SkipWs();
                    Expect(':');
                    SkipWs();
                    o.Set(key, Value(depth + 1));
                    SkipWs();
                    if (Pos < s.Length && s[Pos] == ',') { Pos++; continue; }
                    Expect('}');
                    return o;
                }
            }

            JsonValue Array(int depth)
            {
                var a = JsonValue.NewArray();
                Pos++;
                SkipWs();
                if (Pos < s.Length && s[Pos] == ']') { Pos++; return a; }
                while (true)
                {
                    SkipWs();
                    a.Add(Value(depth + 1));
                    SkipWs();
                    if (Pos < s.Length && s[Pos] == ',') { Pos++; continue; }
                    Expect(']');
                    return a;
                }
            }

            string String()
            {
                Pos++;   // opening quote
                var sb = new StringBuilder();
                while (true)
                {
                    if (Pos >= s.Length) throw Error("unterminated string");
                    char c = s[Pos];
                    if (c == '"') { Pos++; return sb.ToString(); }
                    if (c < 0x20) throw Error("control character in string");
                    if (c != '\\') { sb.Append(c); Pos++; continue; }
                    if (++Pos >= s.Length) throw Error("unterminated escape");
                    char e = s[Pos++];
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
                            if (Pos + 4 > s.Length || !int.TryParse(s.Substring(Pos, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int code))
                                throw Error("invalid \\u escape");
                            sb.Append((char)code);
                            Pos += 4;
                            break;
                        default: Pos--; throw Error("invalid escape '\\" + e + "'");
                    }
                }
            }

            double Number()
            {
                int start = Pos;
                if (s[Pos] == '-') Pos++;
                if (Pos < s.Length && s[Pos] == '0') Pos++;
                else if (!Digits()) throw Error("invalid number");
                if (Pos < s.Length && s[Pos] == '.') { Pos++; if (!Digits()) throw Error("invalid number"); }
                if (Pos < s.Length && (s[Pos] == 'e' || s[Pos] == 'E'))
                {
                    Pos++;
                    if (Pos < s.Length && (s[Pos] == '+' || s[Pos] == '-')) Pos++;
                    if (!Digits()) throw Error("invalid number");
                }
                double d;
                try { d = double.Parse(s.Substring(start, Pos - start), NumberStyles.Float, CultureInfo.InvariantCulture); }
                catch (OverflowException) { d = double.PositiveInfinity; }   // older runtimes throw instead of returning ∞
                if (double.IsInfinity(d)) { Pos = start; throw Error("number out of range"); }
                return d;
            }

            bool Digits()
            {
                int p = Pos;
                while (Pos < s.Length && s[Pos] >= '0' && s[Pos] <= '9') Pos++;
                return Pos > p;
            }
        }
    }
}
