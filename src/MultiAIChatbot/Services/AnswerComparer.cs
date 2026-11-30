using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MultiAIChatbot.Services;

/// <summary>One thing the AIs recommended (a product, place, tool…), with which AIs mentioned it.</summary>
public sealed class AgreedItem
{
    public required string Name { get; init; }
    /// <summary>Site key → the line where that AI mentioned it, in the AIs' order.</summary>
    public required IReadOnlyList<(string Site, string Line)> Mentions { get; init; }

    public int Count => Mentions.Count;
    public bool Has(string site) => Mentions.Any(m => m.Site == site);
}

/// <summary>
/// Finds what the AIs agree on: picks the named items out of each answer (list items, bold names,
/// numbered headings, the table column that holds the items), matches the same item across answers
/// even when it's worded differently (brand words count most, model numbers decide, small
/// spelling differences are forgiven), and sorts by how many AIs mentioned it.
/// Works on this PC with the saved answers; nothing is sent anywhere.
/// </summary>
public static class AnswerComparer
{
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
        { "the", "a", "an", "by", "for", "and", "with", "of", "to", "in", "on", "or" };

    // Labels that aren't items in their own right ("**Tip:** …", "- Pros: …").
    private static readonly HashSet<string> Generic = new(StringComparer.OrdinalIgnoreCase)
    {
        "pros", "cons", "why", "note", "notes", "price", "summary", "bottom line", "best for", "tip", "tips",
        "verdict", "overview", "key features", "features", "ingredients", "how to use", "skin type",
        "conclusion", "recommendation", "recommendations", "options", "budget", "why it works", "good for",
        "important", "caveat", "caveats", "example", "examples", "step", "steps", "answer", "short answer",
        "tl;dr", "tldr", "result", "results", "warning", "cost", "where to buy", "availability", "my pick",
    };

