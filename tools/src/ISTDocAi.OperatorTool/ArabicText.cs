using System.Globalization;
using System.Text;

namespace ISTDocAi.ReportPdf;

// The PDF library draws characters from left to right and does not join Arabic letters.
// Display() returns the same text with joined letters, in the order the eye reads it (left-to-right line).
public static class ArabicText
{
    // Letter -> its isolated, final, initial and medial shapes. Letters that never join the next one have two shapes.
    private static readonly Dictionary<char, List<char>> Shapes = LoadShapes();
    private const string Open = "([{<\u00ab", Close = ")]}>\u00bb";

    private static Dictionary<char, List<char>> LoadShapes()
    {
        var shapes = new Dictionary<char, List<char>>();
        // Unicode lists the shapes of every letter together, in that order; Persian and Urdu letters are in the second range.
        foreach (var (first, last) in new[] { ('\ufe80', '\ufef4'), ('\ufb50', '\ufbff') })
            for (var shape = first; shape <= last; shape++)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(shape) != UnicodeCategory.OtherLetter) continue;
                var letter = shape.ToString().Normalize(NormalizationForm.FormKC);
                if (letter.Length != 1) continue;
                if (!shapes.TryGetValue(letter[0], out var list)) shapes[letter[0]] = list = [];
                list.Add(shape);
            }
        return shapes;
    }

    /// <summary>Removes what a PDF line cannot show: direction marks, vowel marks, control characters and foreign scripts.</summary>
    public static string Printable(string text)
    {
        var result = new StringBuilder();
        // Composing first keeps accents that some computers store as separate marks.
        foreach (var c in new string(text.Select(c => char.IsSurrogate(c) ? '?' : c).ToArray()).Normalize())
        {
            var kind = CharUnicodeInfo.GetUnicodeCategory(c);
            if (kind is UnicodeCategory.Format or UnicodeCategory.NonSpacingMark) continue;
            if (kind is UnicodeCategory.Control or UnicodeCategory.SpaceSeparator or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) result.Append(' ');
            else result.Append(c <= '\u052f' || c is >= '\u0590' and <= '\u06ff' || c is >= '\u2010' and <= '\u2044' || c == '\u20ac' || Shapes.ContainsKey(c) ? c : '?');
        }
        return result.ToString().Trim();
    }

    public static string Display(string line)
    {
        if (!line.Any(IsRightToLeft)) return line;
        var text = Join(line);
        var levels = Levels(text);
        var characters = text.Select((c, i) => levels[i] == 1 ? Mirror(c) : c).ToArray();
        // Numbers inside Arabic keep their own order, so they are reversed twice.
        for (var level = 2; level >= 1; level--)
            for (var start = 0; start < text.Length; start++)
            {
                var end = start;
                while (end < text.Length && levels[end] >= level) end++;
                if (end > start) { Array.Reverse(characters, start, end - start); Array.Reverse(levels, start, end - start); }
                start = end;
            }
        return new string(characters);
    }

    private static bool IsRightToLeft(char c) => !char.IsDigit(c) && char.IsLetter(c) && c is >= '\u0590' and <= '\u08ff' or >= '\ufb1d' and <= '\ufdff' or >= '\ufe70' and <= '\ufeff';
    private static char Mirror(char c) => Open.IndexOf(c) is var i and >= 0 ? Close[i] : Close.IndexOf(c) is var j and >= 0 ? Open[j] : c;

    private static string Join(string text)
    {
        var result = new StringBuilder();
        bool JoinsNext(int i) => i >= 0 && i < text.Length && (text[i] == '\u0640' || Shapes.TryGetValue(text[i], out var s) && s.Count == 4);
        bool JoinsPrevious(int i) => i < text.Length && (text[i] == '\u0640' || Shapes.TryGetValue(text[i], out var s) && s.Count >= 2);
        for (var i = 0; i < text.Length; i++)
        {
            var before = JoinsNext(i - 1);
            // Lam followed by alef is always written as one shape.
            var alef = text[i] == '\u0644' && i + 1 < text.Length ? "\u0622\u0623\u0625\u0627".IndexOf(text[i + 1]) : -1;
            if (alef >= 0) { result.Append((char)('\ufef5' + alef * 2 + (before ? 1 : 0))); i++; continue; }
            if (!Shapes.TryGetValue(text[i], out var shapes)) { result.Append(text[i]); continue; }
            before &= shapes.Count >= 2;
            var after = shapes.Count == 4 && JoinsPrevious(i + 1);
            result.Append(shapes[(before, after) switch { (false, false) => 0, (true, false) => 1, (false, true) => 2, _ => 3 }]);
        }
        return result.ToString();
    }

    // The Unicode direction rules for one left-to-right line: 0 = Latin, 1 = Arabic, 2 = a number inside Arabic.
    private static int[] Levels(string text)
    {
        var levels = new int[text.Length];
        var last = 0;
        for (var i = 0; i < text.Length; i++)
            if (IsRightToLeft(text[i])) levels[i] = last = 1;
            else if (char.IsDigit(text[i])) levels[i] = last == 0 ? 0 : 2;
            else if (char.IsLetter(text[i])) levels[i] = last = 0;
            else levels[i] = -1;
        for (var i = 1; i + 1 < text.Length; i++)
            if (levels[i - 1] == 2 && levels[i + 1] == 2 && ".,:/".Contains(text[i])) levels[i] = 2;
        // A pair of brackets takes one direction, so "(1)" stays whole.
        var open = new Stack<int>();
        for (var i = 0; i < text.Length; i++)
        {
            if (levels[i] != -1) continue;
            if (Open.Contains(text[i])) open.Push(i);
            else if (open.Count > 0 && Close.IndexOf(text[i]) is var kind and >= 0 && text[open.Peek()] == Open[kind])
            {
                var start = open.Pop();
                var inside = levels[(start + 1)..i].Where(x => x >= 0).ToArray();
                if (inside.Length == 0) continue;
                var previous = levels[..start].LastOrDefault(x => x >= 0);
                levels[start] = levels[i] = inside.Contains(0) || previous == 0 ? 0 : 1;
            }
        }
        for (var i = 0; i < text.Length; i++)
        {
            if (levels[i] != -1) continue;
            var end = i;
            while (end < text.Length && levels[end] == -1) end++;
            var arabic = i > 0 && levels[i - 1] > 0 && end < text.Length && levels[end] > 0;
            while (i < end) levels[i++] = arabic ? 1 : 0;
            i--;
        }
        return levels;
    }
}
