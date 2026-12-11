using System.Text;

namespace LuServer.Core;

/// <summary>
/// org.json (AOSP libcore) compatible JSON writer.
///
/// The Android client re-serializes the payload of every signed event with
/// JSONObject.toString() and compares the HMAC over the result. AOSP org.json:
///   - emits compact JSON (no whitespace),
///   - preserves key insertion order (LinkedHashMap),
///   - always escapes '"' '\' and '/' (JSONStringer.escape),
///   - uses short escapes \t \b \n \r \f and \u00xx (lowercase hex) for c &lt;= 0x1F,
///   - passes non-ASCII characters through raw.
/// This writer reproduces those rules exactly. Only strings, longs, ints and
/// booleans are emitted (no doubles) to keep number formatting identical.
/// </summary>
public static class OrgJson
{
    public static string Escape(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        foreach (var c in s)
        {
            switch (c)
            {
                case '"':
                case '\\':
                case '/':
                    sb.Append('\\').Append(c);
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                case '\b':
                    sb.Append("\\b");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\f':
                    sb.Append("\\f");
                    break;
                default:
                    if (c <= 0x1F)
                        sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else
                        sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }
}

/// <summary>Insertion-ordered JSON object builder (org.json canonical output).</summary>
public sealed class Jb
{
    private readonly List<(string Key, string Raw)> _pairs = new();

    public static Jb New() => new();

    public Jb Put(string key, string? value)
    {
        _pairs.Add(value == null ? (key, "null") : (key, "\"" + OrgJson.Escape(value) + "\""));
        return this;
    }

    public Jb Put(string key, long value) { _pairs.Add((key, value.ToString())); return this; }
    public Jb Put(string key, int value) { _pairs.Add((key, value.ToString())); return this; }
    public Jb Put(string key, bool value) { _pairs.Add((key, value ? "true" : "false")); return this; }
    public Jb PutRaw(string key, string rawJson) { _pairs.Add((key, rawJson)); return this; }
    public Jb PutObj(string key, Action<Jb> build) { var o = New(); build(o); return PutRaw(key, o.ToString()); }
    public Jb PutArr(string key, Action<Ja> build) { var a = new Ja(); build(a); return PutRaw(key, a.ToString()); }

    public override string ToString()
    {
        var sb = new StringBuilder(32);
        sb.Append('{');
        for (var i = 0; i < _pairs.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('"').Append(OrgJson.Escape(_pairs[i].Key)).Append("\":").Append(_pairs[i].Raw);
        }
        sb.Append('}');
        return sb.ToString();
    }
}

/// <summary>Insertion-ordered JSON array builder (org.json canonical output).</summary>
public sealed class Ja
{
    private readonly List<string> _items = new();

    public Ja Add(string? value) { _items.Add(value == null ? "null" : "\"" + OrgJson.Escape(value) + "\""); return this; }
    public Ja Add(long value) { _items.Add(value.ToString()); return this; }
    public Ja Add(int value) { _items.Add(value.ToString()); return this; }
    public Ja Add(bool value) { _items.Add(value ? "true" : "false"); return this; }
    public Ja AddRaw(string rawJson) { _items.Add(rawJson); return this; }
    public Ja AddObj(Action<Jb> build) { var o = Jb.New(); build(o); return AddRaw(o.ToString()); }

    public override string ToString() => "[" + string.Join(",", _items) + "]";
}