    private static readonly Regex ListItem = new(@"^([-*+]|\d+[.)])\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex Heading = new(@"^#{1,6}\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex Bold = new(@"\*\*(.+?)\*\*", RegexOptions.Compiled);
    private static readonly Regex LeadingBold = new(@"^\s*\*\*(.+?)\*\*", RegexOptions.Compiled);
    private static readonly Regex Link = new(@"\[([^\]]+)\]\([^)]+\)", RegexOptions.Compiled);
    // A name ends at a dash, colon, bracket or full stop, but not at the dot of "Dr." or "St.".
    private static readonly Regex NameEnd = new(
        @"\s+[–—-]\s+|:\s|\s\(|(?<!\b(?:Dr|Mr|Mrs|Ms|St|Mt|Jr|Sr|No|vs|Inc|Co|Ltd|Prof))\.\s", RegexOptions.Compiled);
    // "Best premium option: X" -> X (only when the part before the colon is a short label).
    private static readonly Regex LabelPrefix = new(@"^(?<label>[^:]{2,40}):\s+(?<rest>.+)$", RegexOptions.Compiled);
    // "My top recommendation is the X", "I'd recommend the X", "Go with X" -> X
    private static readonly Regex IntroPrefix = new(
        @"^(?:(?:my|our|the)\s+)?(?:(?:top|best|overall|first|main|personal|clear|budget|premium|runner[- ]up)\s+)*" +
        @"(?:pick|recommendation|choice|option|bet|suggestion|winner)s?\s+(?:is|are|would be|has to be)\s+(?:the\s+|an?\s+)?" +
        @"|^(?:i(?:'d|’d| would)?\s+(?:recommend|suggest|pick|choose)|go with|consider|try|get)\s+(?:the\s+|an?\s+)?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // "X or Y", "X vs Y" name two items.
    private static readonly Regex Alternatives = new(@"\s+(?:or|vs\.?|versus)\s+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // "$10.99", "(~$7–$11)", "about $8": prices aren't part of a name.
    private static readonly Regex Price = new(@"\(?\s*(?:~|about|around|approx\.?)?\s*[$€£]\s?\d[\d.,]*(?:\s*[–—-]\s*[$€£]?\s?\d[\d.,]*)?\s*\)?", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TableRule = new(@"^\|[\s:|-]+\|$", RegexOptions.Compiled);

    private sealed record Candidate(string Name, string[] Tokens, string[] Models, string Compact, string Line);

    private sealed record Mention(string Site, int Position, Candidate Item);

    /// <param name="answers">Site key → that AI's answer (Markdown), in display order.</param>
    public static List<AgreedItem> Compare(IEnumerable<(string Site, string Answer)> answers)
    {
        var mentions = new List<Mention>();
        foreach (var (site, answer) in answers)
            mentions.AddRange(Candidates(answer).Select((c, i) => new Mention(site, i, c)));

        // How much each word says about which product it is: a word in many names ("stainless",
        // "steel", "cleaner") says little; a word in few names (a brand like "MasterMedi") says a lot.
        var df = new Dictionary<string, int>();
        foreach (var t in mentions.SelectMany(m => m.Item.Tokens.Distinct())) df[t] = df.GetValueOrDefault(t) + 1;
        var n = Math.Max(mentions.Count, 1);
        var siteCount = mentions.Select(m => m.Site).Distinct().Count();
        // (A word in every name counts almost nothing; one in a single name counts most.)
        double Weight(string t) => Math.Max(0.05, Math.Log((double)n / df.GetValueOrDefault(t, 1))) * (IsModelToken(t) ? 2 : 1);

        // Score every pair of names from different AIs, then join the best pairs first, so a weak
        // early match can't take the place of a better one further down.
        var pairs = new List<(double Score, int A, int B)>();
        for (var i = 0; i < mentions.Count; i++)
            for (var j = i + 1; j < mentions.Count; j++)
            {
                if (mentions[i].Site == mentions[j].Site) continue;
                var score = Similarity(mentions[i].Item, mentions[j].Item, Weight, t => df.GetValueOrDefault(t), siteCount);
                if (score >= MatchThreshold) pairs.Add((score, i, j));
            }

        var group = Enumerable.Range(0, mentions.Count).ToArray();
        int Find(int x) { while (group[x] != x) x = group[x] = group[group[x]]; return x; }
        var members = Enumerable.Range(0, mentions.Count).ToDictionary(i => i, i => new List<int> { i });
        foreach (var (_, a, b) in pairs.OrderByDescending(p => p.Score))
        {
            int ga = Find(a), gb = Find(b);
            if (ga == gb) continue;
            // One mention per AI in each item.
            if (members[ga].Any(x => members[gb].Any(y => mentions[x].Site == mentions[y].Site))) continue;
            group[gb] = ga;
            members[ga].AddRange(members[gb]);
            members.Remove(gb);
        }

        var siteOrder = mentions.Select(m => m.Site).Distinct().ToList();
        return members.Values
            .Select(g => g.Select(i => mentions[i]).OrderBy(m => siteOrder.IndexOf(m.Site)).ToList())
            .OrderByDescending(g => g.Count)
            .ThenBy(g => g.Average(m => m.Position))
            .Select(g => new AgreedItem
            {
                // The name most AIs used; on a tie, the shortest one that still has at least two
                // words (so "ASUS ROG Swift PG27UCDM" wins over a sentence that mentions it).
                Name = g.Select(m => m.Item)
                    .GroupBy(c => string.Join(' ', c.Tokens.OrderBy(t => t)))
                    .OrderByDescending(x => x.Count())
                    .ThenBy(x => x.First().Tokens.Length >= 2 ? 0 : 1)
                    .ThenBy(x => x.First().Name.Length)
                    .First().First().Name,
                Mentions = g.Select(m => (m.Site, m.Item.Line)).ToList(),
            })
            .ToList();
    }

    private const double MatchThreshold = 0.6;

    // Table headers that name the column holding the items, and ones that hold labels instead.
    private static readonly Regex NameHeader = new(@"\b(product|item|name|pick|model|brand|option|choice|recommendation|tool|app|place|book|game)s?\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex LabelHeader = new(@"\b(category|type|best for|need|use|use case|for|goal|situation|why|reason|rank|#|tier|level|price|cost)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static IEnumerable<Candidate> Candidates(string? markdown)
    {
        // Invisible characters inside names (zero-width spaces, soft hyphens) are taken out,
        // so "D\u200Br. Dan's" reads as "Dr. Dan's".
        var text = Regex.Replace(MarkdownRenderer.Clean(markdown), @"\p{Cf}", "");
        var found = new List<(string Name, string Line)>();
        var inTable = false;
        var nameColumn = 0;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) { inTable = false; continue; }

            var li = ListItem.Match(line);
            var h = Heading.Match(line);
            if (line.StartsWith('|'))
            {
                if (TableRule.IsMatch(line)) continue;
                var cells = TableCells(line);
                if (!inTable)
                {
                    // The header row: pick the column that holds the items ("Product", "Top Pick"),
                    // not a label column like "Category" or "Best For".
                    inTable = true;
                    nameColumn = PickNameColumn(cells);
                    continue;
                }
                if (nameColumn < cells.Count) found.Add((NameOf(cells[nameColumn]), line));
                continue;
            }
            inTable = false;
            if (li.Success)
                found.Add((NameOf(li.Groups[2].Value), line));
            // Numbered or bold headings, and short small headings (ChatGPT's product cards use those).
            else if (h.Success && (Regex.IsMatch(h.Groups[1].Value, @"^\d+[.)]") || h.Groups[1].Value.Contains("**") ||
                                   (line.StartsWith("###") && Tokens(h.Groups[1].Value).Length <= 8)))
                found.Add((NameOf(h.Groups[1].Value), line));
            else
                foreach (Match b in Bold.Matches(line))
                    found.Add((NameOf("**" + b.Groups[1].Value + "**"), line));
        }

        var seen = new HashSet<string>();
        foreach (var (name, line) in found.SelectMany(f => Alternatives.Split(f.Name).Select(n => (Name: Tidy(n), f.Line))))
        {
            var tokens = Tokens(name);
            if (tokens.Length == 0 || tokens.Length > 10 || name.Length > 80 || name.EndsWith('?')) continue;
            if (Generic.Contains(name) || Generic.Contains(string.Join(' ', tokens))) continue;
            if (!seen.Add(string.Join(' ', tokens))) continue;
            yield return new Candidate(name, tokens, ModelCodes(name), Compact(name), Readable(line));
        }
    }

    private static List<string> TableCells(string line) =>
        Regex.Split(line.Trim().Trim('|'), @"(?<!\\)\|").Select(c => c.Trim()).ToList();

    private static int PickNameColumn(List<string> header)
    {
        var plain = header.Select(c => c.Replace("*", "").Trim()).ToList();
        var named = plain.FindIndex(c => NameHeader.IsMatch(c) && !Regex.IsMatch(c, @"^(best for|use)\b", RegexOptions.IgnoreCase));
        if (named >= 0) return named;
        var notLabel = plain.FindIndex(c => !LabelHeader.IsMatch(c));
        return notLabel >= 0 ? notLabel : 0;
    }

    /// <summary>The item's name: its leading bold text, or the words before a dash, colon or bracket.</summary>
    private static string NameOf(string item)
    {
        // "1. Name" -> "Name" first, so the number's dot isn't read as the end of the name.
        item = Regex.Replace(item, @"^\s*\d+[.)]\s*", "");
        item = Price.Replace(item, " ").Trim();
        var lead = LeadingBold.Match(item);
        var name = lead.Success ? lead.Groups[1].Value : NameEnd.Split(item.Replace("**", "").Replace("__", ""), 2)[0];
        name = Link.Replace(name, "$1").Replace("`", "").Replace("*", "");
        name = Regex.Replace(name, @"^\d+[.)]\s*", "");
        name = name.Trim(' ', '.', ':', ';', ',', '-', '–', '—');

        var label = LabelPrefix.Match(name);
        if (label.Success && label.Groups["label"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 4)
            name = label.Groups["rest"].Value;
        name = IntroPrefix.Replace(name, "");
        // "an RGB-stripe WOLED, such as the ASUS ROG Swift PG27UCWM" -> the named example
        var example = Regex.Match(name, @"(?:,\s*|\s)(?:such as|e\.g\.)\s+(?:the\s+)?(?<x>.+)$", RegexOptions.IgnoreCase);
        if (example.Success) name = example.Groups["x"].Value;
        return Tidy(name);
    }

    private static string Tidy(string name) => name.Trim(' ', '.', ':', ';', ',', '-', '–', '—', '!');

    private static string[] Tokens(string name)
    {
        // Look-alike letters are folded first (NFKC), then accents are taken off (NFD).
        var s = name.Replace("™", "").Replace("®", "").Normalize(NormalizationForm.FormKC).ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var ch in s)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            // Accents, and invisible characters sites put inside names (zero-width spaces, soft
            // hyphens), are dropped without splitting the word: "Corti\u00ADBalm" is "cortibalm".
            if (cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.Format) continue;
            if (ch is '®' or '™' or '\'' or '’') continue;
            sb.Append(char.IsLetterOrDigit(ch) ? ch : ' ');
        }
        return sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => !StopWords.Contains(t))
            .Select(Stem)
            .ToArray();
    }

    // "Tung's" -> "tung", "scrapers" -> "scraper" ("stainless", "glass" keep their s).
    private static string Stem(string t) =>
        t.Length > 3 && t.EndsWith('s') && !t.EndsWith("ss") && !t.Any(char.IsDigit) ? t[..^1] : t;

    private static bool IsModelToken(string t) =>
        t.Any(char.IsDigit) && (t.Any(char.IsLetter) || t.Length >= 2);   // "XM5", "4090", "iPhone 15"

    // Numbers that aren't model numbers: sizes, counts, strengths, SPF, percentages, prices, years.
    private static readonly Regex NotModel = new(
        @"[$€£]\s?\d[\d.,]*|\d[\d.,]*\s*(?:%|percent|oz|fl|ml|l|g|mg|kg|lb|lbs|in|inch|inches|""|mm|cm|m|ft|ct|count|pack|pk|pcs|pieces|piece|x|mah|w|v|hz|gb|tb|k)\b|\bspf\s*\d+|\b\d+\s*-\s*(?:pack|count|piece)\b|\b(?:19|20)\d\d\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Model or part numbers in a name, tidied ("WH-1000XM5" -> "wh1000xm5").</summary>
    private static string[] ModelCodes(string name)
    {
        var cleaned = NotModel.Replace(name.ToLowerInvariant(), " ");
        return Regex.Matches(cleaned, @"[a-z0-9]+(?:[-/.][a-z0-9]+)*")
            .Select(m => m.Value.Replace("-", "").Replace("/", "").Replace(".", ""))
            .Where(IsModelToken)
            .Distinct()
            .ToArray();
    }

    /// <summary>The name's letters and digits run together, so "wh 1000 xm5" still contains "wh1000xm5".</summary>
    private static string Compact(string name) =>
        new string(name.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    /// <summary>
    /// How sure we are two names are the same item, 0 to 1. Model numbers decide when both names
    /// have one. Otherwise words are weighted (brands count, "stainless steel" barely does), and
    /// two names match when their words mostly agree, or when all the important words of one
    /// are in the other ("MasterMedi" and "MasterMedi Stainless Steel").
    /// </summary>
    private static double Similarity(Candidate a, Candidate b, Func<string, double> weight, Func<string, int> names, int sites)
    {
        if (a.Models.Length > 0 && b.Models.Length > 0)
        {
            // Short codes ("15") must appear as a number of their own; longer ones may be spelled
            // with spaces or dashes in the other name ("wh 1000 xm5").
            bool In(string m, Candidate o) => o.Models.Contains(m) || (m.Length >= 4 && o.Compact.Contains(m));
            var same = a.Models.Any(m => In(m, b)) || b.Models.Any(m => In(m, a));
            return same ? 1 : 0;
        }
        // A model number on one side only: a name that spells it out matches strongly.
        if (a.Models.Any(m => m.Length >= 4 && b.Compact.Contains(m)) || b.Models.Any(m => m.Length >= 4 && a.Compact.Contains(m)))
            return 0.95;

        var ta = a.Tokens; var tb = b.Tokens;
        var hitA = new bool[ta.Length]; var hitB = new bool[tb.Length];
        for (var i = 0; i < ta.Length; i++)
            for (var j = 0; j < tb.Length; j++)
                if (!hitB[j] && SameWord(ta[i], tb[j])) { hitA[i] = hitB[j] = true; break; }
        // "CeraVe" vs "Cera Ve": one word against two side by side.
        JoinedWords(ta, hitA, tb, hitB);
        JoinedWords(tb, hitB, ta, hitA);

        if (hitA.All(x => x) && hitB.All(x => x)) return 1;
        double wa = ta.Sum(weight), wb = tb.Sum(weight);
        double ia = ta.Where((_, i) => hitA[i]).Sum(weight), ib = tb.Where((_, i) => hitB[i]).Sum(weight);
        if (wa <= 0 || wb <= 0) return 0;
        var overlap = (ia + ib) / (wa + wb);

        // All the important words of one name are in the other.
        double Cover(string[] small, bool[] hits, double whole, double inside, string[] other)
        {
            if (small.Length == 0 || inside / whole < 0.85) return 0;
            // A one-word name only counts as the other's brand, i.e. its first word ("MasterMedi").
            if (small.Length == 1 && (other.Length == 0 || !SameWord(small[0], other[BrandAt(other)]))) return 0;
            return 0.9 * inside / whole;
        }
        var cover = Math.Max(Cover(ta, hitA, wa, ia, tb), Cover(tb, hitB, wb, ib, ta));

        // Same brand, and the words that differ are everyday ones the AIs use in other names
        // too: "MasterMedi Tongue Scraper" and "MasterMedi Stainless Steel". A word only one name
        // has ("Aquaphor Lip Repair" vs "Aquaphor Healing Ointment") keeps them apart.
        var brand = 0.0;
        int ba = BrandAt(ta), bb = BrandAt(tb);
        if (ba < ta.Length && bb < tb.Length && ta[ba].Length >= 3 && SameWord(ta[ba], tb[bb]) &&
            names(ta[ba]) <= sites + 1 &&
            ta.Where((t, i) => !hitA[i]).Concat(tb.Where((t, i) => !hitB[i])).All(t => names(t) >= 2 && !IsModelToken(t)))
            brand = 0.7;

        return Math.Max(overlap, Math.Max(cover, brand));
    }

    // The brand is the first word, after a title ("Dr. Tung's" -> "tung").
    private static readonly HashSet<string> Titles = new() { "dr", "mr", "mrs", "ms", "st", "saint", "prof", "doctor" };
    private static int BrandAt(string[] tokens) => tokens.Length > 1 && Titles.Contains(tokens[0]) ? 1 : 0;

    private static void JoinedWords(string[] one, bool[] hitOne, string[] two, bool[] hitTwo)
    {
        for (var i = 0; i < one.Length; i++)
        {
            if (hitOne[i]) continue;
            for (var j = 0; j + 1 < two.Length; j++)
                if (!hitTwo[j] && !hitTwo[j + 1] && one[i] == two[j] + two[j + 1])
                { hitOne[i] = hitTwo[j] = hitTwo[j + 1] = true; break; }
        }
    }

    /// <summary>Same word, allowing one wrong letter in longer words ("Cicaplast" / "Cicaplas").</summary>
    private static bool SameWord(string x, string y)
    {
        if (x == y) return true;
        if (x.Length < 5 || y.Length < 5 || Math.Abs(x.Length - y.Length) > 1) return false;
        if (x.Any(char.IsDigit) || y.Any(char.IsDigit)) return false;
        // At most one letter added, removed or changed.
        int i = 0, j = 0, edits = 0;
        while (i < x.Length && j < y.Length)
        {
            if (x[i] == y[j]) { i++; j++; continue; }
            if (++edits > 1) return false;
            if (x.Length > y.Length) i++;
            else if (y.Length > x.Length) j++;
            else { i++; j++; }
        }
        return edits + (x.Length - i) + (y.Length - j) <= 1;
    }

    /// <summary>The source line as plain text, for showing what each AI said about the item.</summary>
    private static string Readable(string line)
    {
        var t = ListItem.Replace(line, "$2");
        t = Regex.Replace(t, @"^#{1,6}\s+", "");
        t = Link.Replace(t, "$1").Replace("**", "").Replace("`", "").Trim('|', ' ');
        t = Regex.Replace(t, @"\s*\|\s*", " · ");
        return t.Length > 220 ? t[..217].TrimEnd() + "…" : t;
    }
}
