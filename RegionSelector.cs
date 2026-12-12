using System;
using System.Drawing;
using System.Windows.Forms;

namespace AutoTyperNative
{
    /// <summary>
    /// 全屏半透明框选遮罩，对应 Python 版 RegionSelector。
    /// </summary>
    internal sealed class RegionSelector : Form
    {
        private readonly Action<Rectangle?> _onSelect;
        private Point? _start;
        private Point _current;
        private bool _dragging;
        private bool _closed;

        public RegionSelector(Action<Rectangle?> onSelect)
        {
            _onSelect = onSelect;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = SystemInformation.VirtualScreen;
            BackColor = Color.Black;
            Opacity = 0.35;
            TopMost = true;
            ShowInTaskbar = false;
            Cursor = Cursors.Cross;
            KeyPreview = true;
            DoubleBuffered = true;
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            Focus();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) { base.OnMouseDown(e); return; }
            _start = e.Location;
            _current = e.Location;
            _dragging = true;
            Invalidate();
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_dragging)
            {
                _current = e.Location;
                Invalidate();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || !_dragging || !_start.HasValue)
            {
                base.OnMouseUp(e);
                return;
            }
            _dragging = false;
            Point p0 = _start.Value;
            Point p1 = e.Location;
            _start = null;

            if (Math.Abs(p1.X - p0.X) < 5 || Math.Abs(p1.Y - p0.Y) < 5)
            {
                CloseWith(null);
                base.OnMouseUp(e);
                return;
            }

            int left = Math.Min(p0.X, p1.X) + Bounds.Left;
            int top = Math.Min(p0.Y, p1.Y) + Bounds.Top;
            int right = Math.Max(p0.X, p1.X) + Bounds.Left;
            int bottom = Math.Max(p0.Y, p1.Y) + Bounds.Top;
            CloseWith(Rectangle.FromLTRB(left, top, right, bottom));
            base.OnMouseUp(e);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape)
            {
                CloseWith(null);
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            using (var font = new Font("Microsoft YaHei", 16, FontStyle.Bold))
            using (var brush = new SolidBrush(Color.White))
            {
                g.DrawString("拖动鼠标框选要识别的区域，按 Esc 取消",
                    font, brush, new PointF(ClientSize.Width / 2f - 230, 50));
            }

            if (_start.HasValue && _dragging)
            {
                var rect = Rectangle.FromLTRB(
                    Math.Min(_start.Value.X, _current.X), Math.Min(_start.Value.Y, _current.Y),
                    Math.Max(_start.Value.X, _current.X), Math.Max(_start.Value.Y, _current.Y));
                using (var pen = new Pen(Color.FromArgb(0, 224, 255), 2))
                    g.DrawRectangle(pen, rect);
            }
        }

        public void Cancel()
        {
            CloseWith(null, false);
        }

        private void CloseWith(Rectangle? bbox, bool notify = true)
        {
            if (_closed) return;
            _closed = true;
            try { Hide(); } catch { }
            try { Close(); } catch { }
            if (notify) _onSelect?.Invoke(bbox);
        }
    }
}
