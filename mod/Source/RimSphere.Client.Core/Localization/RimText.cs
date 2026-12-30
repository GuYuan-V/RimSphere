using System.Text.Json;
using System.Text.RegularExpressions;

namespace RimSphere.Client;

internal static partial class RimText
{
    internal static bool UsesChinese(string? folder)
    {
        var id = folder?.Trim();
        return id is "ChineseSimplified" or "ChineseTraditional" or "Chinese" ||
            id?.StartsWith("ChineseSimplified ", StringComparison.Ordinal) == true ||
            id?.StartsWith("ChineseTraditional ", StringComparison.Ordinal) == true;
    }

    private static readonly Lazy<Catalog> Translations = new(() => new Catalog());

    internal static string Get(string source) =>
        Chinese ? source : Translations.Value.English.GetValueOrDefault(source, source);

    // Use only for system messages. Chat, user names and command identifiers stay verbatim.
    internal static string Received(string message)
    {
        if (string.IsNullOrEmpty(message)) return message;
        var table = Translations.Value;
        var chinese = Chinese;
        if ((chinese ? table.Reverse : table.English).TryGetValue(message, out var text)) return text;
        if (message.Length > 4096) return message;
        foreach (var rule in chinese ? table.FromEnglish : table.FromChinese)
        {
            if (rule.TryConvert(message, out var result)) return result;
        }
        return message;
    }

    // Keep ambiguous English labels out of reverse lookups.
    private sealed class Catalog
    {
        internal readonly Dictionary<string, string> English;
        internal readonly Dictionary<string, string> Reverse = new(StringComparer.Ordinal);
        internal readonly List<Template> FromChinese = [];
        internal readonly List<Template> FromEnglish = [];

        internal Catalog()
        {
            using var file = typeof(RimText).Assembly.GetManifestResourceStream("RimSphere.English.json")!;
            English = JsonSerializer.Deserialize<Dictionary<string, string>>(file)!;
            var duplicates = new HashSet<string>();
            foreach (var (zh, en) in English)
            {
                if (!Reverse.TryAdd(en, zh)) duplicates.Add(en);
                Template.Register(FromChinese, zh, en);
            }
            foreach (var key in duplicates) Reverse.Remove(key);
            foreach (var (en, zh) in Reverse) Template.Register(FromEnglish, en, zh);
            FromChinese.Sort((a, b) => b.LiteralLength.CompareTo(a.LiteralLength));
            FromEnglish.Sort((a, b) => b.LiteralLength.CompareTo(a.LiteralLength));
        }
    }

    // Only fixed-prefix messages with unambiguous field separators can be reversed.
    private sealed record Template(string[] Parts, int[] Fields, string Output)
    {
        private static readonly Regex Slot = new(@"\{(\d+)(?::[^{}]+)?\}", RegexOptions.CultureInvariant);
        internal int LiteralLength { get; } = Parts.Sum(s => s.Length);

        internal static void Register(List<Template> rules, string source, string target)
        {
            int start = source.IndexOf('{');
            if (start < 2) return;
            var parts = new List<string>();
            var fields = new List<int>();
            int pos = 0;
            foreach (Match m in Slot.Matches(source))
            {
                if (m.Index <= pos) return;
                parts.Add(source[pos..m.Index]);
                fields.Add(int.Parse(m.Groups[1].Value));
                pos = m.Index + m.Length;
            }
            if (fields.Count == 0 || fields.Distinct().Count() != fields.Count ||
                fields.Max() >= fields.Count) return;
            parts.Add(source[pos..]);
            rules.Add(new(parts.ToArray(), fields.ToArray(), target));
        }

        internal bool TryConvert(string input, out string result)
        {
            result = input;
            if (!input.StartsWith(Parts[0], StringComparison.Ordinal) ||
                !input.EndsWith(Parts[^1], StringComparison.Ordinal)) return false;
            var values = new string[Fields.Length];
            int pos = Parts[0].Length;
            for (int i = 0; i < Fields.Length; i++)
            {
                int end = i == Fields.Length - 1 ? input.Length - Parts[^1].Length :
                    input.IndexOf(Parts[i + 1], pos, StringComparison.Ordinal);
                if (end < pos) return false;
                values[Fields[i]] = input[pos..end];
                pos = end + Parts[i + 1].Length;
            }
            // Insert captured values once, even if a name contains braces.
            result = Slot.Replace(Output, m => values[int.Parse(m.Groups[1].Value)]);
            return true;
        }
    }
}
