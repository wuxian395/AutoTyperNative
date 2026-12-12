using System;
using System.Collections.Generic;
using System.Linq;

namespace AutoTyperNative
{
    /// <summary>一行文本及其在图片中的位置（Top 为检测框的垂直中心）。</summary>
    internal sealed class OcrLine
    {
        public string Text;
        public double Top;
        public double Left;
        public double Right;
    }

    /// <summary>
    /// 基于坐标的版面还原：把 OCR 检测框按 Y 聚成视觉行，再把被 UI 宽度截断的行
    /// （"windo" + "w and"）拼接回去。这是 paddle_ocr_bridge.py 同等逻辑的 C# 移植，
    /// 供不依赖 Python 的引擎（PaddleOCR-json / 未来的 ONNX 引擎）复用。
    /// </summary>
    internal static class OcrTextLayout
    {
        /// <summary>右边缘达到该比例的行才视为满行（可能被换行截断）。</summary>
        private const double FullWidthRatio = 0.75;

        /// <summary>以这些字符结尾的行是完整句子，不再吞并下一行。</summary>
        private const string SentenceEnd = ".!?;:\uff0c\u3002\uff01\uff1f\uff1b\uff1a";

        /// <summary>下一行以这些词开头时，说明是新的句子片段而非断词。</summary>
        private static readonly string[] ContinuationStarters =
        {
            "and ", "but ", "or ", "then ", "so ", "because ", "before ", "after ",
            "when ", "while ", "if ", "for ", "as ", "i ", "we ", "you ", "he ",
            "she ", "it ", "they ", "my ", "your ", "his ", "her ", "our ", "their ",
            "the ", "a ", "an ", "this ", "that ", "these ", "those ", "there ",
            "here ", "what ", "which ", "who ", "how ", "why ", "where ", "not ",
            "to ", "in ", "on ", "at ", "by ", "with ", "from ", "of ", "about ",
        };

        /// <summary>把检测框按 Y 聚类成视觉行；行内按 X 排序，多个框用空格连接。</summary>
        public static List<OcrLine> GroupLines(IEnumerable<OcrLine> boxes, double yTolerance = 12.0)
        {
            var ordered = (boxes ?? Enumerable.Empty<OcrLine>())
                .Where(b => b != null)
                .OrderBy(b => b.Top)
                .ToList();

            var lines = new List<OcrLine>();
            var current = new List<OcrLine>();
            double currentY = double.NaN;

            foreach (var box in ordered)
            {
                if (current.Count == 0 || Math.Abs(box.Top - currentY) <= yTolerance)
                {
                    current.Add(box);
                    currentY = current.Count == 1
                        ? box.Top
                        : (currentY * (current.Count - 1) + box.Top) / current.Count;
                }
                else
                {
                    lines.Add(FlushGroup(current));
                    current = new List<OcrLine> { box };
                    currentY = box.Top;
                }
            }
            if (current.Count > 0) lines.Add(FlushGroup(current));

            return lines;
        }

        private static OcrLine FlushGroup(List<OcrLine> group)
        {
            var sorted = group.OrderBy(t => t.Left).ToList();
            return new OcrLine
            {
                Text = string.Join(" ", sorted.Select(t => t.Text)),
                Top = sorted[0].Top,
                Left = sorted[0].Left,
                Right = sorted.Max(t => t.Right),
            };
        }

        /// <summary>合并被 UI 宽度截断的词："windo" + "W and" → "window and"。</summary>
        public static List<string> MergeWrappedLines(IList<OcrLine> lines)
        {
            if (lines == null || lines.Count == 0) return new List<string>();

            // 用 90 分位而非最大值，避免个别超长行抬高阈值使其余行永远判不成满行
            var rights = lines.Select(l => l.Right).OrderBy(r => r).ToList();
            int idx = Math.Min(rights.Count - 1, (int)(rights.Count * 0.9));
            double maxRight = rights[idx];
            if (maxRight <= 0) maxRight = 1.0;

            var merged = new List<OcrLine>();
            foreach (var item in lines)
            {
                string text = (item.Text ?? string.Empty).Trim();
                if (text.Length == 0) continue;

                if (merged.Count == 0)
                {
                    merged.Add(new OcrLine { Text = text, Right = item.Right });
                    continue;
                }

                var prev = merged[merged.Count - 1];
                char tail = prev.Text[prev.Text.Length - 1];
                bool joined = false;

                if (IsAsciiLetter(tail) && IsAscii(text[0]))
                {
                    string lower = text.ToLowerInvariant();
                    bool prevFull = prev.Right >= maxRight * FullWidthRatio
                                    && SentenceEnd.IndexOf(tail) < 0;

                    if (char.IsLower(text[0]))
                    {
                        bool isStarter = ContinuationStarters.Any(
                            s => lower.StartsWith(s, StringComparison.Ordinal));
                        if (isStarter && !prevFull)
                        {
                            // 新句子片段（上一行不是满行）→ 空格连接
                            prev.Text = prev.Text + " " + text;
                            prev.Right = Math.Max(prev.Right, item.Right);
                            continue;
                        }
                        joined = true;
                    }
                    else if (char.IsUpper(text[0]) && prevFull && FirstTokenLength(text) == 1)
                    {
                        // OCR 常把被截断的词首字母大写："windo" + "W and"
                        text = char.ToLowerInvariant(text[0]) + text.Substring(1);
                        joined = true;
                    }
                }

                if (joined)
                {
                    prev.Text += text;
                    prev.Right = Math.Max(prev.Right, item.Right);
                }
                else
                {
                    merged.Add(new OcrLine { Text = text, Right = item.Right });
                }
            }

            return merged.Select(m => m.Text).ToList();
        }

        /// <summary>分组 + 合并一步到位。</summary>
        public static List<string> GroupAndMerge(IEnumerable<OcrLine> boxes, double yTolerance = 12.0)
        {
            return MergeWrappedLines(GroupLines(boxes, yTolerance));
        }

        private static bool IsAsciiLetter(char ch)
        {
            return (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z');
        }

        private static bool IsAscii(char ch)
        {
            return ch < 128;
        }

        private static int FirstTokenLength(string text)
        {
            var words = text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return words.Length > 0 ? words[0].Length : 0;
        }
    }
}
