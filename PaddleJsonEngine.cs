using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace AutoTyperNative
{
    /// <summary>
    /// 通过 PaddleOCR-json（C++ 编译的独立可执行文件）识别，用户无需安装 Python。
    /// 实测协议（v1.4.1，单横线 flag）：
    ///   PaddleOCR-json.exe -image_path="<绝对路径>" [-config_path="models/config_en.txt"]
    ///   stdout 会先打印若干行横幅日志，然后输出
    ///   {"code":100,"data":[{"box":[[x,y],...],"score":0.99,"text":"..."}]}
    ///   code: 100 成功 / 101 未识别到文字 / 其他为错误码
    /// </summary>
    internal sealed class PaddleJsonEngine : IOcrEngine
    {
        public string Name => "PaddleOCR-json";

        private readonly string _exePath;

        public PaddleJsonEngine(string exePath)
        {
            _exePath = exePath;
        }

        /// <summary>查找随程序分发的 PaddleOCR-json 可执行文件，找不到返回 null。</summary>
        public static string ResolveExePath()
        {
            string custom = Environment.GetEnvironmentVariable("AUTOTYPER_JSON_EXE");
            if (!string.IsNullOrWhiteSpace(custom) && File.Exists(custom)) return custom;

            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            foreach (string name in new[]
            {
                "PaddleOCR-json.exe",
                "PaddleOCR_json.exe",
                "paddleocr_json.exe",
                "paddleocr-json.exe",
            })
            {
                string path = Path.Combine(baseDir, name);
                if (File.Exists(path)) return path;
            }
            return null;
        }

        public static bool IsAvailable()
        {
            return ResolveExePath() != null;
        }

        public Task<string> RecognizeAsync(Bitmap image)
        {
            return Task.Run(() => RecognizeSync(image));
        }

        /// <summary>
        /// 构造命令行。图片必须是绝对路径（实测相对路径会被判为不存在）。
        /// 语言配置由 AUTOTYPER_OCR_LANG 决定；英文配置的识别质量明显优于默认中文配置
        /// （中文 rec 模型会吞掉英文词间空格：I openthe window anddrink）。
        /// </summary>
        private string BuildArguments(string imagePath, string configArg)
        {
            var sb = new StringBuilder();
            sb.Append("-image_path=\"").Append(imagePath).Append('"');

            if (!string.IsNullOrEmpty(configArg))
                sb.Append(" -config_path=\"").Append(configArg).Append('"');

            return sb.ToString();
        }

        /// <summary>
        /// 定位语言配置文件。
        /// 返回的 configArg 是相对路径，因为 PaddleOCR-json 会用工作目录解析 config
        /// 文件内部的模型路径（models/xxx_infer）；所以工作目录必须与 models 同级，
        /// 不能只把 config 换成绝对路径——那样配置里的相对模型路径依然会失效。
        /// 因此这里同时回传 workingDir，命中哪个位置的 models 就切到哪个目录。
        /// </summary>
        private bool TryResolveConfig(out string workingDir, out string configArg)
        {
            workingDir = Path.GetDirectoryName(_exePath) ?? AppDomain.CurrentDomain.BaseDirectory;
            configArg = null;

            string fileName = MapConfigFileName();
            if (fileName == null) return false;

            var candidates = new List<string> { workingDir };
            string appDir = AppDomain.CurrentDomain.BaseDirectory;
            if (!string.Equals(
                    appDir.TrimEnd(Path.DirectorySeparatorChar),
                    workingDir.TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
            {
                candidates.Add(appDir);
            }

            foreach (string dir in candidates)
            {
                if (File.Exists(Path.Combine(dir, "models", fileName)))
                {
                    workingDir = dir;
                    configArg = Path.Combine("models", fileName);
                    return true;
                }
            }
            return false;
        }

        /// <summary>语言代码 → config 文件名。</summary>
        private static string MapConfigFileName()
        {
            string lang = (Environment.GetEnvironmentVariable("AUTOTYPER_OCR_LANG") ?? "en")
                .Trim().ToLowerInvariant();
            if (lang.Length == 0) lang = "en";

            switch (lang)
            {
                case "en": return "config_en.txt";
                case "ch":
                case "chinese": return "config_chinese.txt";
                case "chinese_cht":
                case "cht": return "config_chinese_cht.txt";
                case "japan":
                case "japanese":
                case "jp": return "config_japan.txt";
                case "korean":
                case "ko": return "config_korean.txt";
                case "cyrillic": return "config_cyrillic.txt";
                default: return null;
            }
        }

        private string RecognizeSync(Bitmap image)
        {
            string temp = Path.Combine(Path.GetTempPath(),
                "autotyper_" + Guid.NewGuid().ToString("N") + ".png");
            try
            {
                OcrImage.SaveUpscaled(image, temp);

                // 失败时 TryResolveConfig 仍会给出默认工作目录（exe 目录），configArg 为 null
                string workingDir, configArg;
                TryResolveConfig(out workingDir, out configArg);

                var psi = new ProcessStartInfo
                {
                    FileName = _exePath,
                    Arguments = BuildArguments(temp, configArg),
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = workingDir,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };

                using (var p = Process.Start(psi))
                {
                    if (p == null) throw new InvalidOperationException("无法启动 PaddleOCR-json");

                    // stdout/stderr 必须并发读取，否则 stderr 缓冲区写满会死锁
                    var stdoutTask = p.StandardOutput.ReadToEndAsync();
                    var stderrTask = p.StandardError.ReadToEndAsync();

                    if (!p.WaitForExit(120000))
                    {
                        try { p.Kill(true); } catch { }
                        throw new TimeoutException("PaddleOCR-json 识别超时");
                    }

                    string stdout = stdoutTask.GetAwaiter().GetResult();
                    string stderrText = stderrTask.GetAwaiter().GetResult();

                    if (string.IsNullOrWhiteSpace(stdout))
                    {
                        throw new Exception("PaddleOCR-json 无输出（退出码 " + p.ExitCode + "）："
                            + FirstLine(stderrText));
                    }
                    return ParseOutput(stdout);
                }
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }

        /// <summary>解析 PaddleOCR-json 的 JSON 结果并做几何合并。</summary>
        internal static string ParseOutput(string stdout)
        {
            if (string.IsNullOrWhiteSpace(stdout)) return string.Empty;

            string json = stdout.Trim();
            int start = json.IndexOf('{');
            int end = json.LastIndexOf('}');
            if (start < 0 || end <= start)
                throw new InvalidOperationException("PaddleOCR-json 输出无法解析：" + FirstLine(json));
            json = json.Substring(start, end - start + 1);

            using (var doc = JsonDocument.Parse(json))
            {
                var root = doc.RootElement;

                int code = 100;
                if (root.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.Number)
                    code = codeEl.GetInt32();

                if (code == 101) return string.Empty; // 图片中没有文字

                if (code != 100)
                {
                    string detail = string.Empty;
                    if (root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.String)
                        detail = d.GetString() ?? string.Empty;
                    throw new InvalidOperationException("PaddleOCR-json 返回错误码 " + code
                        + (detail.Length > 0 ? "：" + detail : string.Empty));
                }

                if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                    return string.Empty;

                var boxes = new List<OcrLine>();
                foreach (var item in data.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;

                    string text = item.TryGetProperty("text", out var textEl)
                        ? textEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(text)) continue;

                    double top = 0, left = 0, right = 0;
                    if (item.TryGetProperty("box", out var boxEl) && boxEl.ValueKind == JsonValueKind.Array)
                    {
                        double sumY = 0;
                        int count = 0;
                        left = double.MaxValue;
                        right = double.MinValue;
                        foreach (var point in boxEl.EnumerateArray())
                        {
                            if (point.ValueKind != JsonValueKind.Array) continue;
                            var coords = point.EnumerateArray()
                                .Where(v => v.ValueKind == JsonValueKind.Number)
                                .Select(v => v.GetDouble())
                                .ToArray();
                            if (coords.Length < 2) continue;
                            sumY += coords[1];
                            count++;
                            if (coords[0] < left) left = coords[0];
                            if (coords[0] > right) right = coords[0];
                        }
                        if (count > 0) top = sumY / count;
                        else { left = 0; right = 0; }
                    }

                    boxes.Add(new OcrLine { Text = text.Trim(), Top = top, Left = left, Right = right });
                }

                if (boxes.Count == 0) return string.Empty;
                return string.Join("\n", OcrTextLayout.GroupAndMerge(boxes));
            }
        }

        private static string FirstLine(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            int idx = text.IndexOfAny(new[] { '\r', '\n' });
            string line = idx >= 0 ? text.Substring(0, idx) : text;
            return line.Length > 200 ? line.Substring(0, 200) + "…" : line;
        }
    }
}
