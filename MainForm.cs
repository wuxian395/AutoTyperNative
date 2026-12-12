using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AutoTyperNative
{
    internal sealed class TypingConfig
    {
        public double Delay;
        public double Cpu;
        public bool Jitter;
        public int Countdown;
        public string Mode;
        public bool NewlineShift;
        public double Typo;
        public bool Strict;
    }

    internal sealed class MainForm : Form
    {
        private RichTextBox _txtContent;
        private TrackBar _trkSpeed;
        private NumericUpDown _numSpeed;
        private Label _lblSpeed;
        private ComboBox _cmbUnit;
        private CheckBox _chkJitter;
        private CheckBox _chkStrict;
        private NumericUpDown _numCountdown;
        private TrackBar _trkTypo;
        private NumericUpDown _numTypo;
        private ComboBox _cmbNewline;
        private ComboBox _cmbMode;
        private CheckBox _chkLoop;
        private NumericUpDown _numLoopInterval;
        private CheckBox _chkAutoStart;
        private Button _btnStart;
        private Button _btnStop;
        private Button _btnCapture;
        private Button _btnReselect;
        private Label _lblBbox;
        private Label _lblStatus;
        private System.Windows.Forms.Timer _hintTimer;
        private string _pendingStatus;

        private readonly ManualResetEventSlim _stopEvent = new ManualResetEventSlim(false);
        private Thread _worker;
        private HotkeyManager _hotkey;
        private RegionSelector _selector;
        private Rectangle? _lastBbox;
        private bool _loopActive;
        private bool _reselectPending;
        private System.Windows.Forms.Timer _loopTimer;

        public MainForm()
        {
            Text = "自动打字机";
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(660, 620);
            ClientSize = new Size(760, 740);
            Font = new Font("Microsoft YaHei", 9F);

            BuildUi();

            // OCR 引擎运行时降级（PaddleOCR → 系统 OCR）时在状态栏提示用户
            OcrEngineFactory.Notice += m => ShowHint(m);

            HandleCreated += (s, e) =>
            {
                _hotkey = new HotkeyManager(Handle);
                _hotkey.Triggered += DoStop;
                if (!_hotkey.Registered)
                    SetStatus("提示：F9 热键注册失败，请点击停止按钮");
            };
            FormClosing += (s, e) =>
            {
                _stopEvent.Set();
                _loopActive = false;
                _reselectPending = false;
                StopLoopTimer();
                CancelSelector();
                if (_hintTimer != null)
                {
                    try { _hintTimer.Stop(); _hintTimer.Dispose(); } catch { }
                    _hintTimer = null;
                }
                if (_hotkey != null) _hotkey.Dispose();
            };
        }

        protected override void WndProc(ref Message m)
        {
            if (_hotkey != null) _hotkey.Process(ref m);
            base.WndProc(ref m);
        }

        // ---------------- UI 构建 ----------------

        private void BuildUi()
        {
            // 外层：标签 / 文本框(占满剩余) / 参数区(自适高) / 按钮 / 区域 / 状态
            // 参数区必须 AutoSize，否则被 Percent 行压缩后会出现裁剪或滚动条。
            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 6,
                Padding = new Padding(12, 12, 12, 12)
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(root);

            root.Controls.Add(new Label
            {
                Text = "粘贴要输入的内容：",
                AutoSize = true,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                Margin = new Padding(0, 0, 0, 4)
            }, 0, 0);

            _txtContent = new RichTextBox
            {
                Dock = DockStyle.Fill,
                WordWrap = true,
                DetectUrls = false,
                Font = new Font("Microsoft YaHei", 10F),
                MinimumSize = new Size(0, 140),
                Margin = new Padding(0, 0, 0, 8)
            };
            root.Controls.Add(_txtContent, 0, 1);

            var box = new GroupBox
            {
                Text = "参数设置",
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(10, 6, 10, 6),
                Margin = new Padding(0, 0, 0, 8)
            };
            root.Controls.Add(box, 0, 2);

            // 内层用 TableLayoutPanel：行高随内容自适应，不会触发滚动条
            var flow = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                ColumnCount = 1,
                RowCount = 8,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                AutoScroll = false,
                Padding = new Padding(0)
            };
            flow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 0; i < 8; i++)
                flow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            box.Controls.Add(flow);

            flow.Controls.Add(BuildSpeedRow(), 0, 0);
            flow.Controls.Add(BuildUnitRow(), 0, 1);
            flow.Controls.Add(BuildJitterRow(), 0, 2);
            flow.Controls.Add(BuildTypoRow(), 0, 3);
            flow.Controls.Add(BuildNewlineRow(), 0, 4);
            flow.Controls.Add(BuildModeRow(), 0, 5);
            flow.Controls.Add(BuildLoopRow(), 0, 6);
            flow.Controls.Add(BuildLoopInfoRow(), 0, 7);

            var btnPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 6)
            };
            _btnStart = new Button { Text = "开始", AutoSize = true, Margin = new Padding(0, 0, 8, 0) };
            _btnStart.Click += (s, e) => Start();
            _btnStop = new Button { Text = "停止 (F9)", AutoSize = true, Enabled = false, Margin = new Padding(0, 0, 8, 0) };
            _btnStop.Click += (s, e) => DoStop();
            var btnClear = new Button { Text = "清空", AutoSize = true, Margin = new Padding(0, 0, 8, 0) };
            btnClear.Click += (s, e) => _txtContent.Clear();
            _btnCapture = new Button { Text = "框选识别", AutoSize = true, Margin = new Padding(0, 0, 8, 0) };
            _btnCapture.Click += (s, e) => OnCapture();
            _btnReselect = new Button { Text = "重新框选", AutoSize = true, Margin = new Padding(0) };
            _btnReselect.Click += (s, e) => ReselectRegion();
            btnPanel.Controls.AddRange(new Control[] { _btnStart, _btnStop, btnClear, _btnCapture, _btnReselect });
            root.Controls.Add(btnPanel, 0, 3);

            _lblBbox = new Label
            {
                Text = "当前区域：未选择",
                Dock = DockStyle.Fill,
                ForeColor = Color.DimGray,
                TextAlign = ContentAlignment.MiddleLeft,
                Margin = new Padding(0, 0, 0, 4)
            };
            root.Controls.Add(_lblBbox, 0, 4);

            _lblStatus = new Label
            {
                Text = "就绪",
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.FixedSingle,
                Padding = new Padding(6, 4, 6, 4),
                TextAlign = ContentAlignment.MiddleLeft,
                Margin = new Padding(0)
            };
            root.Controls.Add(_lblStatus, 0, 5);

            ApplyStrictState();
            UpdateBboxLabel();
        }

        private static FlowLayoutPanel NewRow()
        {
            return new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoSize = true,
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 2, 0, 2)
            };
        }

        private static Label MidLabel(string text, int width = 0)
        {
            var l = new Label
            {
                Text = text,
                AutoSize = true,
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(0, 4, 0, 0),
                Margin = new Padding(0, 2, 4, 0)
            };
            if (width > 0) l.Width = width;
            return l;
        }

        private FlowLayoutPanel BuildSpeedRow()
        {
            var row = NewRow();
            row.Controls.Add(MidLabel("输入速度(字/分)："));

            _lblSpeed = new Label
            {
                Text = "150 字/分",
                AutoSize = true,
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(0, 4, 0, 0),
                Margin = new Padding(0, 2, 8, 0)
            };

            _trkSpeed = new TrackBar
            {
                Minimum = 1,
                Maximum = 100000,
                Value = 150,
                TickFrequency = 5000,
                Width = 240,
                Height = 30,
                Margin = new Padding(0, 0, 8, 0)
            };
            _trkSpeed.Scroll += (s, e) =>
            {
                int v = Math.Max((int)_numSpeed.Minimum, Math.Min((int)_numSpeed.Maximum, _trkSpeed.Value));
                if ((int)_numSpeed.Value != v) _numSpeed.Value = v;
            };
            row.Controls.Add(_trkSpeed);

            _numSpeed = new NumericUpDown
            {
                Minimum = 1,
                Maximum = 100000,
                Value = 150,
                Width = 70,
                ThousandsSeparator = true,
                Margin = new Padding(0, 4, 8, 0)
            };
            _numSpeed.ValueChanged += (s, e) =>
            {
                int v = Math.Max(_trkSpeed.Minimum, Math.Min(_trkSpeed.Maximum, (int)_numSpeed.Value));
                if (_trkSpeed.Value != v) _trkSpeed.Value = v;
                _lblSpeed.Text = $"{Math.Round(_numSpeed.Value)} 字/分";
            };
            row.Controls.Add(_numSpeed);
            row.Controls.Add(_lblSpeed);

            var help = new Button
            {
                Text = "?",
                Size = new Size(22, 22),
                BackColor = Color.FromArgb(52, 152, 219),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Margin = new Padding(0, 4, 0, 0)
            };
            help.FlatAppearance.BorderSize = 0;
            var tip = new ToolTip();
            tip.SetToolTip(help, TextUtils.SpeedTip);
            tip.AutoPopDelay = 30000;
            row.Controls.Add(help);
            return row;
        }

        private FlowLayoutPanel BuildUnitRow()
        {
            var row = NewRow();
            row.Controls.Add(MidLabel("速度口径："));
            _cmbUnit = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Width = 210,
                Margin = new Padding(6, 3, 0, 0)
            };
            _cmbUnit.Items.AddRange(new object[] { "WPM（5字符=1字）", "字符/分（1字符=1字）" });
            _cmbUnit.SelectedIndex = 0;
            row.Controls.Add(_cmbUnit);
            return row;
        }

        private FlowLayoutPanel BuildJitterRow()
        {
            var row = NewRow();
            _chkJitter = new CheckBox { Text = "模拟人工抖动", Checked = true, AutoSize = true };
            row.Controls.Add(_chkJitter);
            _chkStrict = new CheckBox
            {
                Text = "严格按设定速度",
                Checked = true,
                AutoSize = true,
                Margin = new Padding(16, 0, 0, 0)
            };
            _chkStrict.CheckedChanged += (s, e) => ApplyStrictState();
            row.Controls.Add(_chkStrict);
            row.Controls.Add(MidLabel("    启动倒计时(秒)："));
            _numCountdown = new NumericUpDown { Minimum = 0, Maximum = 10, Value = 3, Width = 48 };
            row.Controls.Add(_numCountdown);
            return row;
        }

        private FlowLayoutPanel BuildTypoRow()
        {
            var row = NewRow();
            row.Controls.Add(MidLabel("打错率(%)："));
            _trkTypo = new TrackBar
            {
                Minimum = 0,
                Maximum = 50,
                Value = 0,
                TickFrequency = 5,
                Width = 240,
                Height = 40
            };
            _trkTypo.Scroll += (s, e) =>
            {
                int v = Math.Max((int)_numTypo.Minimum, Math.Min((int)_numTypo.Maximum, _trkTypo.Value));
                if ((int)_numTypo.Value != v) _numTypo.Value = v;
            };
            row.Controls.Add(_trkTypo);
            _numTypo = new NumericUpDown { Minimum = 0, Maximum = 50, Value = 0, Width = 52 };
            _numTypo.ValueChanged += (s, e) =>
            {
                int v = Math.Max(_trkTypo.Minimum, Math.Min(_trkTypo.Maximum, (int)_numTypo.Value));
                if (_trkTypo.Value != v) _trkTypo.Value = v;
            };
            row.Controls.Add(_numTypo);
            row.Controls.Add(new Label
            {
                Text = "打错后停顿再删除重打",
                AutoSize = true,
                ForeColor = Color.DimGray,
                Padding = new Padding(0, 6, 0, 0),
                Margin = new Padding(8, 0, 0, 0)
            });
            return row;
        }

        private FlowLayoutPanel BuildNewlineRow()
        {
            var row = NewRow();
            row.Controls.Add(MidLabel("换行方式："));
            _cmbNewline = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Width = 220,
                Margin = new Padding(6, 3, 0, 0)
            };
            _cmbNewline.Items.AddRange(new object[] { "Shift+Enter", "Enter" });
            _cmbNewline.SelectedIndex = 0;
            row.Controls.Add(_cmbNewline);
            return row;
        }

        private FlowLayoutPanel BuildModeRow()
        {
            var row = NewRow();
            row.Controls.Add(MidLabel("输入方式："));
            _cmbMode = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Width = 300,
                Margin = new Padding(6, 3, 0, 0)
            };
            _cmbMode.Items.AddRange(new object[]
            {
                "自动（推荐）",
                "Unicode 直输（绕开输入法）",
                "剪贴板粘贴（兼容性好）"
            });
            _cmbMode.SelectedIndex = 0;
            row.Controls.Add(_cmbMode);
            return row;
        }

        private FlowLayoutPanel BuildLoopRow()
        {
            var row = NewRow();
            _chkLoop = new CheckBox { Text = "连续识别打字（循环）", AutoSize = true };
            row.Controls.Add(_chkLoop);
            row.Controls.Add(MidLabel("  非首次识别间隔(秒)："));
            _numLoopInterval = new NumericUpDown
            {
                Minimum = 0,
                Maximum = 60,
                Increment = 0.5M,
                DecimalPlaces = 1,
                Value = 1.0M,
                Width = 60
            };
            row.Controls.Add(_numLoopInterval);
            _chkAutoStart = new CheckBox
            {
                Text = "单次识别后自动打字",
                Checked = true,
                AutoSize = true,
                Margin = new Padding(16, 0, 0, 0)
            };
            row.Controls.Add(_chkAutoStart);
            return row;
        }

        private FlowLayoutPanel BuildLoopInfoRow()
        {
            var row = NewRow();
            row.Controls.Add(new Label
            {
                Text = "连续模式：点“开始”→首次框选→自动循环「识别上次区域→打字」，F9 停止，点“重新框选”可换区域。",
                ForeColor = Color.DimGray,
                AutoSize = true,
                MaximumSize = new Size(640, 0),
                Margin = new Padding(0, 2, 0, 2)
            });
            return row;
        }

        private void ApplyStrictState()
        {
            bool enable = !_chkStrict.Checked;
            _chkJitter.Enabled = enable;
            _trkTypo.Enabled = enable;
            _numTypo.Enabled = enable;
        }

        private void UpdateBboxLabel()
        {
            if (!_lastBbox.HasValue)
            {
                _lblBbox.Text = "当前区域：未选择";
                return;
            }
            var r = _lastBbox.Value;
            _lblBbox.Text = $"当前区域：({r.Left}, {r.Top}) - ({r.Right}, {r.Bottom})  尺寸 {r.Width}×{r.Height}";
        }

        private void SetStatus(string msg)
        {
            try
            {
                if (InvokeRequired) { BeginInvoke(new Action(() => SetStatus(msg))); return; }
                // 提示显示期间先挂起，等提示结束后再恢复最新状态，避免一闪而过
                if (_hintTimer != null) { _pendingStatus = msg; return; }
                _lblStatus.Text = msg;
            }
            catch { }
        }

        /// <summary>
        /// 状态栏临时提示：显示若干秒后自动恢复为“就绪”，
        /// 期间不会被后续的“识别中…”之类的短状态立刻冲掉。
        /// </summary>
        private void ShowHint(string message, int durationMs = 8000)
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<string>(m => ShowHint(m, durationMs)), message); }
                catch { }
                return;
            }

            try
            {
                _lblStatus.Text = message;

                if (_hintTimer != null)
                {
                    _hintTimer.Stop();
                    _hintTimer.Dispose();
                }
                _hintTimer = new System.Windows.Forms.Timer { Interval = Math.Max(1000, durationMs) };
                _hintTimer.Tick += (s, e) =>
                {
                    var t = (System.Windows.Forms.Timer)s;
                    t.Stop();
                    t.Dispose();
                    if (_hintTimer == t) _hintTimer = null;

                    string pending = _pendingStatus;
                    _pendingStatus = null;
                    if (!string.IsNullOrEmpty(pending)) SetStatus(pending);
                    else if (_lblStatus.Text == message) _lblStatus.Text = "就绪";
                };
                _hintTimer.Start();
            }
            catch { }
        }

        /// <summary>
        /// 立即结束状态栏提示。用户主动开始/停止时，不应被提示的 8 秒倒计时挡住反馈。
        /// </summary>
        private void ClearHint()
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(ClearHint)); } catch { }
                return;
            }

            if (_hintTimer == null && _pendingStatus == null) return;

            try
            {
                if (_hintTimer != null)
                {
                    _hintTimer.Stop();
                    _hintTimer.Dispose();
                }
            }
            catch { }
            finally
            {
                _hintTimer = null;
                _pendingStatus = null;
            }
        }

        // ---------------- 启动 / 停止 ----------------

        private void Start()
        {
            if (_worker != null && _worker.IsAlive) return;
            ClearHint();
            if (_chkLoop.Checked) { BeginLoop(); return; }

            string content = _txtContent.Text;
            if (string.IsNullOrWhiteSpace(content))
            {
                MessageBox.Show(this, "请先粘贴要输入的内容！", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            _stopEvent.Reset();
            StartTyping(content);
        }

        private TypingConfig BuildConfig()
        {
            double cpu = _cmbUnit.SelectedIndex == 0 ? TextUtils.CharsPerWord : 1.0;
            double speed = Math.Max(1.0, (double)_numSpeed.Value);
            int mode = _cmbMode.SelectedIndex;
            return new TypingConfig
            {
                Cpu = cpu,
                Delay = Math.Max(0.001, 60.0 / (speed * cpu)),
                Jitter = _chkJitter.Checked,
                Countdown = Math.Max(0, (int)_numCountdown.Value),
                Mode = mode == 1 ? "unicode" : mode == 2 ? "clipboard" : "auto",
                NewlineShift = _cmbNewline.SelectedIndex == 0,
                Typo = Math.Max(0.0, Math.Min(0.5, (double)_numTypo.Value / 100.0)),
                Strict = _chkStrict.Checked
            };
        }

        private void StartTyping(string content)
        {
            if (_worker != null && _worker.IsAlive) return;
            var cfg = BuildConfig();
            _btnStart.Enabled = false;
            _btnStop.Enabled = true;
            _btnCapture.Enabled = false;
            _worker = new Thread(() => Run(content, cfg));
            _worker.IsBackground = true;
            _worker.SetApartmentState(ApartmentState.STA);
            _worker.Start();
        }

        private void DoStop()
        {
            _stopEvent.Set();
            _loopActive = false;
            _reselectPending = false;
            StopLoopTimer();
            CancelSelector();
            ClearHint();
            if (_worker != null && _worker.IsAlive) SetStatus("正在停止…");
            else { ResetButtons(); SetStatus("已停止"); }
        }

        private void ResetButtons()
        {
            _btnStart.Enabled = true;
            _btnStop.Enabled = false;
            _btnCapture.Enabled = true;
        }

        private bool SleepExact(double seconds)
        {
            long end = Stopwatch.GetTimestamp() + (long)(seconds * Stopwatch.Frequency);
            while (true)
            {
                if (_stopEvent.IsSet) return false;
                long remain = end - Stopwatch.GetTimestamp();
                if (remain <= 0) return true;
                int ms = (int)Math.Min(2, remain * 1000.0 / Stopwatch.Frequency);
                if (ms < 1) ms = 1;
                Thread.Sleep(ms);
            }
        }

        // ---------------- 打字逻辑 ----------------

        private void Run(string content, TypingConfig cfg)
        {
            content = content.Replace("\r\n", "\n").Replace("\r", "\n");

            for (int i = cfg.Countdown; i > 0; i--)
            {
                if (_stopEvent.IsSet) { Finish("已取消"); return; }
                SetStatus($"{i} 秒后开始，请立即点击目标输入框…");
                if (!SleepExact(1.0)) { Finish("已取消"); return; }
            }

            int total = TextUtils.ElementCount(content);
            bool useUnicode = cfg.Mode == "auto" || cfg.Mode == "unicode";

            var sw = Stopwatch.StartNew();
            bool ok;
            if (useUnicode)
            {
                SetStatus($"Unicode 直输中… 0/{total}（F9 停止）");
                ok = TypeUnicode(content, cfg, total);
            }
            else
            {
                SetStatus($"剪贴板粘贴中… 0/{total}（F9 停止）");
                ok = TypeClipboard(content, cfg, total);
            }
            sw.Stop();

            if (ok && !_stopEvent.IsSet)
            {
                double rate = total / Math.Max(0.001, sw.Elapsed.TotalSeconds) * 60.0 / cfg.Cpu;
                Finish($"输入完成，实测 {rate:0} 字/分（按当前口径）");
            }
            else Finish("已停止");
        }

        private bool TypeUnicode(string text, TypingConfig cfg, int total)
        {
            int idx = 0;
            double typoRate = cfg.Strict ? 0.0 : cfg.Typo;
            foreach (var rune in text.EnumerateRunes())
            {
                if (_stopEvent.IsSet) return false;
                string unit = rune.ToString();
                idx++;

                if (typoRate > 0 && unit != "\n" && unit != "\t" && TextUtils.Chance(typoRate))
                {
                    try
                    {
                        NativeInput.SendUnicodeString(TextUtils.WrongChar(unit), cfg.NewlineShift);
                        if (!SleepExact(TextUtils.RandomDouble(0.15, 0.4))) return false;
                        NativeInput.SendBackspace();
                        if (!SleepExact(TextUtils.RandomDouble(0.05, 0.15))) return false;
                    }
                    catch (InvalidOperationException ex) { SetStatus(ex.Message); return false; }
                }

                long t0 = Stopwatch.GetTimestamp();
                try { NativeInput.SendUnicodeString(unit, cfg.NewlineShift); }
                catch (InvalidOperationException ex) { SetStatus(ex.Message); return false; }
                double cost = (Stopwatch.GetTimestamp() - t0) / (double)Stopwatch.Frequency;

                double d = cfg.Delay;
                if (!cfg.Strict)
                {
                    if (cfg.Jitter) d *= TextUtils.RandomDouble(0.55, 1.45);
                    if ("。！？.!?；;：:".Contains(unit)) d += cfg.Delay * 3;
                    else if (unit == "\n") d += cfg.Delay * 2;
                }
                if (!SleepExact(Math.Max(0.001, d - cost))) return false;

                if (idx % 10 == 0 || idx == total)
                    SetStatus($"Unicode 直输中… {idx}/{total}（F9 停止）");
            }
            return true;
        }

        private bool TypeClipboard(string text, TypingConfig cfg, int total)
        {
            string backup = "";
            try { backup = Clipboard.GetText(); } catch { }
            int done = 0;
            double typoRate = cfg.Strict ? 0.0 : cfg.Typo;

            try
            {
                foreach (var token in TextUtils.Tokenize(text))
                {
                    if (_stopEvent.IsSet) return false;

                    if (token.Kind == "ascii")
                    {
                        string ch = token.Text;
                        if (typoRate > 0 && ch != "\n" && ch != "\t" && TextUtils.Chance(typoRate))
                        {
                            NativeInput.SendUnicodeString(TextUtils.WrongChar(ch), cfg.NewlineShift);
                            if (!SleepExact(TextUtils.RandomDouble(0.15, 0.4))) return false;
                            NativeInput.SendBackspace();
                            if (!SleepExact(TextUtils.RandomDouble(0.05, 0.15))) return false;
                        }

                        long t0 = Stopwatch.GetTimestamp();
                        if (ch == "\n")
                        {
                            if (cfg.NewlineShift) NativeInput.SendShiftVirtualKey(NativeInput.VK_RETURN);
                            else NativeInput.SendVirtualKey(NativeInput.VK_RETURN);
                        }
                        else if (ch == "\t") NativeInput.SendVirtualKey(NativeInput.VK_TAB);
                        else NativeInput.SendUnicodeString(ch, cfg.NewlineShift);
                        double cost = (Stopwatch.GetTimestamp() - t0) / (double)Stopwatch.Frequency;

                        double d = cfg.Delay;
                        if (!cfg.Strict)
                        {
                            if (cfg.Jitter) d *= TextUtils.RandomDouble(0.55, 1.45);
                            if ("。！？.!?；;：:".Contains(ch)) d += cfg.Delay * 3;
                            else if (ch == "\n") d += cfg.Delay * 2;
                        }
                        if (!SleepExact(Math.Max(0.001, d - cost))) return false;
                        done++;
                    }
                    else
                    {
                        foreach (string sub in TextUtils.SplitCjk(token.Text))
                        {
                            if (_stopEvent.IsSet) return false;

                            if (typoRate > 0 && TextUtils.Chance(typoRate))
                            {
                                try
                                {
                                    string first = TextUtils.ToElements(sub)[0];
                                    Clipboard.SetText(TextUtils.WrongChar(first));
                                    Thread.Sleep(20);
                                    NativeInput.SendCtrlV();
                                    Thread.Sleep(50);
                                    NativeInput.SendBackspace();
                                    Thread.Sleep(50);
                                }
                                catch { }
                            }

                            long t0 = Stopwatch.GetTimestamp();
                            try
                            {
                                Clipboard.SetText(sub);
                                Thread.Sleep(10);
                                NativeInput.SendCtrlV();
                                Thread.Sleep(5);
                            }
                            catch { }
                            double cost = (Stopwatch.GetTimestamp() - t0) / (double)Stopwatch.Frequency;

                            double d = cfg.Delay * TextUtils.ElementCount(sub);
                            if (!cfg.Strict && cfg.Jitter) d *= TextUtils.RandomDouble(0.64, 1.36);
                            if (!SleepExact(Math.Max(0.001, d - cost))) return false;
                            done += TextUtils.ElementCount(sub);
                        }
                    }

                    if (done % 10 == 0 || done >= total)
                        SetStatus($"剪贴板粘贴中… {Math.Min(done, total)}/{total}（F9 停止）");
                }
                return true;
            }
            finally
            {
                if (!string.IsNullOrEmpty(backup))
                {
                    try { Clipboard.SetText(backup); } catch { }
                }
            }
        }

        private void Finish(string msg)
        {
            SetStatus(msg);
            try { BeginInvoke(new Action(OnTypingFinished)); } catch { }
        }

        private void OnTypingFinished()
        {
            if (_loopActive)
            {
                if (_reselectPending)
                {
                    _reselectPending = false;
                    _stopEvent.Reset();
                    SetStatus("请重新框选要识别的区域…");
                    Schedule(100, () => LoopCapture());
                    return;
                }
                if (!_stopEvent.IsSet)
                {
                    double sec = (double)_numLoopInterval.Value;
                    SetStatus($"一轮完成，{sec} 秒后自动识别上次区域…（F9 停止）");
                    Schedule((int)(sec * 1000), () => LoopCapture());
                    return;
                }
            }
            EndLoop();
        }

        // ---------------- 循环识别 ----------------

        private void BeginLoop()
        {
            if (_worker != null && _worker.IsAlive) return;
            _stopEvent.Reset();
            _reselectPending = false;
            _loopActive = true;
            _btnStart.Enabled = false;
            _btnStop.Enabled = true;
            _btnCapture.Enabled = false;
            LoopCapture();
        }

        private void LoopCapture()
        {
            if (_stopEvent.IsSet || !_loopActive) { EndLoop(); return; }

            if (_lastBbox.HasValue)
            {
                var r = _lastBbox.Value;
                SetStatus($"复用上次区域 ({r.Left},{r.Top})-({r.Right},{r.Bottom}) 识别中…（F9 停止）");
                _ = OcrCaptureAsync(_lastBbox.Value, true);
                return;
            }

            SetStatus("请框选要识别的区域…（Esc 暂停，F9 停止）");
            try
            {
                _selector = new RegionSelector(bbox => BeginInvoke(new Action(() => LoopRegionSelected(bbox))));
                _selector.Show();
            }
            catch (Exception ex)
            {
                EndLoop();
                MessageBox.Show(this, ex.Message, "框选失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void LoopRegionSelected(Rectangle? bbox)
        {
            _selector = null;
            if (!bbox.HasValue) { EndLoop("已暂停连续识别"); return; }
            if (_stopEvent.IsSet || !_loopActive) { EndLoop(); return; }
            _lastBbox = bbox;
            UpdateBboxLabel();
            SetStatus("正在识别…");
            _ = OcrCaptureAsync(bbox.Value, true);
        }

        private void EndLoop(string msg = null)
        {
            _loopActive = false;
            _reselectPending = false;
            StopLoopTimer();
            CancelSelector();
            if (!string.IsNullOrEmpty(msg)) SetStatus(msg);
            ResetButtons();
        }

        private void ReselectRegion()
        {
            if (!_loopActive)
            {
                MessageBox.Show(this,
                    "「重新框选」用于连续识别中切换区域。\n请先勾选「连续识别打字（循环）」并点开始。",
                    "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            _lastBbox = null;
            UpdateBboxLabel();

            if (_selector != null)
            {
                CancelSelector();
                SetStatus("请重新框选要识别的区域…");
                Schedule(50, () => LoopCapture());
                return;
            }

            if (_worker != null && _worker.IsAlive)
            {
                _reselectPending = true;
                _stopEvent.Set();
                SetStatus("正在切换到新区域，等当前这轮停下…");
                return;
            }

            _stopEvent.Reset();
            SetStatus("请重新框选要识别的区域…");
            LoopCapture();
        }

        private void CancelSelector()
        {
            var sel = _selector;
            _selector = null;
            if (sel != null)
            {
                try { sel.Cancel(); } catch { }
            }
        }

        // ---------------- 单次框选识别 ----------------

        private void OnCapture()
        {
            if (_loopActive)
            {
                MessageBox.Show(this, "正在连续识别中，请先停止。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (_worker != null && _worker.IsAlive)
            {
                MessageBox.Show(this, "正在打字中，请先停止再识别。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            _btnCapture.Enabled = false;
            SetStatus("请拖动鼠标框选要识别的区域…（Esc 取消）");
            try
            {
                _selector = new RegionSelector(bbox => BeginInvoke(new Action(() => SingleRegionSelected(bbox))));
                _selector.Show();
            }
            catch (Exception ex)
            {
                _selector = null;
                _btnCapture.Enabled = true;
                SetStatus("就绪");
                MessageBox.Show(this, ex.Message, "框选失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void SingleRegionSelected(Rectangle? bbox)
        {
            _selector = null;
            if (!bbox.HasValue)
            {
                _btnCapture.Enabled = true;
                SetStatus("已取消框选");
                return;
            }
            _lastBbox = bbox;
            UpdateBboxLabel();
            SetStatus("正在识别…（首次使用需下载模型，请稍候）");
            _ = OcrCaptureAsync(bbox.Value, false);
        }

        // ---------------- OCR 流程 ----------------

        private static Bitmap CaptureScreen(Rectangle bbox)
        {
            var bmp = new Bitmap(bbox.Width, bbox.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
                g.CopyFromScreen(bbox.Left, bbox.Top, 0, 0, bbox.Size, CopyPixelOperation.SourceCopy);
            return bmp;
        }

        private async Task OcrCaptureAsync(Rectangle bbox, bool isLoop)
        {
            Bitmap image;
            try { image = await Task.Run(() => CaptureScreen(bbox)); }
            catch (Exception ex) { OcrFailed(ex.Message, isLoop); return; }

            try
            {
                var engine = OcrEngineFactory.GetEngine();
                string text = await engine.RecognizeAsync(image);
                text = (text ?? "").Replace("\r", "").Trim();
                if (string.IsNullOrEmpty(text))
                {
                    OcrFailed(isLoop ? "未识别到文字，循环已暂停。" : "未识别到文字。请换一个区域重新框选。", isLoop);
                    return;
                }
                // RecognizeAsync 内部是 Task.Run，但 await 之后会回到 UI 线程，
                // 长文本的正则替换会直接卡住界面，因此再切一次线程池。
                string raw = text;
                text = await Task.Run(() => TextUtils.CleanOcrText(raw));

                BeginInvoke(new Action(() =>
                {
                    if (isLoop) LoopOcrDone(text);
                    else SingleOcrDone(text);
                }));
            }
            catch (Exception ex) { OcrFailed(ex.Message, isLoop); }
            finally { image.Dispose(); }
        }

        private void LoopOcrDone(string text)
        {
            if (_stopEvent.IsSet || !_loopActive) { EndLoop(); return; }
            _txtContent.Clear();
            _txtContent.Text = text;
            SetStatus($"识别完成：{text.Length} 字符，准备打字…");
            _stopEvent.Reset();
            StartTyping(text);
        }

        private void SingleOcrDone(string text)
        {
            _btnCapture.Enabled = true;
            string existing = _txtContent.Text;
            if (!string.IsNullOrWhiteSpace(existing))
                _txtContent.AppendText("\n" + text);
            else
                _txtContent.Text = text;
            SetStatus($"识别完成：{text.Length} 字符");
            if (_chkAutoStart.Checked)
            {
                _stopEvent.Reset();
                Schedule(250, () => StartTyping(_txtContent.Text));
            }
        }

        private void OcrFailed(string msg, bool isLoop)
        {
            void Show()
            {
                if (isLoop) EndLoop("识别失败，循环已暂停");
                else { _btnCapture.Enabled = true; SetStatus("识别失败"); }
                MessageBox.Show(this, msg, "识别失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            try { BeginInvoke(new Action(Show)); } catch { }
        }

        // ---------------- 定时器辅助 ----------------

        private void Schedule(int ms, Action action)
        {
            try
            {
                StopLoopTimer();
                _loopTimer = new System.Windows.Forms.Timer { Interval = Math.Max(1, ms) };
                _loopTimer.Tick += (s, e) =>
                {
                    var t = (System.Windows.Forms.Timer)s;
                    t.Stop();
                    t.Dispose();
                    if (_loopTimer == t) _loopTimer = null;
                    action();
                };
                _loopTimer.Start();
            }
            catch { action(); }
        }

        private void StopLoopTimer()
        {
            if (_loopTimer != null)
            {
                try { _loopTimer.Stop(); _loopTimer.Dispose(); } catch { }
                _loopTimer = null;
            }
        }
    }
}
