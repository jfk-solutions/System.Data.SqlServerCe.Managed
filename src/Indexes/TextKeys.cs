namespace System.Data.SqlServerCe;

internal enum TextSort : byte
{
    Fallback, Standard, French, CyrillicShortI, Ukrainian, Swedish, Danish, Norwegian, Icelandic,
    CaseSensitive = 128
}

internal sealed partial class Sdf
{
    // CE 4 uses a separate accent level after the primary weights. Avoid
    // platform collation APIs whose bytes depend on OS and ICU versions.
    static readonly Dictionary<char, (string Letters, byte Accent)> Latin = LatinLetters();

    static Dictionary<char, (string, byte)> LatinLetters()
    {
        var letters = new Dictionary<char, (string, byte)>();
        void Add(string chars, string bases, byte accent)
        {
            for (int i = 0; i < chars.Length; i++)
                letters.Add(chars[i], (bases[i].ToString(), accent));
        }
        Add("ªº", "AO", 3);
        Add("ıĸ", "IK", 4);
        Add("ÁáĆćÉéÍíĹĺŃńÓóŔŕŚśÚúÝýŹź", "AACCEEIILLNNOORRSSUUYYZZ", 14);
        Add("ÀàÈèÌìÒòÙù", "AAEEIIOOUU", 15);
        Add("ĊċĖėĠġİŻż", "CCEEGGIZZ", 16);
        Add("Ŀŀ", "LL", 17);
        Add("ÂâĈĉÊêĜĝĤĥÎîĴĵÔôŜŝÛûŴŵŶŷ", "AACCEEGGHHIIJJOOSSUUWWYY", 18);
        Add("ÄäËëÏïÖöÜüŸÿ", "AAEEIIOOUUYY", 19);
        Add("ČčĎďĚěĽľŇňŘřŠšŤťŽž", "CCDDEELLNNRRSSTTZZ", 20);
        Add("ĂăĔĕĞğĬĭŎŏŬŭ", "AAEEGGIIOOUU", 21);
        Add("ĀāĒēĪīŌōŪū", "AAEEIIOOUU", 23);
        Add("ÃãĨĩÑñÕõŨũ", "AAIINNOOUU", 25);
        Add("ÅåŮů", "AAUU", 26);
        Add("ĄąĘęĮįŲų", "AAEEIIUU", 27);
        Add("ÇçĢģĶķĻļŅņŖŗŞşŢţ", "CCGGKKLLNNRRSSTT", 28);
        Add("ŐőŰű", "OOUU", 29);
        Add("ĐđĦħ", "DDHH", 30);
        Add("Łł", "LL", 31);
        Add("Øø", "OO", 33);
        Add("ŉ", "N", 72);
        Add("Ðð", "DD", 104);
        foreach (var (pair, expansion) in new[] { ("Ææ", "AE"), ("ßẞ", "SS"), ("Þþ", "TH"),
                     ("Ĳĳ", "IJ"), ("Œœ", "OE") })
            foreach (char ch in pair) letters.Add(ch, (expansion, 2));
        return letters;
    }

    static int Accent(char ch) => ch switch
    {
        '\u0300' => 15, '\u0301' => 14, '\u0302' => 18, '\u0303' => 25, '\u0304' => 23,
        '\u0306' => 21, '\u0307' => 16, '\u0308' => 19, '\u030a' => 26, '\u030b' => 29,
        '\u030c' => 20, '\u0327' => 28, '\u0328' => 27, _ => 0
    };

