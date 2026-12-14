namespace System.Data.SqlServerCe;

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
            '×' => 0x081c, '÷' => 0x081d, '€' => 0x07a9, 'Ŋ' or 'ŋ' => 0x0e74,
            'Ŧ' or 'ŧ' => 0x0e9e, 'ſ' => 0x0e96, _ => 0
        };
    }

    internal static int CompareText(string left, string right, bool latin)
    {
        left = left.TrimEnd(' ');
        right = right.TrimEnd(' ');
        if (left == right) return 0;
        if (latin)
        {
            // Avoid allocating two keys on every comparison in ASCII joins and sorts.
            if (!left.AsSpan().ContainsAnyExceptInRange(' ', '~') &&
                !right.AsSpan().ContainsAnyExceptInRange(' ', '~'))
            {
                for (int i = 0; i < Math.Min(left.Length, right.Length); i++)
                {
                    int order = Primary(left[i]) - Primary(right[i]);
                    if (order != 0) return order;
                }
                return left.Length.CompareTo(right.Length);
            }
            var a = TextKey(left, true);
            var b = TextKey(right, true);
            if (a != null && b != null) return a.AsSpan().SequenceCompareTo(b);
            // Keep the fallback domain separate so ordering remains transitive
            // and equality agrees with hash-based grouping.
            if (a != null || b != null) return a == null ? 1 : -1;
        }
        return StringComparer.OrdinalIgnoreCase.Compare(left, right);
    }

    internal static byte[]? TextKey(string text, bool latin, bool prefix = false)
    {
        text = text.TrimEnd(' ');
        if (text.Length == 0) return prefix ? [0x45] : [0x45, 0x70];
        var key = new List<byte>(text.Length * 2 + 7) { 0x45, 0x71 };
        List<byte>? accents = null;
        void RecordAccent(int accent)
        {
            if (prefix || accent == 2) return;
            accents ??= [];
            int position = (key.Count - 2) / 2 - 1;
            while (accents.Count <= position) accents.Add(2);
            accents[position] = checked((byte)(accents[position] + accent - 2));
        }
        foreach (char ch in text)
        {
            if (ch > '~')
            {
                if (!latin) return null;
                if (ch == '\u00ad') continue;
                if (Latin.TryGetValue(ch, out var item))
                {
                    foreach (char letter in item.Letters)
                    {
                        ushort w = Primary(letter);
                        key.Add((byte)(w >> 8));
                        key.Add((byte)w);
                    }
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
            if (ch is 'Ŧ' or 'ŧ') RecordAccent(30);
        }
        if (prefix) return key.ToArray();
        key.Add(1);
        if (accents != null) key.AddRange(accents);
        key.AddRange([1, 1, 1, 0]);
        return key.ToArray();
    }
}
