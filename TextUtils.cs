using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace AutoTyperNative
{
    internal sealed class TextToken
    {
        public string Kind { get; }
        public string Text { get; }
        public TextToken(string kind, string text) { Kind = kind; Text = text; }
    }

    internal static class TextUtils
    {
        public const double CharsPerWord = 5.0;

        public const string SpeedTip =
            "速度说明（两种口径的“字/分”含义不同）：\n\n" +
            "WPM（5字符=1字）——打字网站通用口径，\n" +
            "   1 字 = 5 个字符（含字母/数字/标点/空格）。\n" +
            "   设 60 → 每字符 0.2 秒，网站显示约 60 字/分。\n\n" +
            "字符/分（1字符=1字）——每分钟实际敲入的字符数。\n" +
            "   设 60 → 每秒 1 个字符，网站显示约 12 字/分。\n\n" +
            "参考值：普通打字 40~60 WPM，\n" +
            "熟练 80~100 WPM，专业打字员 120+ WPM。\n\n" +
            "提示：勾选“严格按设定速度”后无停顿/抖动，\n" +
            "实际速度=设定值；取消勾选会模拟标点停顿与\n" +
            "人工抖动，平均速度会略低于设定值。";

        private const string CjkTypoPool = "的一是在不了有和人这中大为上个国我以要他时来用们生到作地于出";
        private const string AsciiTypoPool = "abcdefghijklmnopqrstuvwxyz";
        private static readonly Random Rnd = new Random();

        /// <summary>
        /// 跨行断词合并的“最小行长度”阈值（字符数）。
        /// 只有达到该长度的行才认为是被 UI 宽度截断的满行。
        /// 宽屏排版可调大、紧凑排版可调小，通过环境变量 AUTOTYPER_MERGE_THRESHOLD 覆盖。
        /// </summary>
        private static readonly int MergeLineThreshold = ReadMergeLineThreshold();

        private static int ReadMergeLineThreshold()
        {
            string raw = Environment.GetEnvironmentVariable("AUTOTYPER_MERGE_THRESHOLD");
            if (int.TryParse(raw, out int value) && value >= 2 && value <= 1000)
                return value;
            return 31;
        }

        /// <summary>
        /// 按 Unicode 标量切分，模拟 Python 的逐字符遍历。
        /// </summary>
        public static List<string> ToElements(string text)
        {
            return text.EnumerateRunes().Select(r => r.ToString()).ToList();
        }

        public static int ElementCount(string text)
        {
            int n = 0;
            foreach (var _ in text.EnumerateRunes()) n++;
            return n;
        }

        public static List<TextToken> Tokenize(string text)
        {
            var tokens = new List<TextToken>();
            var buf = new StringBuilder();
            foreach (var rune in text.EnumerateRunes())
            {
                string s = rune.ToString();
                if (rune.Value > 127)
                {
                    buf.Append(s);
                }
                else
                {
                    if (buf.Length > 0)
                    {
                        tokens.Add(new TextToken("cjk", buf.ToString()));
                        buf.Clear();
                    }
                    tokens.Add(new TextToken("ascii", s));
                }
            }
            if (buf.Length > 0) tokens.Add(new TextToken("cjk", buf.ToString()));
            return tokens;
        }

        public static List<string> SplitCjk(string block, int lo = 2, int hi = 5)
        {
            var elements = ToElements(block);
            var result = new List<string>();
            int i = 0;
            while (i < elements.Count)
            {
                int n = Rnd.Next(lo, hi + 1);
                if (n > elements.Count - i) n = elements.Count - i;
                result.Add(string.Concat(elements.Skip(i).Take(n)));
                i += n;
            }
            return result;
        }

        public static string WrongChar(string ch)
        {
            if (string.IsNullOrEmpty(ch)) return "a";
            int cp = char.ConvertToUtf32(ch, 0);
            if (cp > 127) return CjkTypoPool[Rnd.Next(CjkTypoPool.Length)].ToString();

            if (char.IsLetter(ch[0]))
            {
                string pool = new string(AsciiTypoPool.Where(c => c != char.ToLowerInvariant(ch[0])).ToArray());
                return pool[Rnd.Next(pool.Length)].ToString();
            }
            return AsciiTypoPool[Rnd.Next(AsciiTypoPool.Length)].ToString();
        }

        public static double RandomDouble(double min, double max)
        {
            return min + Rnd.NextDouble() * (max - min);
        }

        public static bool Chance(double probability)
        {
            return Rnd.NextDouble() < probability;
        }

        public static string CleanOcrText(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;

            // 1. 全角 -> 半角
            var fullToHalf = new Dictionary<char, char>();
            const string fullDigits = "０１２３４５６７８９ＡＢＣＤＥＦＧＨＩＪＫＬＭＮＯＰＱＲＳＴＵＶＷＸＹＺａｂｃｄｅｆｇｈｉｊｋｌｍｎｏｐｑｒｓｔｕｖｗｘｙｚ";
            const string halfDigits = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
            for (int i = 0; i < fullDigits.Length; i++) fullToHalf[fullDigits[i]] = halfDigits[i];

            var sb = new StringBuilder(text.Length);
            foreach (char c in text) sb.Append(fullToHalf.TryGetValue(c, out var h) ? h : c);
            text = sb.ToString();

            text = text.Replace("％", "%").Replace("（", "(").Replace("）", ")")
                       .Replace("：", ":").Replace("；", ";")
                       .Replace("．", ".").Replace("，", ",").Replace("。", ".");

            // 2. 中文模型常把英文字母 I / l 识别成汉字 工 / 上
            text = Regex.Replace(text, @"\b工\b", "I");
            text = Regex.Replace(text, @"\b上\b", "l");
            text = Regex.Replace(text, @"(?<=[a-zA-Z])工(?=[a-zA-Z])", "I");
            text = Regex.Replace(text, @"(?<=[a-zA-Z])上(?=[a-zA-Z])", "l");

            // 3. 常见 OCR 错词（可通过词典扩展）
            text = Regex.Replace(text, @"\bF1rst\b", "First", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\b1eave\b", "leave", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\bMornung\b", "Morning", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\bRoutlne\b", "Routine", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\bITlOrnlng\b", "Morning", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\bFo\b", "For");

            // 4. 高危乱码还原：o'clock / walk / of / wait for
            text = Regex.Replace(text, @"\b0\s*1\s*c\s*[lI1]\s*0\s*c\s*k\b", "o'clock", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\b0\s*c\s*[lI1]\s*0\s*c\s*k\b", "o'clock", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\b0\s*f\b", "of", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\bOf\b", "of", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"(?<=[a-z])O\b", "o");
            // 要求 l/k 之间必须有空白，避免误伤正常的 "walk"
            text = Regex.Replace(text, @"\bw\s*a\s+[lI1]\s+k\b", "walk", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\bwait\s+fo\b", "wait for", RegexOptions.IgnoreCase);

            // 标点前多余空格： "o'clock ." -> "o'clock."
            text = Regex.Replace(text, @"\s+([.,!?;:])", "$1");

            // 5. 跨行断词合并（UI 宽度截断的单词）
            //    两条规则都要求“上一行达到 MergeLineThreshold 字符”，即只有铺满版面的长行
            //    才可能是被截断的，避免把 "short line\nnext line" 这类正常换行直接粘连。
            string lead = @".{" + (MergeLineThreshold - 1) + "}";
            // 5.1 上一行长行 + 小写字母结尾，下一行小写字母开头 -> 断词拼接
            text = Regex.Replace(text, @"(?<=" + lead + @"[a-z])\n(?=[a-z])", "");
            // 5.2 下一行是单个大写字母（OCR 把 w 认成 W）-> 拼接并转小写
            text = Regex.Replace(text, @"(?<=" + lead + @"[a-z])\n([A-Z])\b",
                m => m.Groups[1].Value.ToLowerInvariant());

            // 5.3 合并被拆开的英文单词：dr e s s e d -> dressed
            text = string.Join("\n", text.Split('\n').Select(CollapseSplitEnglishWords));

            // 6. 小写单词里突然出现的大写 I 或数字 1
            text = Regex.Replace(text, @"(?<=[a-z])[I1](?=[a-z])", "l");

            // 7. 全大写缩写中的小写 l -> I（如 DPl -> DPI）
            text = Regex.Replace(text, @"\b[A-Z]*l[A-Z]*\b", m =>
            {
                string word = m.Value;
                if (word.Length > 1 && word.Contains("l") &&
                    word.All(c => !char.IsLower(c) || c == 'l'))
                    return word.Replace("l", "I");
                return word;
            });

            // 8. 其他标点修复
            text = text.Replace("*—", "——").Replace("*一", "——");

            // 9. 删除中文之间的空格
            text = Regex.Replace(text, @"(?<=[\u4e00-\u9fff\u3400-\u4dbf]) +(?=[\u4e00-\u9fff\u3400-\u4dbf])", "");

            // 10. 行首行尾多余空格
            text = string.Join("\n", text.Split('\n').Select(line => line.Trim()));
            return text;
        }

        /// <summary>
        /// 合并被 OCR 拆开的英文单词，如 "dr e s s e d" -> "dressed"。
        /// 只处理“连续 3 个及以上单字母小写片段”，并把它们粘到前一个字母结尾的片段上，
        /// 从而避免把正常的 "drink a glass" 错误合并。
        /// </summary>
        private static string CollapseSplitEnglishWords(string line)
        {
            var parts = line.Split(' ');
            var result = new List<string>();
            int i = 0;
            while (i < parts.Length)
            {
                int runEnd = i;
                while (runEnd < parts.Length && IsSingleLetterPart(parts[runEnd]))
                    runEnd++;

                int runLen = runEnd - i;
                if (runLen >= 3)
                {
                    var pieces = new List<string>();
                    for (int k = i; k < runEnd; k++)
                        pieces.Add(k == runEnd - 1 ? parts[k] : StripTrailingPunct(parts[k]));
                    string merged = string.Concat(pieces);

                    // 合并后至少 4 个字母，避免把 "a b c" 这类单字母列表拼成 "abc"
                    if (merged.Length >= 4)
                    {
                        if (result.Count > 0)
                        {
                            string last = result[result.Count - 1];
                            if (last.Length > 0 && char.IsLetter(last[last.Length - 1]))
                            {
                                result[result.Count - 1] = last + merged;
                                i = runEnd;
                                continue;
                            }
                        }
                        result.Add(merged);
                        i = runEnd;
                        continue;
                    }
                }

                result.Add(parts[i]);
                i++;
            }
            return string.Join(" ", result);
        }

        private static bool IsSingleLetterPart(string part)
        {
            if (part.Length == 1 && part[0] >= 'a' && part[0] <= 'z') return true;
            return part.Length == 2 && part[0] >= 'a' && part[0] <= 'z' && IsTrailingPunct(part[1]);
        }

        private static bool IsTrailingPunct(char c)
        {
            return c == '.' || c == ',' || c == '!' || c == '?' || c == ';' || c == ':';
        }

        private static string StripTrailingPunct(string s)
        {
            return s.Length == 2 && IsTrailingPunct(s[1]) ? s.Substring(0, 1) : s;
        }
    }
}
