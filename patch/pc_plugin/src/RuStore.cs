using System.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GGXRuPatch;

public sealed class StoryEntry
{
    public int Idx;
    public string Ja;
    public string En;
    public string Ru;
    public HashSet<string> Tokens;
}

public sealed class RuStore
{
    static readonly Regex TokenRe = new(@"[a-z]{2,}", RegexOptions.Compiled);
    static readonly Regex PunctOnlyRe = new(@"^[\s\.\…\!\?\-\—\–\~\♪\♡\,\:\;\""\'\(\)\[\]「」『』]+$", RegexOptions.Compiled);
    static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "the", "and", "that", "this", "for", "with", "you", "your", "are", "was", "were",
        "have", "has", "had", "not", "but", "from", "they", "them", "its", "it", "to", "of",
        "in", "on", "at", "is", "be", "as", "or", "an", "my", "me", "we", "he", "she", "do"
    };

    readonly string packPath;
    DateTime lastWriteUtc;

    public StoryEntry[] Story { get; private set; } = Array.Empty<StoryEntry>();
    public Dictionary<string, string> ExactLines { get; private set; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> ExactToIdx { get; private set; } = new(StringComparer.Ordinal);
    public string PackVersion { get; private set; } = "";
    // whitespace-insensitive fallbacks ("line\nbreak" vs "line break")
    public Dictionary<string, string> FlatExact { get; private set; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> FlatIdx { get; private set; } = new(StringComparer.Ordinal);
    static readonly Regex WsRe = new Regex(@"\s+", RegexOptions.Compiled);
    internal static string Flat(string s) => string.IsNullOrEmpty(s) ? s : WsRe.Replace(Normalize(s), " ");
    public Dictionary<string, int> RuToIdx { get; private set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Names { get; private set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Master { get; private set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Ui { get; private set; } = new(StringComparer.Ordinal);
    public List<(Regex Pattern, string Replacement, bool NeedDigits)> UiFormatRules { get; private set; } = new();

    Dictionary<string, List<int>> invertedIndex = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> alignedCache = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> formatCache = new(StringComparer.Ordinal);
    static readonly Regex NumericShortRe = new(@"^[\d\s\.,\+\-/:%KMBkmbxX]+$", RegexOptions.Compiled);
    readonly object alignGate = new();
    int cursor = -1;

    public int Revision { get; private set; }

    public RuStore(string packPath)
    {
        this.packPath = packPath;
    }

    public void ReloadIfChanged()
    {
        if (!File.Exists(packPath)) return;
        var wt = File.GetLastWriteTimeUtc(packPath);
        if (wt != lastWriteUtc) Reload();
    }

    public void Reload()
    {
        if (!File.Exists(packPath))
        {
            Plugin.Logger.LogWarning($"Pack not found: {packPath}");
            return;
        }
        try
        {
            lastWriteUtc = File.GetLastWriteTimeUtc(packPath);
            PackVersion = lastWriteUtc.ToString("yyyy-MM-dd HH:mm");
            using var doc = JsonDocument.Parse(File.ReadAllText(packPath));
            var root = doc.RootElement;

            var storyList = new List<StoryEntry>();
            var inv = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            var exact = new Dictionary<string, string>(StringComparer.Ordinal);
            var exactIdx = new Dictionary<string, int>(StringComparer.Ordinal);
            var ruIdx = new Dictionary<string, int>(StringComparer.Ordinal);
            var flatExact = new Dictionary<string, string>(StringComparer.Ordinal);
            var flatIdx = new Dictionary<string, int>(StringComparer.Ordinal);

            if (root.TryGetProperty("story", out var sArr))
            {
                var pos = 0;
                foreach (var el in sArr.EnumerateArray())
                {
                    var ja = el.GetProperty("ja").GetString() ?? "";
                    var en = el.GetProperty("en").GetString() ?? "";
                    var ru = el.GetProperty("ru").GetString() ?? "";
                    var toks = Tokenize(en);
                    storyList.Add(new StoryEntry { Idx = pos, Ja = ja, En = en, Ru = ru, Tokens = toks });

                    if (!string.IsNullOrEmpty(ja))
                    {
                        exact[ja] = ru;
                        exact[Normalize(ja)] = ru;
                        exactIdx[ja] = pos;
                    }
                    if (!string.IsNullOrEmpty(en))
                    {
                        exact[en] = ru;
                        exact[Normalize(en)] = ru;
                        exactIdx[Normalize(en)] = pos;
                        var fe = Flat(en);
                        flatExact[fe] = ru;
                        flatIdx[fe] = pos;
                    }
                    if (!string.IsNullOrEmpty(ru))
                    {
                        ruIdx[Normalize(ru)] = pos;
                    }

                    foreach (var t in toks)
                    {
                        if (t.Length < 3 || StopWords.Contains(t)) continue;
                        if (!inv.TryGetValue(t, out var list)) inv[t] = list = new List<int>();
                        list.Add(pos);
                    }
                    pos++;
                }
            }

            if (root.TryGetProperty("exactLines", out var exObj))
                foreach (var p in exObj.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.String)
                    {
                        var val = p.Value.GetString();
                        exact[p.Name] = val;
                        exact[Normalize(p.Name)] = val;
                        flatExact[Flat(p.Name)] = val;
                    }

            // Official (developer-rewritten) EN lines pinned to a story entry: {"en": idx}
            if (root.TryGetProperty("officialEn", out var offObj))
                foreach (var p in offObj.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var oi) && oi >= 0 && oi < storyList.Count)
                    {
                        var ru = storyList[oi].Ru;
                        if (string.IsNullOrEmpty(ru)) continue;
                        exact[p.Name] = ru;
                        exact[Normalize(p.Name)] = ru;
                        exactIdx[Normalize(p.Name)] = oi;
                        var f = Flat(p.Name);
                        flatExact[f] = ru;
                        flatIdx[f] = oi;
                    }

            // short interjections ("W-what!?") -> votes per loose key
            var shortVotes = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
            void addShort(string en, string ru)
            {
                if (string.IsNullOrEmpty(en) || string.IsNullOrEmpty(ru)) return;
                var k = ShortKey(en);
                if (k == null) return;
                if (!shortVotes.TryGetValue(k, out var m)) shortVotes[k] = m = new Dictionary<string, int>(StringComparer.Ordinal);
                m[ru] = m.TryGetValue(ru, out var c) ? c + 1 : 1;
            }
            foreach (var e in storyList) addShort(e.En, e.Ru);
            if (root.TryGetProperty("exactLines", out var exObj2))
                foreach (var p in exObj2.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.String && LatinRe.IsMatch(p.Name) && !CjkRe.IsMatch(p.Name))
                        addShort(p.Name, p.Value.GetString());

            var names = ReadDict(root, "names");
            var master = ReadDict(root, "master");
            var ui = ReadDict(root, "ui");
            ApplyOverrides(ui);
            var uiFormats = BuildFormatRules(root);

            lock (alignGate)
            {
                Story = storyList.ToArray();
                invertedIndex = inv;
                ExactLines = exact;
                ExactToIdx = exactIdx;
                FlatExact = flatExact;
                FlatIdx = flatIdx;
                RuToIdx = ruIdx;
                Names = names;
                ShortVotes = shortVotes;
                Master = master;
                Ui = ui;
                UiFormatRules = uiFormats;
                alignedCache.Clear();
                formatCache.Clear();
                cursor = -1;
                Revision++;
            }

            Plugin.Logger.LogInfo(
                $"Loaded ru_pack.json: story={Story.Length}, names={Names.Count}, master={Master.Count}, ui={Ui.Count}, uiFormats={UiFormatRules.Count}");
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError($"Failed to load {packPath}: {e}");
        }
    }

    static readonly Regex PlaceholderRe = new(@"\{(\d+)(?::[^}]+)?\}", RegexOptions.Compiled);

    static List<(Regex Pattern, string Replacement, bool NeedDigits)> BuildFormatRules(JsonElement root)
    {
        var rules = new List<(Regex, string, bool)>();
        var weighted = new List<(int Specificity, Regex Pattern, string Replacement, bool NeedDigits)>();
        if (!root.TryGetProperty("uiFormats", out var obj)) return rules;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in obj.EnumerateObject())
        {
            if (p.Value.ValueKind != JsonValueKind.String) continue;
            var key = Normalize(p.Name);
            var val = p.Value.GetString();
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(val)) continue;
            if (!PlaceholderRe.IsMatch(key)) continue;
            if (!seen.Add(key)) continue;

            // Skip overly generic templates like "{0}" or "{0}\n{1}"
            var stripped = PlaceholderRe.Replace(key, "").Trim();
            if (stripped.Length < 3) continue;

            try
            {
                var argOrder = new List<int>();
                var escaped = Regex.Escape(key).Replace(@"\{", "{").Replace(@"\}", "}");
                var sbPat = new System.Text.StringBuilder("^");
                int last = 0;
                foreach (Match m in PlaceholderRe.Matches(escaped))
                {
                    sbPat.Append(escaped, last, m.Index - last);
                    argOrder.Add(int.Parse(m.Groups[1].Value));
                    // "{0}m {1}s", "{0:F1}": a unit letter / format spec means only a number may be captured
                    char after = m.Index + m.Length < escaped.Length ? escaped[m.Index + m.Length] : '\0';
                    bool numeric = m.Value.Contains(':') || (after != '\0' && (((after | 0x20) >= 'a' && (after | 0x20) <= 'z') || after == '%' || after == '％'));
                    sbPat.Append(numeric ? @"([-+]?[\d.,:/ ]*\d[\d.,:/ ]*?)" : "(.+?)");
                    last = m.Index + m.Length;
                }
                sbPat.Append(escaped, last, escaped.Length - last);
                sbPat.Append('$');

                // Map {idx} in val -> $groupNum (1-based)
                var valSafe = val.Replace("$", "$$");
                var sbRepl = new System.Text.StringBuilder();
                last = 0;
                foreach (Match m in PlaceholderRe.Matches(valSafe))
                {
                    sbRepl.Append(valSafe, last, m.Index - last);
                    int idx = int.Parse(m.Groups[1].Value);
                    int g = argOrder.IndexOf(idx);
                    sbRepl.Append(g >= 0 ? $"${g + 1}" : m.Value);
                    last = m.Index + m.Length;
                }
                sbRepl.Append(valSafe, last, valSafe.Length - last);

                int letters = 0;
                foreach (var ch in stripped) if (char.IsLetter(ch)) letters++;
                // short-literal rules ("Top {0}", "{0} left", "Area {0}") fire only when every capture holds a digit
                weighted.Add((stripped.Length, new Regex(sbPat.ToString(), RegexOptions.Compiled | RegexOptions.Singleline), sbRepl.ToString(), letters < 10));
            }
            catch { }
        }
        // Most specific patterns first (e.g. "[Unlock Condition]\nMain Quest {0} cleared" BEFORE "[Unlock Condition]\n{0}")
        weighted.Sort((a, b) => b.Specificity.CompareTo(a.Specificity));
        foreach (var w in weighted)
            rules.Add((w.Pattern, w.Replacement, w.NeedDigits));
        return rules;
    }

    public string TranslateUiFormat(string norm)
    {
        if (string.IsNullOrEmpty(norm) || norm.Length < 4 || UiFormatRules.Count == 0) return null;
        if (NumericShortRe.IsMatch(norm)) return null;
        lock (alignGate)
        {
            if (formatCache.TryGetValue(norm, out var cached)) return cached;
        }
        string result = null;
        foreach (var (pat, repl, needDigits) in UiFormatRules)
        {
            var m = pat.Match(norm);
            if (!m.Success) continue;
            var caps = new string[m.Groups.Count];
            bool ok = true;
            for (int gi = 1; gi < m.Groups.Count; gi++)
            {
                var cap = m.Groups[gi].Value;
                if (needDigits && !HasDigit(cap)) { ok = false; break; }
                // translate captured item/stat names (e.g. "Funds" in "{0} Gain")
                if (cap.Length >= 2 && cap.IndexOf('<') < 0 && !NumericShortRe.IsMatch(cap))
                {
                    if (Ui.TryGetValue(cap, out var uVal)) cap = uVal;
                    else if (Master.TryGetValue(cap, out var mVal)) cap = mVal;
                    else if (Names.TryGetValue(cap, out var nVal)) cap = nVal;
                }
                caps[gi] = cap;
            }
            if (!ok) continue;
            result = Expand(repl, caps);
            break;
        }
        lock (alignGate)
        {
            if (formatCache.Count < 8192)
                formatCache[norm] = result;
        }
        return result;
    }

    /// <summary>
    /// Hand fixes applied on top of any pack (survive pack regeneration):
    /// battle multipliers stay "x2/x3", mission buttons go to the target, scenario button fits.
    /// </summary>
    static readonly (string Key, string Val)[] UiOverrides =
    {
        ("Challenge", "Перейти"), ("挑戦", "Перейти"), ("Attempt", "Перейти"),
        ("Play Story", "Смотреть сцену"), ("シナリオ再生", "Смотреть сцену"), ("Play Scenario", "Смотреть сцену"),
        ("Play Story\n", "Смотреть сцену\n"), ("シナリオ再生\n", "Смотреть сцену\n"), ("Play Scenario\n", "Смотреть сцену\n"),
    };
    static readonly Regex MultiplierRe = new(@"^[xX×]\s?\d+$", RegexOptions.Compiled);

    static void ApplyOverrides(Dictionary<string, string> ui)
    {
        foreach (var k in ui.Keys.Where(k => MultiplierRe.IsMatch(k) || k is "2体" or "3体" or "4体").ToList())
            ui.Remove(k);
        foreach (var (k, v) in UiOverrides) ui[Normalize(k)] = v;
        foreach (var (k, v) in UiOverrides) ui[k] = v; // exact keys win over normalized ones
    }

    internal static bool IsMultiplier(string s) => s.Length <= 5 && MultiplierRe.IsMatch(s.Trim());

    static bool HasDigit(string s)
    {
        foreach (var c in s) if (c >= '0' && c <= '9') return true;
        return false;
    }

    /// <summary>Expands "$n" group references ("$$" = literal "$") with already translated captures.</summary>
    static string Expand(string repl, string[] caps)
    {
        var sb = new System.Text.StringBuilder(repl.Length + 16);
        for (int i = 0; i < repl.Length; i++)
        {
            char c = repl[i];
            if (c == '$' && i + 1 < repl.Length)
            {
                if (repl[i + 1] == '$') { sb.Append('$'); i++; continue; }
                int j = i + 1, g = 0;
                while (j < repl.Length && char.IsDigit(repl[j])) { g = g * 10 + (repl[j] - '0'); j++; }
                if (j > i + 1 && g > 0 && g < caps.Length) { sb.Append(caps[g]); i = j - 1; continue; }
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    static Dictionary<string, string> ReadDict(JsonElement root, string prop)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!root.TryGetProperty(prop, out var obj)) return d;
        foreach (var p in obj.EnumerateObject())
            if (p.Value.ValueKind == JsonValueKind.String)
            {
                var v = p.Value.GetString();
                d[p.Name] = v;
                var norm = Normalize(p.Name);
                if (norm != p.Name) d[norm] = v;
            }
        return d;
    }

    internal static string Normalize(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        return s.Replace("\r\n", "\n").Replace("\\r\\n", "\n").Replace("\\n", "\n")
            .Replace("…", "...").Replace('\u2011', '-').Replace('\u00A0', ' ').Trim();
    }

    static HashSet<string> Tokenize(string s)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(s)) return set;
        foreach (Match m in TokenRe.Matches(s.ToLowerInvariant()))
            set.Add(m.Value);
        return set;
    }

    static double Similarity(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0.0;
        int inter = 0;
        double wInter = 0, wUnion = 0;
        foreach (var t in a)
        {
            double w = StopWords.Contains(t) ? 0.35 : (t.Length >= 5 ? 1.5 : 1.0);
            wUnion += w;
            if (b.Contains(t)) { inter++; wInter += w; }
        }
        foreach (var t in b)
            if (!a.Contains(t))
                wUnion += StopWords.Contains(t) ? 0.35 : (t.Length >= 5 ? 1.5 : 1.0);
        return inter == 0 ? 0.0 : wInter / wUnion;
    }

    // ---------------- short interjections ----------------
    Dictionary<string, Dictionary<string, int>> ShortVotes = new(StringComparer.Ordinal);
    static readonly Regex LatinRe = new("[A-Za-z]", RegexOptions.Compiled);
    static readonly Regex CjkRe = new(@"[\u3040-\u30ff\u4e00-\u9fff]", RegexOptions.Compiled);
    static readonly Regex TagRe = new("<[^>]+>", RegexOptions.Compiled);
    static readonly Regex ContrRe = new(@"'(s|re|m|ll|ve|d)\b", RegexOptions.Compiled);
    static readonly Regex StutterRe = new(@"\b([a-z]{1,3})-(?=[a-z])", RegexOptions.Compiled);
    static readonly Regex NonAlnumRe = new("[^a-z0-9 ]+", RegexOptions.Compiled);
    static readonly Regex RepeatRe = new(@"([a-z])\1{2,}", RegexOptions.Compiled);
    static readonly Regex SpacesRe = new(@"\s+", RegexOptions.Compiled);
    static readonly Regex EnStutterRe = new(@"\b([A-Za-z]{1,3})-\1", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex RuStutterRe = new(@"(^|[\s.\u2026\u2014""«])([А-ЯЁа-яё]{1,2})-\2", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex LeadDotsRe = new(@"^\s*(\.\.\.|\u2026)", RegexOptions.Compiled);

    /// <summary>Loose key: "W-what!?" == "Wh-what?!" == "What!?"; null for lines longer than 4 words.</summary>
    internal static string ShortKey(string s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        var t = s.ToLowerInvariant();
        t = TagRe.Replace(t, " ");
        t = t.Replace('\u2018', '\'').Replace('\u2019', '\'').Replace('`', '\'');
        t = ContrRe.Replace(t, " $1").Replace("n't", " not");
        t = RemoveStutters(t);
        t = NonAlnumRe.Replace(t, " ");
        t = RepeatRe.Replace(t, "$1$1");
        t = SpacesRe.Replace(t, " ").Trim();
        if (t.Length == 0) return null;
        return t.Split(' ').Length <= 4 ? t : null;
    }

    static string RemoveStutters(string t)
    {
        var sb = new System.Text.StringBuilder(t.Length);
        int last = 0;
        foreach (Match m in StutterRe.Matches(t))
        {
            var rest = t.Substring(m.Index + m.Length);
            sb.Append(t, last, m.Index - last);
            if (!rest.StartsWith(m.Groups[1].Value, StringComparison.Ordinal)) sb.Append(m.Value);
            last = m.Index + m.Length;
        }
        sb.Append(t, last, t.Length - last);
        return sb.ToString();
    }

    static string EndClass(string s)
    {
        s = s.TrimEnd(' ', '"', '»', '”', '\'', '\n');
        var tail = s.Length > 4 ? s.Substring(s.Length - 4) : s;
        bool q = tail.IndexOf('?') >= 0, e = tail.IndexOf('!') >= 0;
        if (q && e) return "?!";
        if (q) return "?";
        if (e) return "!";
        if (s.EndsWith("...") || s.EndsWith("\u2026")) return "...";
        if (s.EndsWith("\u2014") || s.EndsWith("\u2013") || s.EndsWith("-")) return "—";
        return ".";
    }

    /// <summary>Last resort for short interjections the aligner refuses to guess ("W-what!?", "Hyah?!").</summary>
    public string TranslateShort(string raw)
    {
        var k = ShortKey(Normalize(raw));
        if (k == null || !ShortVotes.TryGetValue(k, out var m)) return null;
        var ec = EndClass(raw);
        bool st = EnStutterRe.IsMatch(raw), lead = LeadDotsRe.IsMatch(raw);
        string best = null; int bs = -1;
        foreach (var kv in m)
        {
            var ru = kv.Key;
            int sc = kv.Value + (EndClass(ru) == ec ? 3 : 0) + (RuStutterRe.IsMatch(ru) == st ? 2 : 0)
                     + (LeadDotsRe.IsMatch(ru) == lead ? 2 : 0) + (ru.Length <= raw.Length * 2 + 6 ? 1 : 0);
            if (sc > bs) { bs = sc; best = ru; }
        }
        return best;
    }

    // ---------------- loose names (official EN differs from the fan EN the pack was built from) ----------------
    static readonly (Regex re, string rep)[] NameSynonyms =
    {
        (new Regex(@"\bScalar\b", RegexOptions.Compiled), "Scala"),
        (new Regex(@"\bSchool Building\b", RegexOptions.Compiled), "Campus"),
        (new Regex(@"\bBuilding\b", RegexOptions.Compiled), "Campus"),
        (new Regex(@"\bGirl\b", RegexOptions.Compiled), "Student"),
    };
    static readonly Regex TrailingNumRe = new(@"^(.*\S)\s+(\d+|[A-Z])$", RegexOptions.Compiled);

    Dictionary<string, string> compactNames;
    int compactRev = -1;
    static readonly Regex CompactRe = new(@"[^a-z0-9\u3040-\u30ff\u4e00-\u9fff]+", RegexOptions.Compiled);
    static string Compact(string s) => CompactRe.Replace(s.ToLowerInvariant(), "");

    /// <summary>"In Scarlet" == "InScarlet" (only unambiguous keys).</summary>
    string ByCompact(string n)
    {
        if (compactNames == null || compactRev != Revision)
        {
            var m = new Dictionary<string, string>(StringComparer.Ordinal);
            var dup = new HashSet<string>(StringComparer.Ordinal);
            foreach (var kv in Names)
            {
                if (kv.Key.IndexOf('<') >= 0) continue;
                var c = Compact(kv.Key);
                if (c.Length < 4) continue;
                if (m.TryGetValue(c, out var prev) && prev != kv.Value) dup.Add(c); else m[c] = kv.Value;
            }
            foreach (var c in dup) m.Remove(c);
            compactNames = m;
            compactRev = Revision;
        }
        return compactNames.TryGetValue(Compact(n), out var r) ? r : null;
    }

    string TranslateNameLoose(string n)
    {
        var cmp = ByCompact(n);
        if (cmp != null) return cmp;
        string tryOne(string x)
        {
            if (Names.TryGetValue(x, out var h)) return h;
            var mm = TrailingNumRe.Match(x);
            if (mm.Success && Names.TryGetValue(mm.Groups[1].Value, out var b)) return b + " " + mm.Groups[2].Value;
            return null;
        }
        var v = n;
        foreach (var (re, rep) in NameSynonyms) v = re.Replace(v, rep);
        if (v != n) { var r = tryOne(v); if (r != null) return r; }
        var m = TrailingNumRe.Match(n);
        if (m.Success && Names.TryGetValue(m.Groups[1].Value, out var bb)) return bb + " " + m.Groups[2].Value;
        return null;
    }

    static readonly Regex MultiSpeakerSplitRe = new(@"\s*(?:,\s*&\s*|&\s*|,\s*)\s*", RegexOptions.Compiled);

    public string TranslateName(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        if (Names.TryGetValue(s, out var ru)) return ru;
        var norm = Normalize(s);
        if (Names.TryGetValue(norm, out ru)) return ru;

        if (norm.StartsWith("All of ", StringComparison.OrdinalIgnoreCase))
        {
            var team = norm.Substring(7).Trim();
            if (Names.TryGetValue(team, out var tRu)) return $"Все из «{tRu}»";
        }
        if (norm.EndsWith(" (All)", StringComparison.OrdinalIgnoreCase))
        {
            var team = norm.Substring(0, norm.Length - 6).Trim();
            if (Names.TryGetValue(team, out var tRu)) return $"Все из «{tRu}»";
        }
        if (norm.EndsWith("'s voice", StringComparison.OrdinalIgnoreCase))
        {
            var who = norm.Substring(0, norm.Length - 8).Trim();
            if (Names.TryGetValue(who, out var wRu)) return $"Голос: {wRu}";
        }
        var loose = TranslateNameLoose(norm);
        if (loose != null) return loose;
        if (norm.IndexOf('&') >= 0 || norm.IndexOf(',') >= 0)
        {
            var parts = MultiSpeakerSplitRe.Split(norm);
            if (parts.Length >= 2)
            {
                bool allOk = true;
                for (int i = 0; i < parts.Length; i++)
                {
                    if (Names.TryGetValue(parts[i], out var pRu))
                        parts[i] = pRu;
                    else
                    {
                        allOk = false;
                        break;
                    }
                }
                if (allOk)
                {
                    return parts.Length == 2
                        ? $"{parts[0]} и {parts[1]}"
                        : string.Join(", ", parts, 0, parts.Length - 1) + " и " + parts[^1];
                }
            }
        }
        return s;
    }

    public string TranslateStory(string raw)
    {
        if (string.IsNullOrEmpty(raw) || PunctOnlyRe.IsMatch(raw)) return raw;
        if (HasCyrillic(raw)) return raw;
        var norm = Normalize(raw);

        lock (alignGate)
        {
            // 1. Exact lookup (100% hit for JP client or identical EN phrases)
            if (ExactLines.TryGetValue(raw, out var exactRu) || ExactLines.TryGetValue(norm, out exactRu))
            {
                if (ExactToIdx.TryGetValue(raw, out var ei) || ExactToIdx.TryGetValue(norm, out ei))
                    cursor = ei;
                return exactRu;
            }
            var flat = Flat(norm);
            if (FlatExact.TryGetValue(flat, out var flatRu))
            {
                if (FlatIdx.TryGetValue(flat, out var fi)) cursor = fi;
                return flatRu;
            }

            // 1b. Parenthesized short thoughts/exclamations: "(What?!)" -> "(Что?!)"
            if (norm.Length >= 4 && norm[0] == '(' && norm[^1] == ')')
            {
                var inner = norm.Substring(1, norm.Length - 2).Trim();
                if (ExactLines.TryGetValue(inner, out var innerEx))
                    return $"({innerEx})";
            }

            // 2. Session alignment cache (keeps backlog and re-renders consistent)
            if (alignedCache.TryGetValue(norm, out var cachedRu))
                return cachedRu;

            // 3. Name check (ScenarioService.ReplaceUsernamePlaceholder also receives SpeakerName / TeamName)
            if (Names.TryGetValue(raw, out var nameRu) || Names.TryGetValue(norm, out nameRu))
                return nameRu;

            // 4. Sequential local window alignment [cursor+1 .. cursor+6] for official Erolabs EN -> JP RU
            var qToks = Tokenize(norm);
            if (qToks.Count == 0 || Story.Length == 0) return raw;
            int qContent = 0;
            foreach (var t in qToks) if (t.Length >= 3 && !StopWords.Contains(t)) qContent++;
            // short lines ("Huh!?", "What...?") are too ambiguous to guess by similarity
            if (qContent < 2) return raw;

            int bestIdx = -1;
            double bestScore = 0.0;

            if (cursor >= 0)
            {
                int maxEnd = Math.Min(Story.Length - 1, cursor + 6);
                for (int i = cursor + 1; i <= maxEnd; i++)
                {
                    double sim = Similarity(qToks, Story[i].Tokens);
                    // Sequential adjacency bonus: next step in scene is preferred (but needs real overlap)
                    double bonus = (i == cursor + 1) ? 0.10 : (i == cursor + 2 ? 0.05 : 0.0);
                    double score = sim + bonus;
                    if (sim >= 0.22 && score > bestScore)
                    {
                        bestScore = score;
                        bestIdx = i;
                    }
                }
                if (bestIdx >= 0 && bestScore >= 0.32)
                {
                    cursor = bestIdx;
                    var ru = Story[bestIdx].Ru;
                    if (qContent >= 3) alignedCache[norm] = ru;
                    return ru;
                }
            }

            // 5. Global inverted-index lookup (start of a new scene / jump)
            int maxPostings = qToks.Count <= 5 ? 1500 : 250;
            var counts = new Dictionary<int, int>();
            foreach (var t in qToks)
            {
                if (t.Length < 3 || StopWords.Contains(t)) continue;
                if (!invertedIndex.TryGetValue(t, out var postings)) continue;
                if (postings.Count > maxPostings) continue; // skip ultra-common words
                foreach (var idx in postings)
                    counts[idx] = counts.TryGetValue(idx, out var c) ? c + 1 : 1;
            }

            bestIdx = -1;
            bestScore = 0.0;
            double second = 0.0;
            foreach (var kv in counts)
            {
                double sim = Similarity(qToks, Story[kv.Key].Tokens);
                if (sim > bestScore)
                {
                    second = bestScore;
                    bestScore = sim;
                    bestIdx = kv.Key;
                }
                else if (sim > second) second = sim;
            }

            // must clearly beat the runner-up, otherwise it is a random "similar" line
            if (bestIdx >= 0 && bestScore >= 0.42 && bestScore - second >= 0.06)
            {
                cursor = bestIdx;
                var ru = Story[bestIdx].Ru;
                if (qContent >= 3) alignedCache[norm] = ru;
                return ru;
            }
        }

        return raw;
    }

    internal static bool HasCyrillic(string s)
    {
        int cnt = 0;
        for (int i = 0; i < s.Length; i++)
            if (s[i] >= '\u0400' && s[i] <= '\u04FF' && ++cnt >= 2)
                return true;
        return false;
    }

    static readonly Regex UserOnlyRe = new(@"^%username[a-z]*%[\?\!\.]*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Whole-scene drift-tolerant multi-candidate DP alignment + smart gap interpolation.
    /// Handles deduplication drift (-15..-35) across 140..220-line character & event episodes!
    /// </summary>
    public string[] AlignScene(IList<string> rawLines, out int anchorCount, out int gapFilledCount, out int winningDelta)
    {
        int n = rawLines.Count;
        var results = new string[n];
        anchorCount = 0;
        gapFilledCount = 0;
        winningDelta = -1;
        if (n == 0 || Story.Length == 0) return results;

        var norms = new string[n];
        var toks = new HashSet<string>[n];
        var nonStopCounts = new int[n];
        for (int i = 0; i < n; i++)
        {
            norms[i] = Normalize(rawLines[i] ?? "");
            toks[i] = Tokenize(norms[i]);
            int ns = 0;
            foreach (var t in toks[i])
                if (t.Length >= 3 && !StopWords.Contains(t)) ns++;
            nonStopCounts[i] = ns;
        }

        lock (alignGate)
        {
            // Step 1: Vote for diagonal offsets delta = storyIdx - lineIdx
            var deltaScore = new Dictionary<int, double>();
            var deltaHits = new Dictionary<int, HashSet<int>>();

            void AddVote(int lineIdx, int sIdx, double w)
            {
                int d = sIdx - lineIdx;
                for (int off = -1; off <= 1; off++)
                {
                    int key = d + off;
                    double bonus = off == 0 ? w : w * 0.45;
                    deltaScore[key] = deltaScore.TryGetValue(key, out var cur) ? cur + bonus : bonus;
                    if (off == 0)
                    {
                        if (!deltaHits.TryGetValue(key, out var set)) deltaHits[key] = set = new HashSet<int>();
                        set.Add(lineIdx);
                    }
                }
            }

            for (int k = 0; k < n; k++)
            {
                var norm = norms[k];
                if (string.IsNullOrEmpty(norm) || PunctOnlyRe.IsMatch(norm)) continue;

                if (HasCyrillic(norm))
                {
                    if (RuToIdx.TryGetValue(norm, out var ri))
                        AddVote(k, ri, 1.2);
                    continue;
                }

                if (ExactToIdx.TryGetValue(norm, out var ei) || FlatIdx.TryGetValue(Flat(norm), out ei))
                {
                    AddVote(k, ei, 1.2);
                    continue;
                }

                var qToks = toks[k];
                if (qToks.Count == 0) continue;

                var candPostings = new List<List<int>>();
                foreach (var t in qToks)
                {
                    if (t.Length < 3 || StopWords.Contains(t)) continue;
                    if (invertedIndex.TryGetValue(t, out var postings) && postings.Count <= 2000)
                        candPostings.Add(postings);
                }
                candPostings.Sort((a, b) => a.Count.CompareTo(b.Count));

                var counts = new Dictionary<int, int>();
                int take = Math.Min(5, candPostings.Count);
                for (int ti = 0; ti < take; ti++)
                    foreach (var idx in candPostings[ti])
                        counts[idx] = counts.TryGetValue(idx, out var c) ? c + 1 : 1;

                int best1 = -1, best2 = -1;
                double s1 = 0.0, s2 = 0.0;
                foreach (var kv in counts)
                {
                    double sim = Similarity(qToks, Story[kv.Key].Tokens);
                    if (sim > s1) { s2 = s1; best2 = best1; s1 = sim; best1 = kv.Key; }
                    else if (sim > s2) { s2 = sim; best2 = kv.Key; }
                }
                double minVoteSim = nonStopCounts[k] <= 1 ? 0.55 : 0.28;
                if (best1 >= 0 && s1 >= minVoteSim) AddVote(k, best1, s1);
                if (best2 >= 0 && s2 >= Math.Max(minVoteSim, 0.32)) AddVote(k, best2, s2 * 0.7);
            }

            // Step 2: Coarse band aggregation handles deduplication drift across long episodes
            int bestD = int.MinValue;
            double bestBandScore = 0.0;
            int bestBandHits = 0;
            int bandRadius = Math.Clamp(n / 4, 6, 32);
            var hitUnion = new HashSet<int>();
            foreach (var kv in deltaScore)
            {
                double bScore = 0.0;
                hitUnion.Clear();
                for (int off = -bandRadius; off <= bandRadius; off++)
                {
                    if (deltaScore.TryGetValue(kv.Key + off, out var sc)) bScore += sc;
                    if (deltaHits.TryGetValue(kv.Key + off, out var hs))
                        foreach (var li in hs) hitUnion.Add(li);
                }
                if (bScore > bestBandScore)
                {
                    bestBandScore = bScore;
                    bestD = kv.Key;
                    bestBandHits = hitUnion.Count;
                }
            }

            int minRequiredHits = n <= 4 ? 1 : Math.Clamp(n / 20, 2, 6);
            if (bestD == int.MinValue || bestBandHits < minRequiredHits || (bestBandHits == 1 && bestBandScore < 0.60))
                return results;

            winningDelta = bestD;

            // Step 3: Multi-candidate monotonic DP with generous drift margin
            int margin = Math.Max(24, n / 3);
            int winStart = Math.Max(0, bestD - margin);
            int winEnd = Math.Min(Story.Length - 1, bestD + n + margin);
            if (winEnd < winStart) return results;

            var candsS = new int[n][];
            var candsSim = new double[n][];
            var tmpPairs = new List<(double Sim, int S)>();

            for (int k = 0; k < n; k++)
            {
                var norm = norms[k];
                if (string.IsNullOrEmpty(norm) || PunctOnlyRe.IsMatch(norm))
                {
                    candsS[k] = Array.Empty<int>();
                    candsSim[k] = Array.Empty<double>();
                    continue;
                }

                bool isRu = HasCyrillic(norm);
                int lo = Math.Max(winStart, bestD + k - margin);
                int hi = Math.Min(winEnd, bestD + k + margin);
                double minSim = nonStopCounts[k] <= 1 ? 0.55 : 0.22;
                tmpPairs.Clear();

                for (int s = lo; s <= hi; s++)
                {
                    double sim;
                    if (isRu)
                        sim = (RuToIdx.TryGetValue(norm, out var ri) && ri == s) ? 1.0 : 0.0;
                    else if ((ExactToIdx.TryGetValue(norm, out var ei) || FlatIdx.TryGetValue(Flat(norm), out ei)) && ei == s)
                        sim = 1.0;
                    else if (toks[k].Count > 0)
                        sim = Similarity(toks[k], Story[s].Tokens);
                    else
                        sim = 0.0;

                    if (sim >= minSim) tmpPairs.Add((sim, s));
                }

                if (tmpPairs.Count == 0)
                {
                    candsS[k] = Array.Empty<int>();
                    candsSim[k] = Array.Empty<double>();
                }
                else
                {
                    tmpPairs.Sort((a, b) => b.Sim.CompareTo(a.Sim));
                    int keep = Math.Min(4, tmpPairs.Count);
                    candsS[k] = new int[keep];
                    candsSim[k] = new double[keep];
                    for (int i = 0; i < keep; i++)
                    {
                        candsS[k][i] = tmpPairs[i].S;
                        candsSim[k][i] = tmpPairs[i].Sim;
                    }
                }
            }

            var dpScore = new double[n][];
            var dpPrevK = new int[n][];
            var dpPrevC = new int[n][];
            for (int k = 0; k < n; k++)
            {
                int m = candsS[k].Length;
                dpScore[k] = new double[m];
                dpPrevK[k] = new int[m];
                dpPrevC[k] = new int[m];
                for (int i = 0; i < m; i++) { dpPrevK[k][i] = -1; dpPrevC[k][i] = -1; }
            }

            for (int k = 0; k < n; k++)
            {
                int m = candsS[k].Length;
                if (m == 0) continue;
                int pStop = Math.Max(-1, k - 35);
                for (int ci = 0; ci < m; ci++)
                {
                    int s = candsS[k][ci];
                    double sm = candsSim[k][ci];
                    double bestPrev = 0.0;
                    int bestPK = -1, bestPC = -1;
                    for (int p = k - 1; p > pStop; p--)
                    {
                        int pm = candsS[p].Length;
                        for (int pi = 0; pi < pm; pi++)
                        {
                            int ps = candsS[p][pi];
                            if (ps < s)
                            {
                                int dk = k - p;
                                int ds = s - ps;
                                double pen = ds <= dk ? (dk - ds) * 0.035 : (ds - dk) * 0.12;
                                double bonus = (dk == ds && dk <= 4) ? 0.10 : (Math.Abs(dk - ds) == 1 && dk <= 5 ? 0.05 : 0.0);
                                double cand = dpScore[p][pi] + bonus - pen;
                                if (cand > bestPrev)
                                {
                                    bestPrev = cand;
                                    bestPK = p;
                                    bestPC = pi;
                                }
                            }
                        }
                    }
                    dpScore[k][ci] = bestPrev + sm;
                    dpPrevK[k][ci] = bestPK;
                    dpPrevC[k][ci] = bestPC;
                }
            }

            int endK = -1, endC = -1;
            double maxChain = 0.0;
            for (int k = 0; k < n; k++)
            {
                for (int ci = 0; ci < candsS[k].Length; ci++)
                {
                    if (dpScore[k][ci] > maxChain)
                    {
                        maxChain = dpScore[k][ci];
                        endK = k;
                        endC = ci;
                    }
                }
            }
            if (endK < 0) return results;

            var lineAnchors = new List<(int K, int S)>();
            for (int ck = endK, cc = endC; ck >= 0 && cc >= 0;)
            {
                lineAnchors.Add((ck, candsS[ck][cc]));
                int nk = dpPrevK[ck][cc];
                int nc = dpPrevC[ck][cc];
                ck = nk;
                cc = nc;
            }
            lineAnchors.Reverse();
            if (lineAnchors.Count == 0) return results;

            var assigned = new int[n];
            for (int i = 0; i < n; i++) assigned[i] = -1;

            foreach (var (k, s) in lineAnchors)
            {
                assigned[k] = s;
                anchorCount++;
            }

            bool IsExactOrPunct(int k)
            {
                var nm = norms[k];
                if (string.IsNullOrEmpty(nm) || PunctOnlyRe.IsMatch(nm)) return true;
                var raw = rawLines[k] ?? "";
                if (ExactLines.ContainsKey(raw) || ExactLines.ContainsKey(nm)) return true;
                if (nm.Length >= 4 && nm[0] == '(' && nm[^1] == ')' && ExactLines.ContainsKey(nm.Substring(1, nm.Length - 2).Trim()))
                    return true;
                if (UserOnlyRe.IsMatch(nm)) return true;
                return false;
            }

            var simMemo = new Dictionary<long, double>();
            var qContent = new int[n];
            for (int k = 0; k < n; k++)
            {
                int c = 0;
                if (toks[k] != null) foreach (var t in toks[k]) if (t.Length >= 3 && !StopWords.Contains(t)) c++;
                qContent[k] = c;
            }
            double SimAt(int k, int s)
            {
                if (s < 0 || s >= Story.Length) return 0;
                var nm = norms[k];
                if (string.IsNullOrEmpty(nm) || PunctOnlyRe.IsMatch(nm)) return 0;
                long key = (long)k * 100000000L + s;
                if (simMemo.TryGetValue(key, out var v)) return v;
                if (HasCyrillic(nm)) v = RuToIdx.TryGetValue(nm, out var ri) && ri == s ? 1.0 : 0.0;
                else if ((ExactToIdx.TryGetValue(nm, out var ei) || FlatIdx.TryGetValue(Flat(nm), out ei)) && ei == s) v = 1.0;
                else v = toks[k] != null && toks[k].Count > 0 ? Similarity(toks[k], Story[s].Tokens) : 0.0;
                simMemo[key] = v;
                return v;
            }
            bool Short(int k) => qContent[k] <= 1;

            int localFilled = 0;
            // Global alignment (Needleman-Wunsch) of lines ks to story range [sLo, sHi].
            // The pack is a JA->text dictionary: a repeated JA line exists only once, so the official scene
            // usually has a few MORE lines than the pack block. Order is kept; similarity decides where skips go.
            // mode: 0 = both ends fixed, 1 = tail (free end), -1 = head (free start)
            void AlignRange(List<int> ks, int sLo, int sHi, int mode)
            {
                int L = ks.Count;
                sLo = Math.Max(0, sLo);
                sHi = Math.Min(Story.Length - 1, sHi);
                int M = sHi - sLo + 1;
                if (L == 0 || M <= 0) return;
                const double GAP = -0.22;
                var dp = new double[L + 1, M + 1];
                var mv = new byte[L + 1, M + 1];
                for (int i = 1; i <= L; i++) { dp[i, 0] = dp[i - 1, 0] + GAP; mv[i, 0] = 1; }
                for (int j = 1; j <= M; j++) { dp[0, j] = mode == -1 ? 0 : dp[0, j - 1] + GAP; mv[0, j] = 2; }
                double Sc(int k, int s)
                {
                    var v = SimAt(k, s);
                    return Short(k) ? (v >= 0.55 ? v : 0.02) : v - 0.04;
                }
                for (int i = 1; i <= L; i++)
                    for (int j = 1; j <= M; j++)
                    {
                        double sk2 = (mode == 1 && i == L) ? 0 : GAP;
                        double best = dp[i - 1, j - 1] + Sc(ks[i - 1], sLo + j - 1); byte bm = 0;
                        if (dp[i - 1, j] + GAP > best) { best = dp[i - 1, j] + GAP; bm = 1; }
                        if (dp[i, j - 1] + sk2 > best) { best = dp[i, j - 1] + sk2; bm = 2; }
                        dp[i, j] = best; mv[i, j] = bm;
                    }
                var pairs = new List<(int K, int S, double V)>();
                for (int i = L, j = M; i > 0 && j > 0;)
                {
                    var bm = mv[i, j];
                    if (bm == 0) { pairs.Add((ks[i - 1], sLo + j - 1, SimAt(ks[i - 1], sLo + j - 1))); i--; j--; }
                    else if (bm == 1) i--;
                    else j--;
                }
                pairs.Reverse();
                if (pairs.Count == 0) return;
                int diff = Math.Abs(L - M);
                bool close = mode != 0 || diff <= Math.Max(2, (int)Math.Ceiling(L * 0.25));
                int verified = 0;
                foreach (var p in pairs) if (p.V >= 0.15) verified++;
                double ratio = (double)verified / pairs.Count;
                int lo = 0, hi = pairs.Count - 1;
                bool Ok((int K, int S, double V) p) => p.V >= (Short(p.K) ? 0.55 : 0.15);
                if (mode == 1)
                {
                    int last = -1;
                    for (int i = 0; i < pairs.Count; i++) if (Ok(pairs[i])) last = i;
                    hi = last >= 0 ? Math.Min(pairs.Count - 1, last + 1) : Math.Min(pairs.Count - 1, 1);
                }
                else if (mode == -1)
                {
                    int first = pairs.Count;
                    for (int i = pairs.Count - 1; i >= 0; i--) if (Ok(pairs[i])) first = i;
                    lo = first < pairs.Count ? Math.Max(0, first - 1) : Math.Max(0, pairs.Count - 2);
                }
                for (int i = lo; i <= hi; i++)
                {
                    var p = pairs[i];
                    bool good = p.V >= (Short(p.K) ? 0.55 : 0.12);
                    if (good || (close && ratio >= 0.25) || (close && pairs.Count <= 3))
                    {
                        assigned[p.K] = p.S;
                        localFilled++;
                    }
                }
            }

            for (int a = 0; a < lineAnchors.Count - 1; a++)
            {
                int k1 = lineAnchors[a].K, s1 = lineAnchors[a].S;
                int k2 = lineAnchors[a + 1].K, s2 = lineAnchors[a + 1].S;
                int dk = k2 - k1, ds = s2 - s1;
                if (dk <= 1 || ds <= 1) continue;
                var remK = new List<int>();
                for (int k = k1 + 1; k < k2; k++)
                    if (!IsExactOrPunct(k)) remK.Add(k);
                if (remK.Count == 0) continue;
                if (dk == ds && remK.Count == dk - 1)
                {
                    for (int k = k1 + 1; k < k2; k++) { assigned[k] = s1 + (k - k1); localFilled++; }
                }
                else if (remK.Count == ds - 1)
                {
                    for (int r = 0; r < remK.Count; r++) { assigned[remK[r]] = s1 + 1 + r; localFilled++; }
                }
                else AlignRange(remK, s1 + 1, s2 - 1, 0);
            }

            var headK = new List<int>();
            for (int k = 0; k < lineAnchors[0].K; k++) if (!IsExactOrPunct(k)) headK.Add(k);
            if (headK.Count > 0) AlignRange(headK, lineAnchors[0].S - headK.Count - 3, lineAnchors[0].S - 1, -1);
            var tailK = new List<int>();
            for (int k = lineAnchors[^1].K + 1; k < n; k++) if (!IsExactOrPunct(k)) tailK.Add(k);
            if (tailK.Count > 0) AlignRange(tailK, lineAnchors[^1].S + 1, lineAnchors[^1].S + tailK.Count + 3, 1);

            // Repeated lines (deduplicated in the pack): reuse the translation of the same / very similar line of this scene.
            for (int k = 0; k < n; k++)
            {
                if (assigned[k] >= 0 || IsExactOrPunct(k)) continue;
                var nm = norms[k];
                if (string.IsNullOrEmpty(nm) || HasCyrillic(nm)) continue;
                int best = -1; double bestV = 0;
                for (int k2 = 0; k2 < n; k2++)
                {
                    if (k2 == k || assigned[k2] < 0) continue;
                    if (norms[k2] == nm) { best = k2; bestV = 1; break; }
                    if (Short(k) || toks[k] == null || toks[k2] == null) continue;
                    var v = Similarity(toks[k], toks[k2]);
                    if (v > bestV) { bestV = v; best = k2; }
                }
                if (best >= 0 && bestV >= 0.5) { assigned[k] = assigned[best]; localFilled++; }
            }
            gapFilledCount += localFilled;

            for (int k = 0; k < n; k++)
            {
                int s = assigned[k];
                if (s >= 0 && s < Story.Length)
                {
                    var ru = Story[s].Ru;
                    results[k] = ru;
                    if (!string.IsNullOrEmpty(norms[k]) && !HasCyrillic(norms[k]) && qContent[k] >= 3)
                        alignedCache[norms[k]] = ru;
                    cursor = s;
                }
            }
        }

        return results;
    }
}

internal static class RuTypography
{
    static readonly Regex TagStripRe = new(@"<[^>]+>", RegexOptions.Compiled);
    static readonly Regex MidSentenceNlRe = new(@"(?<=[а-яёА-ЯЁ,»\)])\s*\n\s*(?=[а-яёА-ЯЁ«\(])", RegexOptions.Compiled);
    static readonly Regex MultiNlSpaceRe = new(@"\s*\n\s*", RegexOptions.Compiled);

    /// <summary>
    /// Replaces word-internal ASCII '-' with U+2011 (Non-Breaking Hyphen) and ' —' with '\u00A0—'
    /// strictly outside RichText &lt;...&gt; tags so TextMeshPro never splits hyphenated words across lines.
    /// Returns the exact input reference when unchanged to avoid allocations or OnEnable setter loops.
    /// </summary>
    internal static string ProtectHyphensAndDashes(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        if (s.IndexOf('-') < 0 && s.IndexOf(" —", StringComparison.Ordinal) < 0) return s;
        if (s[0] == '{' && s.Contains("\"Performances\"", StringComparison.Ordinal)) return s;

        char[] buf = null;
        int n = s.Length;
        bool inTag = false;
        for (int i = 0; i < n; i++)
        {
            char c = s[i];
            if (c == '<' && !inTag && s.IndexOf('>', i + 1) > i)
            {
                inTag = true;
                continue;
            }
            if (c == '>' && inTag)
            {
                inTag = false;
                continue;
            }
            if (inTag) continue;

            if (c == '-' && i > 0 && i + 1 < n && char.IsLetterOrDigit(s[i - 1]) && char.IsLetterOrDigit(s[i + 1]))
            {
                buf ??= s.ToCharArray();
                buf[i] = '\u2011';
            }
            else if (c == ' ' && i + 1 < n && s[i + 1] == '—')
            {
                buf ??= s.ToCharArray();
                buf[i] = '\u00A0';
            }
        }
        return buf != null ? new string(buf) : s;
    }

    static bool EndsWithSentenceStop(string vis)
    {
        if (string.IsNullOrEmpty(vis)) return false;
        char last = vis[^1];
        return last is '.' or '!' or '?' or '…' or '»' or '"' or ')';
    }

    /// <summary>
    /// Reflows Japanese manual ~26-kanji line breaks for Russian word-wrapped Scenario dialogue boxes,
    /// eliminating single-word middle orphan lines (e.g. "Права на\nздешнюю\nруду...") and 4-line overflows.
    /// </summary>
    internal static string FormatScenarioLine(string ru, bool stripAll)
    {
        if (string.IsNullOrEmpty(ru)) return ru;
        if (ru.IndexOf('\r') >= 0) ru = ru.Replace("\r\n", "\n").Replace('\r', '\n');

        if (ru.IndexOf('\n') >= 0)
        {
            if (stripAll)
            {
                ru = MultiNlSpaceRe.Replace(ru, " ").Trim();
            }
            else
            {
                var parts = ru.Split('\n');
                bool keepBreak = false;
                if (parts.Length == 2)
                {
                    var p0 = parts[0].Trim();
                    var p1 = parts[1].Trim();
                    var v0 = TagStripRe.Replace(p0, "");
                    var v1 = TagStripRe.Replace(p1, "");
                    if (v0.Length is >= 1 and <= 48 && v1.Length <= 58 && EndsWithSentenceStop(v0))
                    {
                        ru = p0 + "\n" + p1;
                        keepBreak = true;
                    }
                }
                if (!keepBreak)
                {
                    var clean = new List<string>(parts.Length);
                    for (int i = 0; i < parts.Length; i++)
                    {
                        var p = parts[i].Trim();
                        if (p.Length > 0) clean.Add(p);
                    }
                    ru = string.Join(" ", clean);
                }
            }
        }
        return ProtectHyphensAndDashes(ru);
    }

    internal static string ReflowUiProseAndProtect(string s)
    {
        if (string.IsNullOrEmpty(s) || s[0] == '{') return s;
        if (s.IndexOf('\n') >= 0 && s.Length > 34)
        {
            bool structured = s.Contains("<size=", StringComparison.OrdinalIgnoreCase)
                || s.Contains("<align=", StringComparison.OrdinalIgnoreCase)
                || s.IndexOf('[') >= 0
                || s.IndexOf('•') >= 0
                || s.IndexOf('※') >= 0
                || s.IndexOf('◆') >= 0;

            if (!structured)
            {
                int colonLines = 0;
                var lines = s.Split('\n');
                for (int i = 0; i < lines.Length; i++)
                    if (lines[i].IndexOf(':') >= 0) colonLines++;

                if (colonLines < 2)
                {
                    s = MidSentenceNlRe.Replace(s, " ");
                    if (s.IndexOf('\n') >= 0 && s.IndexOf('<') < 0 && colonLines == 0)
                    {
                        var segs = s.Split('\n');
                        bool anyTooWide = false;
                        for (int i = 0; i < segs.Length - 1; i++)
                            if (segs[i].Trim().Length > 46) { anyTooWide = true; break; }
                        if (anyTooWide)
                        {
                            var clean = new List<string>(segs.Length);
                            for (int i = 0; i < segs.Length; i++)
                            {
                                var p = segs[i].Trim();
                                if (p.Length > 0) clean.Add(p);
                            }
                            s = string.Join(" ", clean);
                        }
                    }
                }
            }
        }
        return ProtectHyphensAndDashes(s);
    }
}