    static ushort Primary(char ch)
    {
        // CE 4 primary weights in printable ASCII order, with lowercase folded to uppercase.
        ReadOnlySpan<ushort> weights = [
            0x0702, 0x071c, 0x071d, 0x071f, 0x0721, 0x0723, 0x0725, 0x0680,
            0x0727, 0x072a, 0x072d, 0x0803, 0x072f, 0x0682, 0x0733, 0x0735,
            0x0d03, 0x0d1a, 0x0d1c, 0x0d1e, 0x0d20, 0x0d22, 0x0d24, 0x0d26,
            0x0d28, 0x0d2a, 0x0737, 0x073a, 0x080e, 0x0812, 0x0814, 0x073c,
            0x073e, 0x0e02, 0x0e09, 0x0e0a, 0x0e1a, 0x0e21, 0x0e23, 0x0e25,
            0x0e2c, 0x0e32, 0x0e35, 0x0e36, 0x0e48, 0x0e51, 0x0e70, 0x0e7c,
            0x0e7e, 0x0e89, 0x0e8a, 0x0e91, 0x0e99, 0x0e9f, 0x0ea2, 0x0ea4,
            0x0ea6, 0x0ea7, 0x0ea9, 0x073f, 0x0741, 0x0742, 0x0743, 0x0744,
            0x0748, 0x074a, 0x074c, 0x074e, 0x0750
        ];
        if (ch is >= ' ' and <= '~')
            return weights[ch >= '{' ? ch - '{' + 65 : char.ToUpperInvariant(ch) - ' '];
        ReadOnlySpan<ushort> symbols = [
            0x0704, 0x0751, 0x0797, 0x0798, 0x0799, 0x079a, 0x0752, 0x0a06,
            0x0753, 0x0a07, 0, 0x0818, 0x0a08, 0, 0x0a09, 0x0754,
            0x0a0a, 0x0817, 0x0d1c, 0x0d1e, 0x0755, 0x0a0b, 0x0a0c, 0x0a0d,
            0x0756, 0x0d1a, 0, 0x081a, 0x0d0d, 0x0d11, 0x0d15, 0x0757
        ];
        return ch switch
        {
            >= '\u00a0' and <= '\u00bf' => symbols[ch - 160],
            '·' => 0x0a0d, '×' => 0x081c, '÷' => 0x081d, '€' => 0x07a9, 'Ŋ' or 'ŋ' => 0x0e74,
            'Ŧ' or 'ŧ' => 0x0e9e, 'ſ' => 0x0e96, _ => 0
        };
    }

    // Nordic letters with their own primary weights can also be spelled
    // using a base letter followed immediately by a combining mark.
    static (int Weight, int Accent) Nordic(TextSort sort, string text, ref int index)
    {
        char ch = text[index];
        bool aa = sort is TextSort.Danish or TextSort.Norwegian;
        if (ch <= 'z' && index + 1 < text.Length)
        {
            char next = text[index + 1];
            // AA, Aa and aa contract to a variant of Å. Mixed aA stays separate.
            if (aa && (ch == 'A' && next is 'A' or 'a' || ch == 'a' && next == 'a'))
            {
                index++;
                return (0xb1, 3);
            }
            char composed = (ch, next) switch
            {
                ('A' or 'a', '\u030a') => 'Å', ('A' or 'a', '\u0308') => 'Ä',
                ('O' or 'o', '\u0308') => 'Ö', ('U' or 'u', '\u0308') => 'Ü',
                ('O' or 'o', '\u030b') => 'Ő', ('U' or 'u', '\u030b') => 'Ű',
                ('A' or 'a', '\u0301') => 'Á', ('E' or 'e', '\u0301') => 'É',
                ('I' or 'i', '\u0301') => 'Í', ('O' or 'o', '\u0301') => 'Ó',
                ('U' or 'u', '\u0301') => 'Ú', ('Y' or 'y', '\u0301') => 'Ý',
                _ => '\0'
            };
            if (composed == 0) return default;
            ch = composed;
            index++;
        }
        if (sort == TextSort.Icelandic)
            return ch switch
            {
                'Á' or 'á' => (0x04, 2), 'Ð' or 'ð' => (0x1b, 2), 'É' or 'é' => (0x22, 2),
                'Í' or 'í' => (0x33, 2), 'Ó' or 'ó' => (0x7d, 2), 'Ú' or 'ú' => (0xa0, 2),
                'Ý' or 'ý' => (0xa8, 2), 'Þ' or 'þ' => (0xab, 2), 'Æ' or 'æ' => (0xac, 2),
                'Ö' or 'ö' => (0xad, 2), 'Ø' or 'ø' => (0xad, 30), _ => default
            };
        return ch switch
        {
            'Ü' or 'ü' => (0xa7, 123), 'Ű' or 'ű' => (0xa7, 27),
            'Æ' or 'æ' when aa => (0xac, 2),
            'Å' or 'å' => aa ? (0xb1, 2) : (0xad, 2),
            'Ä' or 'ä' => aa ? (0xac, 19) : (0xaf, 2),
            'Ö' or 'ö' => aa ? (0xae, 19) : (0xb0, 2),
            'Ø' or 'ø' => aa ? (0xae, 2) : (0xb0, 30),
            'Ő' or 'ő' => aa ? (0xae, 27) : (0xb0, 27),
            _ => default
        };
    }

