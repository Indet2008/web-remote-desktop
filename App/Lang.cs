using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Remote;

internal static partial class Lang
{
    private sealed record Rule(int Count, Regex Test, string To, int[] Order);

    [DllImport("kernel32.dll")]
    private static extern ushort GetUserDefaultUILanguage();

    [GeneratedRegex("[가-힣]")]
    private static partial Regex Korean();

    [GeneratedRegex(@"\{(\d)\}")]
    private static partial Regex Slot();

    [GeneratedRegex(@"^(\s*(?:\[\d[\d:\- ]*\]\s*)?)(.*?)(\s*)$", RegexOptions.Singleline)]
    private static partial Regex Frame();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(">([^<]*[가-힣][^<]*)<")]
    private static partial Regex HtmlText();

    private static readonly Lazy<(Dictionary<string, string> Exact, Rule[] Rules, KeyValuePair<string, string>[] Phrases)> Table = new(Load);

    public static bool English { get; private set; }

    public static void Use(string language)
    {
        language = (language ?? "").Trim().ToLowerInvariant();
        if (language is "ko" or "en")
            English = language == "en";
        else
            try { English = (GetUserDefaultUILanguage() & 0x3FF) != 0x12; }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { English = false; }
    }

    public static string Json()
    {
        using Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("web/lang-en.json");
        using StreamReader r = new(s);
        return r.ReadToEnd();
    }

    private static (Dictionary<string, string>, Rule[], KeyValuePair<string, string>[]) Load()
    {
        Dictionary<string, string> exact = new();
        List<Rule> rules = new();
        foreach ((string from, string to) in JsonSerializer.Deserialize<Dictionary<string, string>>(Json()))
        {
            int count = Korean().Count(from);
            if (!Slot().IsMatch(from))
            {
                exact[from] = to;
                if (from[^1] is ':' or '-' or '(')
                    rules.Add(new(count, new Regex("^" + Regex.Escape(from) + @"\s*(.+)$"), to + (to[^1] == '(' ? "{0}" : " {0}"), [0]));
                continue;
            }
            string any = count > 3 ? "(.+?)" : "([^가-힣]+?)";
            string[] parts = Slot().Split(from);
            string body = string.Concat(parts.Select((p, i) => i % 2 == 1 ? any : Regex.Escape(p)));
            rules.Add(new(count, new Regex("^" + body + "$"), to, parts.Where((_, i) => i % 2 == 1).Select(int.Parse).ToArray()));
        }
        return (exact, rules.OrderByDescending(r => r.Count).ToArray(), exact.Where(kv => Korean().Count(kv.Key) > 1).OrderByDescending(kv => kv.Key.Length).ToArray());
    }

    public static string T(string text) => English ? Translate(text) : text;

    public static string Html(string html) => English ? HtmlText().Replace(html, m => ">" + Translate(m.Groups[1].Value) + "<") : html;

    public static string For(HttpContext ctx, string text) =>
        ctx.Request.Headers.AcceptLanguage.ToString().TrimStart().StartsWith("ko", StringComparison.OrdinalIgnoreCase) ? text : Translate(text);

    public static string Translate(string text)
    {
        if (string.IsNullOrEmpty(text) || !Korean().IsMatch(text))
            return text;
        Match m = Frame().Match(text);
        string head = m.Groups[1].Value, body = m.Groups[2].Value, tail = m.Groups[3].Value;
        if (Whole(Spaces().Replace(body, " ").Trim()) is string done)
            return head + done + tail;
        foreach (string cut in new[] { "\n", " · ", ". ", ", " })
        {
            string[] parts = body.Split(cut);
            if (parts.Length > 1)
                return head + string.Join(cut == ". " ? " " : cut, parts.Select((p, i) => Translate(cut == ". " && i < parts.Length - 1 ? p + "." : p))) + tail;
        }
        foreach ((string from, string to) in Table.Value.Phrases)
            body = body.Replace(from, to);
        return head + body + tail;
    }

    private static string Whole(string text)
    {
        if (Table.Value.Exact.TryGetValue(text, out string to))
            return to;
        foreach (Rule rule in Table.Value.Rules)
            if (rule.Test.Match(text) is { Success: true } m)
                return Slot().Replace(rule.To, s => Array.IndexOf(rule.Order, int.Parse(s.Groups[1].Value)) is >= 0 and int i ? Translate(m.Groups[i + 1].Value) : "");
        return null;
    }

    public static void Attach() => Console.SetOut(new Translated(Console.Out));

    private sealed class Translated(TextWriter inner) : TextWriter
    {
        public override Encoding Encoding => inner.Encoding;

        public override void Write(char value) => inner.Write(value);

        public override void Write(string value) => inner.Write(T(value));

        public override void WriteLine() => inner.WriteLine();

        public override void WriteLine(string value) => inner.WriteLine(T(value));

        public override void Flush() => inner.Flush();
    }
}
