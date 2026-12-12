using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace AutoTyperNative
{
    internal interface IOcrEngine
    {
        string Name { get; }
        Task<string> RecognizeAsync(Bitmap image);
    }

    /// <summary>各 OCR 引擎共用的图像预处理。</summary>
    internal static class OcrImage
    {
        /// <summary>2 倍高质量放大后保存为 PNG，提高小字号文字的识别率。</summary>
        public static void SaveUpscaled(Bitmap source, string path, int scale = 2)
        {
            int width = Math.Max(1, source.Width * scale);
            int height = Math.Max(1, source.Height * scale);
            using (var upscaled = new Bitmap(width, height, PixelFormat.Format24bppRgb))
            using (var g = Graphics.FromImage(upscaled))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.DrawImage(source, 0, 0, width, height);
                upscaled.Save(path, ImageFormat.Png);
            }
        }
    }

    /// <summary>
    /// 通过外部 Python 进程调用 PaddleOCR，优先使用。
    /// </summary>
    internal sealed class PaddleOcrEngine : IOcrEngine
    {
        public string Name => _usingFallback ? "Windows OCR（Paddle 回退）" : "PaddleOCR";
        private readonly string _scriptPath;
        private readonly string _bridgeExePath;
        private readonly string _modelsDir;
        private IOcrEngine _fallback;
        private bool _usingFallback;

        public PaddleOcrEngine()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            _scriptPath = Path.Combine(baseDir, "paddle_ocr_bridge.py");
            _bridgeExePath = Path.Combine(baseDir, "paddle_ocr_bridge.exe");
            _modelsDir = Path.Combine(baseDir, "models");

            // .exe 为 PyInstaller/Nuitka 打包版本，存在时优先使用，用户无需安装 Python
            if (!File.Exists(_scriptPath) && !File.Exists(_bridgeExePath))
                throw new FileNotFoundException(
                    "未找到 paddle_ocr_bridge.py 或 paddle_ocr_bridge.exe", _scriptPath);

            // 不再强求本地 det/rec/cls 目录：桥接脚本在 lang='en' 且没有本地
            // 英文模型时会交给 PaddleOCR 自动下载官方英文模型。
        }

        public Task<string> RecognizeAsync(Bitmap image)
        {
            return Task.Run(() =>
            {
                if (_usingFallback) return UseFallback(image);
                try
                {
                    return RecognizeSync(image);
                }
                catch (Exception ex)
                {
                    // PaddleOCR 不可用（未装 Python、模型下载失败等）→ 永久回退
                    try
                    {
                        _fallback = new WindowsOcrEngine();
                    }
                    catch (Exception ex2)
                    {
                        throw new InvalidOperationException(
                            "PaddleOCR 与系统 OCR 均不可用：PaddleOCR - " + ex.Message +
                            "；Windows OCR - " + ex2.Message);
                    }

                    _usingFallback = true;
                    OcrEngineFactory.RaiseNotice(
                        "未检测到 Paddle 环境，已自动切换至系统 OCR（准确率略低）");
                    return UseFallback(image);
                }
            });
        }

        private string UseFallback(Bitmap image)
        {
            if (_fallback == null) _fallback = new WindowsOcrEngine();
            return _fallback.RecognizeAsync(image).GetAwaiter().GetResult();
        }

        private string RecognizeSync(Bitmap image)
        {
            string temp = Path.Combine(Path.GetTempPath(),
                "autotyper_" + Guid.NewGuid().ToString("N") + ".png");
            try
            {
                OcrImage.SaveUpscaled(image, temp);

                // 优先使用 PyInstaller 打包的 paddle_ocr_bridge.exe（无需安装 Python）
                bool hasExe = !string.IsNullOrEmpty(_bridgeExePath) && File.Exists(_bridgeExePath);
                string python = Environment.GetEnvironmentVariable("AUTOTYPER_PYTHON") ?? "python";
                var psi = new ProcessStartInfo
                {
                    FileName = hasExe ? _bridgeExePath : python,
                    Arguments = hasExe
                        ? $"\"{_modelsDir}\" \"{temp}\""
                        : $"\"{_scriptPath}\" \"{_modelsDir}\" \"{temp}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };

                using (var p = Process.Start(psi))
                {
                    if (p == null) throw new InvalidOperationException("无法启动 Python 进程");

                    // stdout/stderr 必须并发读取：PaddleOCR 首次运行会往 stderr 打印大量
                    // 下载/推理日志，若先同步读完 stdout，stderr 缓冲区写满后 Python 会阻塞，
                    // 双方互相等待形成死锁。
                    var stdoutTask = p.StandardOutput.ReadToEndAsync();
                    var stderrTask = p.StandardError.ReadToEndAsync();

                    // 先等待退出（带超时），这样 Python 卡死时也能及时中断；
                    // 若先同步 ReadToEnd，超时分支永远执行不到。
                    if (!p.WaitForExit(300000))
                    {
                        try { p.Kill(true); } catch { }
                        throw new TimeoutException("PaddleOCR 识别超时（首次运行需下载模型，请检查网络）");
                    }

                    string stdout = stdoutTask.GetAwaiter().GetResult();
                    string stderr = stderrTask.GetAwaiter().GetResult();
                    if (p.ExitCode != 0)
                        throw new Exception("PaddleOCR 失败：" + stderr.Trim());
                    return stdout.TrimEnd('\r', '\n');
                }
            }
            finally
            {
                try { File.Delete(temp); } catch { }
            }
        }
    }

    /// <summary>
    /// 调用 Windows 系统内置 OCR（WinRT API），作为回退引擎。
    /// </summary>
    internal sealed class WindowsOcrEngine : IOcrEngine
    {
        private readonly OcrEngine _engine;
        public string Name => "Windows OCR";

        public WindowsOcrEngine()
        {
            foreach (string tag in new[] { "zh-hans", "zh", "en" })
            {
                try
                {
                    var lang = new Language(tag);
                    var eng = OcrEngine.TryCreateFromLanguage(lang);
                    if (eng != null) { _engine = eng; return; }
                }
                catch { }
            }
            try
            {
                var eng = OcrEngine.TryCreateFromUserProfileLanguages();
                if (eng != null) { _engine = eng; return; }
            }
            catch { }
            throw new InvalidOperationException("系统未安装 OCR 语言包");
        }

        public async Task<string> RecognizeAsync(Bitmap image)
        {
            using (var ms = new MemoryStream())
            {
                image.Save(ms, ImageFormat.Png);
                byte[] bytes = ms.ToArray();

                using (var stream = new InMemoryRandomAccessStream())
                {
                    var writer = new DataWriter(stream);
                    writer.WriteBytes(bytes);
                    await writer.StoreAsync();
                    await writer.FlushAsync();
                    stream.Seek(0);

                    var decoder = await BitmapDecoder.CreateAsync(stream);
                    var softwareBitmap = await decoder.GetSoftwareBitmapAsync(
                        BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);

                    var result = await _engine.RecognizeAsync(softwareBitmap);
                    var texts = new List<string>();
                    foreach (var line in result.Lines) texts.Add(line.Text);
                    return string.Join("\n", texts);
                }
            }
        }
    }

    internal static class OcrEngineFactory
    {
        private static IOcrEngine _engine;
        private static readonly object LockObj = new object();

        /// <summary>
        /// 引擎运行时降级（PaddleOCR → Windows OCR）时触发，供界面提示用户。
        /// 回调可能来自后台线程，订阅方需自行切换到 UI 线程。
        /// </summary>
        public static event Action<string> Notice;

        internal static void RaiseNotice(string message)
        {
            var handler = Notice;
            if (handler == null) return;
            try { handler(message); } catch { }
        }

        public static IOcrEngine GetEngine()
        {
            lock (LockObj)
            {
                if (_engine != null) return _engine;
                var errors = new List<string>();

                // 1. PaddleOCR-json：自带推理引擎与模型，用户无需安装 Python
                try
                {
                    string jsonExe = PaddleJsonEngine.ResolveExePath();
                    if (!string.IsNullOrEmpty(jsonExe))
                    {
                        _engine = new PaddleJsonEngine(jsonExe);
                        return _engine;
                    }
                    errors.Add("PaddleOCR-json: 未找到可执行文件");
                }
                catch (Exception ex) { errors.Add("PaddleOCR-json: " + ex.Message); }

                // 2. Python 桥接：paddle_ocr_bridge.exe（打包版）或 python + .py
                try
                {
                    _engine = new PaddleOcrEngine();
                    return _engine;
                }
                catch (Exception ex) { errors.Add("PaddleOCR: " + ex.Message); }

                try
                {
                    _engine = new WindowsOcrEngine();

                    // 能走到这里说明两个 Paddle 引擎在创建阶段都没起来，属于降级。
                    // 运行期的降级由 PaddleOcrEngine 内部自行 RaiseNotice。
                    if (errors.Count > 0)
                        RaiseNotice("未检测到 Paddle 环境，已自动切换至系统 OCR（准确率略低）");

                    return _engine;
                }
                catch (Exception ex) { errors.Add("Windows OCR: " + ex.Message); }

                throw new Exception("没有可用的 OCR 引擎：\n\n" + string.Join("\n", errors));
            }
        }
    }
}