    internal static int CompareText(string left, string right, TextSort collation)
    {
        left = left.TrimEnd(' ');
        right = right.TrimEnd(' ');
        if (left == right) return 0;
        bool sensitive = (collation & TextSort.CaseSensitive) != 0;
        var sort = collation & ~TextSort.CaseSensitive;
        if (collation != TextSort.Fallback)
        {
            // Avoid allocating two keys on every comparison in ASCII joins and sorts.
            if (sort is not (TextSort.Danish or TextSort.Norwegian) &&
                !left.AsSpan().ContainsAnyExceptInRange(' ', '~') &&
                !right.AsSpan().ContainsAnyExceptInRange(' ', '~'))
            {
                for (int i = 0; i < Math.Min(left.Length, right.Length); i++)
                {
                    int order = Primary(left[i]) - Primary(right[i]);
                    if (order != 0) return order;
                }
                // Case breaks ties only after comparing every primary weight.
                // CE puts ASCII lowercase first, opposite to ordinal order.
                if (sensitive && left.Length == right.Length) return string.CompareOrdinal(right, left);
                return left.Length.CompareTo(right.Length);
            }
            var a = TextKey(left, collation);
            var b = TextKey(right, collation);
            if (a != null && b != null) return a.AsSpan().SequenceCompareTo(b);
            // Keep the fallback domain separate so ordering remains transitive
            // and equality agrees with hash-based grouping.
            if (a != null || b != null) return a == null ? 1 : -1;
        }
        return sensitive ? string.CompareOrdinal(left, right) : StringComparer.OrdinalIgnoreCase.Compare(left, right);
    }

