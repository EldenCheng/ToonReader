using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ToonReader;

/// <summary>从章节文件名/文件夹名里解析章号（通用即可，不追求所有命名都能解析）。
/// 支持"第X话/話/回/集/卷/册/章"、阿拉伯数字、中文数字（含单位）、
/// Chapter/Ch./Episode/Vol. 等常见英文写法；解析不到时退化为文件名中的第一个数字。</summary>
public static class NameParser
{
    /// <summary>解析结果：Number 用于排序，NumberLabel 是给进度提示看的原文标签（如"第12话"）。</summary>
    public readonly record struct ParsedChapterName(double? Number, string? NumberLabel, string BaseName);

    private const string NumberToken = @"(?:[0-9]+(?:\.[0-9]+)?|[〇零一二两三四五六七八九十百千]+)";

    private static readonly Regex ChapterChinese = new(
        @"第\s*(?<n>" + NumberToken + @")\s*(?<u>[话話回集章节節期])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex VolumeChinese = new(
        @"第\s*(?<n>" + NumberToken + @")\s*(?<u>[卷册冊部])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ChapterEnglish = new(
        @"(?<![A-Za-z])(?:chapter|ch\.?|episode|ep\.?|ep)\s*[#:：.-]?\s*(?<n>[0-9]+(?:\.[0-9]+)?)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex VolumeEnglish = new(
        @"(?<![A-Za-z])(?:volume|vol\.?|v)\s*\.?\s*[#:：.-]?\s*(?<n>[0-9]+(?:\.[0-9]+)?)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex SeasonEpisode = new(
        @"(?<![A-Za-z])s[0-9]{1,2}\s*e(?<n>[0-9]{1,4})(?![0-9])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex LooseNumber = new(
        @"(?<![0-9])(?<n>[0-9]{1,5}(?:\.[0-9]+)?)(?![0-9])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static ParsedChapterName Parse(string baseName)
    {
        if (string.IsNullOrWhiteSpace(baseName)) return new ParsedChapterName(null, null, baseName);
        string normalized = Normalize(baseName);

        // 1) "第X话" 优先于 "第X卷"：一本包里有 "第3卷 第12话" 时书名应是第12话
        if (TryMatch(ChapterChinese, normalized, out double n, out string label))
            return new ParsedChapterName(n, label, baseName);
        if (TryMatch(VolumeChinese, normalized, out n, out label))
            return new ParsedChapterName(n, label, baseName);
        if (TryMatch(ChapterEnglish, normalized, out n, out label))
            return new ParsedChapterName(n, label, baseName);
        if (TryMatch(VolumeEnglish, normalized, out n, out label))
            return new ParsedChapterName(n, label, baseName);
        if (TryMatch(SeasonEpisode, normalized, out n, out label))
            return new ParsedChapterName(n, label, baseName);

        // 2) 退路：文件名里的第一个独立数字（如 "001.cbz"）。只用于排序，不伪造"第X话"标签。
        var loose = LooseNumber.Match(normalized);
        if (loose.Success && double.TryParse(loose.Groups["n"].Value, NumberStyles.Float,
                CultureInfo.InvariantCulture, out double looseNumber))
            return new ParsedChapterName(looseNumber, null, baseName);

        return new ParsedChapterName(null, null, baseName);
    }

    private static bool TryMatch(Regex regex, string text, out double number, out string label)
    {
        number = 0;
        label = "";
        var m = regex.Match(text);
        if (!m.Success) return false;
        if (!TryParseToken(m.Groups["n"].Value, out number)) return false;
        label = Regex.Replace(m.Value, @"\s+", "");
        return true;
    }

    /// <summary>全角数字/字母折成半角，让匹配规则只处理一种写法；标题仍用原始字符串。</summary>
    private static string Normalize(string text)
    {
        try { return text.Normalize(NormalizationForm.FormKC); }
        catch { return text; }
    }

    /// <summary>解析数字 token：阿拉伯数字或中文数字（支持十百千万，也支持"一〇二"这种逐位写法）。</summary>
    public static bool TryParseToken(string token, out double number)
    {
        number = 0;
        if (string.IsNullOrEmpty(token)) return false;
        if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
            return true;
        if (!TryParseChinese(token, out long cn)) return false;
        number = cn;
        return true;
    }

    private static bool TryParseChinese(string text, out long value)
    {
        value = 0;
        if (text.Length == 0) return false;
        static int Digit(char c) => c switch
        {
            '〇' or '零' => 0,
            '一' => 1,
            '二' or '两' => 2,
            '三' => 3,
            '四' => 4,
            '五' => 5,
            '六' => 6,
            '七' => 7,
            '八' => 8,
            '九' => 9,
            _ => -1,
        };
        static int Unit(char c) => c switch
        {
            '十' => 10,
            '百' => 100,
            '千' => 1000,
            '万' => 10000,
            _ => -1,
        };

        // 没有单位时按位读（"一〇二" → 102），避免把"一二"误读成 1+2。
        bool anyUnit = false;
        foreach (char c in text) if (Unit(c) > 0) { anyUnit = true; break; }
        if (!anyUnit)
        {
            long digits = 0;
            foreach (char c in text)
            {
                int d = Digit(c);
                if (d < 0) return false;
                digits = checked(digits * 10 + d);
            }
            value = digits;
            return true;
        }

        long total = 0, section = 0, current = 0;
        bool sawAnything = false;
        foreach (char c in text)
        {
            int d = Digit(c);
            if (d >= 0) { current = d; sawAnything = true; continue; }
            int unit = Unit(c);
            if (unit <= 0) return false;
            sawAnything = true;
            if (unit == 10000)
            {
                total += (section + current) * unit;
                section = 0;
                current = 0;
            }
            else
            {
                section += (current == 0 ? 1 : current) * unit;
                current = 0;
            }
        }
        if (!sawAnything) return false;
        value = checked(total + section + current);
        return true;
    }
}