    internal static byte[]? TextKey(string text, TextSort collation, bool prefix = false)
    {
        text = text.TrimEnd(' ');
        if (text.Length == 0) return prefix ? [0x45] : [0x45, 0x70];
        var key = new List<byte>(text.Length * 2 + 7) { 0x45, 0x71 };
        bool sensitive = !prefix && (collation & TextSort.CaseSensitive) != 0;
        collation &= ~TextSort.CaseSensitive;
        List<byte>? cases = null;
        // The tertiary level carries one weight per primary, so an expansion
        // such as Æ contributes two capitals. Omit trailing default weights.
        void RecordCase(char ch, int width = 1, bool doubleA = false)
        {
            byte weight = ch switch
            {
                'ς' => 0x0a,
                'ª' or 'º' or '¹' or '²' or '³' => 0x0e,
                'ĸ' when collation == TextSort.Danish => 0x1a,
                'A' when doubleA => 0x1a,
                _ => char.IsUpper(ch) ? (byte)0x12 : (byte)2
            };
            if (weight == 2) return;
            cases ??= [];
            int position = (key.Count - 2) / 2 - width;
            while (cases.Count < position) cases.Add(2);
            for (int j = 0; j < width; j++) cases.Add(weight);
        }
        List<byte>? accents = null;
        void RecordAccent(int accent)
        {
            if (prefix || accent == 2) return;
            accents ??= [];
            int position = (key.Count - 2) / 2 - 1;
            while (accents.Count <= position) accents.Add(2);
            accents[position] = checked((byte)(accents[position] + accent - 2));
        }
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (collation is TextSort.Swedish or TextSort.Danish or TextSort.Norwegian or TextSort.Icelandic)
            {
                int end = i;
                var nordic = Nordic(collation, text, ref end);
                if (nordic.Weight != 0)
                {
                    key.Add(0x0e);
                    key.Add((byte)nordic.Weight);
                    if (sensitive) RecordCase(ch, doubleA: end > i && text[end] == 'A');
                    RecordAccent(nordic.Accent);
                    i = end;
                    continue;
                }
                if (collation == TextSort.Danish && ch == 'ĸ')
                {
                    key.Add(0x0e);
                    key.Add(0x89);
                    if (sensitive) RecordCase(ch);
                    continue;
                }
            }
            if (ch > '~')
            {
                if (collation == TextSort.Fallback) return null;
                if (ch == '\u00ad') continue;
                if (ch is >= 'Ά' and <= 'ώ' && ch != '·')
                {
                    // Monotonic Greek. Final sigma shares the ordinary sigma weight.
                    char letter = ch switch
                    {
                        'Ά' or 'ά' => 'Α', 'Έ' or 'έ' => 'Ε', 'Ή' or 'ή' => 'Η',
                        'Ί' or 'ί' or 'Ϊ' or 'ϊ' or 'ΐ' => 'Ι', 'Ό' or 'ό' => 'Ο',
                        'Ύ' or 'ύ' or 'Ϋ' or 'ϋ' or 'ΰ' => 'Υ', 'Ώ' or 'ώ' => 'Ω',
                        'ς' => 'Σ', >= 'α' and <= 'ω' => (char)(ch - 32), _ => ch
                    };
                    if (letter is < 'Α' or > 'Ω' or '\u03a2') return null;
                    key.Add(0x0f);
                    key.Add((byte)(2 * (letter - 'Α' + 1 + (letter is >= 'Ν' and <= 'Ρ' ? 1 : 0))));
                    if (sensitive) RecordCase(ch);
                    RecordAccent(ch switch
                    {
                        'ΐ' or 'ΰ' => 31, 'Ϊ' or 'ϊ' or 'Ϋ' or 'ϋ' => 19,
                        >= 'Α' and <= 'Ω' or >= 'α' and <= 'ω' => 2, _ => 14
                    });
                    continue;
                }
                if (ch is >= '\u0400' and <= '\u045f')
                {
                    // The lower-case Cyrillic blocks are reversed.
                    ReadOnlySpan<byte> primary = [
                        0x14, 0x14, 0x11, 0x0a, 0x19, 0x20, 0x26, 0x26,
                        0x2c, 0x34, 0x44, 0x5d, 0x2e, 0x22, 0x63, 0x81,
                        0x02, 0x06, 0x08, 0x0a, 0x0f, 0x14, 0x1b, 0x1e,
                        0x22, 0x22, 0x2e, 0x32, 0x38, 0x3a, 0x48, 0x4f,
                        0x51, 0x53, 0x57, 0x63, 0x6c, 0x6f, 0x75, 0x78,
                        0x84, 0x87, 0x8a, 0x8d, 0x96, 0x9c, 0xa2, 0xa5
                    ];
                    int index = ch - (ch >= '\u0450' ? 0x450 : ch >= '\u0430' ? 0x420 : 0x400);
                    key.Add(0x10);
                    // In these collations Й is a separate letter, including
                    // the adjacent И + breve spelling. Ukrainian also splits Ї.
                    if (collation is TextSort.CyrillicShortI or TextSort.Ukrainian)
                    {
                        bool ukrainian = collation == TextSort.Ukrainian;
                        if (i + 1 < text.Length && (index == 24 && text[i + 1] == '\u0306' ||
                            ukrainian && index == 6 && text[i + 1] == '\u0308'))
                        {
                            index++;
                            i++;
                        }
                        if (index == 25 || ukrainian && index is 7 or 44)
                        {
                            key.Add(index switch { 25 => 0x2a, 7 => 0x28, _ => 0x89 });
                            if (sensitive) RecordCase(ch);
                            continue;
                        }
                    }
                    key.Add(primary[index]);
                    if (sensitive) RecordCase(ch);
                    RecordAccent(index switch
                    {
                        0 or 13 => 15, 1 or 7 => 19, 3 or 12 => 14, 14 or 25 => 21, _ => 2
                    });
                    continue;
                }
                if (Latin.TryGetValue(ch, out var item))
                {
                    foreach (char letter in item.Letters)
                    {
                        ushort w = Primary(letter);
                        key.Add((byte)(w >> 8));
                        key.Add((byte)w);
                    }
                    if (sensitive) RecordCase(ch, item.Letters.Length);
                    RecordAccent(item.Accent);
                    continue;
                }
                if (Accent(ch) is > 0 and var accent)
                {
                    if (key.Count == 2 || accents is { Count: > 0 } && accents[^1] > 255 - accent) return null;
                    RecordAccent(accent);
                    continue;
                }
            }
            ushort weight = Primary(ch);
            if (weight == 0) return null;
            key.Add((byte)(weight >> 8));
            key.Add((byte)weight);
            if (sensitive) RecordCase(ch);
            if (ch is 'Ŧ' or 'ŧ') RecordAccent(30);
        }
        if (prefix) return key.ToArray();
        key.Add(1);
        if (accents != null && collation == TextSort.French)
        {
            // French secondary weights run right to left. Expand the omitted
            // plain suffix before reversing, then trim the plain prefix.
            int letters = (key.Count - 3) / 2;
            for (int i = letters; i > accents.Count; i--) key.Add(2);
            int first = accents.FindIndex(weight => weight != 2);
            for (int i = accents.Count - 1; i >= first; i--) key.Add(accents[i]);
        }
        else if (accents != null) key.AddRange(accents);
        key.Add(1);
        if (cases != null) key.AddRange(cases);
        key.AddRange([1, 1, 0]);
        return key.ToArray();
    }
}
