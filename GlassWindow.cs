using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SnakeScheduler
{
    internal class GlassWindow : Form
    {
        private const int CaptionHeight = 56;
        private const int Grip = 6;
        private const int GetMinMaxInfo = 0x0024, WindowPosChanged = 0x0047, NcCalcSize = 0x0083, NcHitTest = 0x0084, NcPaint = 0x0085, NcActivate = 0x0086;
        private const int DwmNcRenderingPolicy = 2, DwmDarkMode = 20, DwmCornerPreference = 33, DwmBorderColor = 34;
        private static readonly Color FrameLine = Color.FromArgb(62, 43, 89);
        private readonly CaptionSurface caption;
        private readonly Panel content;
        private readonly CaptionButton minimize, maximize, close;
        private bool nativeRounding, regionPending;
        private Size regionSize;
        private int regionRadius;
        protected Bitmap BrandImage { get; set; }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int length);
        [DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr hwnd);
        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

        internal GlassWindow()
        {
            SetStyle(ControlStyles.ResizeRedraw, true);
            AutoScaleMode = AutoScaleMode.Dpi;
            caption = new CaptionSurface(this);
            content = new Panel { BackColor = Color.FromArgb(18, 12, 31) };
            minimize = new CaptionButton("最小化", 0, () => WindowState = FormWindowState.Minimized);
            maximize = new CaptionButton("最大化", 1, ToggleSize);
            close = new CaptionButton("关闭", 2, Close);
            caption.Controls.AddRange(new Control[] { minimize, maximize, close });
            Controls.Add(content);
            Controls.Add(caption);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.Style = (cp.Style & ~0x00C00000) | 0x00040000 | 0x00080000 | 0x00020000 | 0x00010000;
                cp.ExStyle &= ~0x00000100;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            nativeRounding = SetFrameAttribute(DwmCornerPreference, 2);
            if (nativeRounding)
            {
                SetFrameAttribute(DwmDarkMode, 1);
                SetFrameAttribute(DwmBorderColor, ColorTranslator.ToWin32(FrameLine));
            }
            else
            {
                // Windows 10 does not support DWM border colors. Use our own frame
                // without removing the resize styles used by Windows hit testing.
                SetFrameAttribute(DwmNcRenderingPolicy, 1); // DWMNCRP_DISABLED
            }
            LayoutChrome();
        }

        private bool SetFrameAttribute(int attribute, int value)
        {
            return DwmSetWindowAttribute(Handle, attribute, ref value, sizeof(int)) == 0;
        }

        internal void SetContent(Control body)
        {
            body.Dock = DockStyle.Fill;
            content.Controls.Add(body);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && BrandImage != null)
            {
                BrandImage.Dispose();
                BrandImage = null;
            }
        }

        private void ToggleSize()
        {
            WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;
        }

        private int Ui(int px)
        {
            return Math.Max(1, (int)Math.Round(px * DeviceDpi / 96.0));
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            LayoutChrome();
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            LayoutChrome();
        }

        private void LayoutChrome()
        {
            if (caption == null || content == null || close == null || !IsHandleCreated ||
                WindowState == FormWindowState.Minimized) return;
            int w = ClientSize.Width, h = ClientSize.Height;
            if (w < 1 || h < 1) return;
            bool expanded = WindowState == FormWindowState.Maximized;
            int border = expanded ? 0 : Ui(Grip), height = Ui(CaptionHeight);
            caption.Bounds = new Rectangle(0, 0, w, height);
            content.Bounds = new Rectangle(border, height, Math.Max(0, w-2*border), Math.Max(0,h-height-border));
            int width = Ui(37), gap = Ui(7), top = Ui(13), right = w-Ui(13);
            foreach (CaptionButton button in new[] { close, maximize, minimize })
            {
                right -= width;
                button.Bounds = new Rectangle(right, top, width, Ui(30));
                right -= gap;
            }
            maximize.SetExpanded(expanded);
            QueueFrameRegion();
            caption.Invalidate();
        }

        private void QueueFrameRegion()
        {
            if (nativeRounding || regionPending) return;
            regionPending = true;
            // Updating Region sends another window position message. Wait for WinForms
            // to finish maximize/restore before applying the new region.
            BeginInvoke((MethodInvoker)delegate
            {
                regionPending = false;
                if (IsDisposed || !IsHandleCreated || WindowState == FormWindowState.Minimized) return;
                if (WindowState == FormWindowState.Maximized)
                {
                    if (Region != null) Region = null;
                    return;
                }
                Size size = ClientSize;
                int radius = Ui(12);
                if (size.Width < 1 || size.Height < 1 || (Region != null && size == regionSize && radius == regionRadius)) return;
                regionSize = size;
                regionRadius = radius;
                using (var shape = Round(new RectangleF(0, 0, size.Width, size.Height), radius))
                    Region = new Region(shape);
            });
        }

        protected override void WndProc(ref Message m)
        {
            NativeRect restored;
            if (m.Msg == WindowPosChanged && WindowState != FormWindowState.Normal &&
                !IsZoomed(m.HWnd) && !IsIconic(m.HWnd) && GetWindowRect(m.HWnd, out restored))
            {
                base.WndProc(ref m);
                // WinForms can add the invisible sizing frame to the restored size.
                // The native restore bounds already include the full custom window.
                var target = new Size(restored.Right - restored.Left, restored.Bottom - restored.Top);
                if (WindowState == FormWindowState.Normal && target.Width > 0 && target.Height > 0 && Size != target)
                    Size = target;
                return;
            }
            if (m.Msg == GetMinMaxInfo)
            {
                base.WndProc(ref m);
                var screen = Screen.FromHandle(m.HWnd);
                Rectangle work = screen.WorkingArea;
                var sizes = (MinMaxInfo)Marshal.PtrToStructure(m.LParam, typeof(MinMaxInfo));
                sizes.MaxPosition = new Point(work.Left - screen.Bounds.Left, work.Top - screen.Bounds.Top);
                sizes.MaxSize = work.Size;
                Marshal.StructureToPtr(sizes, m.LParam, false);
                return;
            }
            if (m.Msg == NcCalcSize) // Use the complete window for our own frame.
            {
                m.Result = IntPtr.Zero;
                return;
            }
            if (m.Msg == NcPaint && !nativeRounding)
            {
                m.Result = IntPtr.Zero;
                return;
            }
            if (m.Msg == NcActivate)
            {
                m.LParam = new IntPtr(-1); // Do not repaint the system frame on activation changes.
                base.WndProc(ref m);
                return;
            }
            if (m.Msg == NcHitTest && caption != null && close != null)
            {
                long pos = m.LParam.ToInt64();
                Point point = PointToClient(new Point(unchecked((short)pos), unchecked((short)(pos >> 16))));
                int result = 1;
                if (WindowState != FormWindowState.Maximized)
                {
                    int grip = Ui(Grip);
                    bool left = point.X < grip, right = point.X >= ClientSize.Width-grip;
                    bool top = point.Y < grip, bottom = point.Y >= ClientSize.Height-grip;
                    if (top) result = left ? 13 : right ? 14 : 12;
                    else if (bottom) result = left ? 16 : right ? 17 : 15;
                    else if (left) result = 10;
                    else if (right) result = 11;
                }
                if (result == 1 && point.Y < caption.Bottom &&
                    !minimize.Bounds.Contains(point) && !maximize.Bounds.Contains(point) && !close.Bounds.Contains(point))
                    result = 2; // Native drag, double click and window menu.
                m.Result = new IntPtr(result);
                return;
            }
            base.WndProc(ref m);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MinMaxInfo
        {
            public Point Reserved;
            public Size MaxSize;
            public Point MaxPosition;
            public Size MinTrackSize, MaxTrackSize;
        }

        private static GraphicsPath Round(RectangleF box, float radius)
        {
            float size = Math.Min(radius*2, Math.Min(box.Width, box.Height));
            var path = new GraphicsPath();
            path.AddArc(box.Left, box.Top, size, size, 180, 90);
            path.AddArc(box.Right-size, box.Top, size, size, 270, 90);
            path.AddArc(box.Right-size, box.Bottom-size, size, size, 0, 90);
            path.AddArc(box.Left, box.Bottom-size, size, size, 90, 90);
            path.CloseFigure();
            return path;
        }

        private static void PaintWash(Graphics g, Rectangle bounds)
        {
            using (var wash = new LinearGradientBrush(bounds, Color.FromArgb(29,20,48), Color.FromArgb(14,10,25), 14f))
                g.FillRectangle(wash, bounds);
        }

        private sealed class CaptionSurface : Panel
        {
            private readonly GlassWindow owner;
            internal CaptionSurface(GlassWindow owner)
            {
                this.owner = owner;
                DoubleBuffered = true;
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == NcHitTest) { m.Result = new IntPtr(-1); return; }
                base.WndProc(ref m);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                if (Width < 2 || Height < 2) return;
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                PaintWash(g, ClientRectangle);
                if (!owner.nativeRounding && owner.WindowState != FormWindowState.Maximized)
                {
                    float corner = owner.Ui(12)*2-1;
                    using (var edge = new Pen(FrameLine))
                    {
                        g.DrawArc(edge, .5f, .5f, corner, corner, 180, 90);
                        g.DrawLine(edge, .5f+corner/2, .5f, Width-.5f-corner/2, .5f);
                        g.DrawArc(edge, Width-.5f-corner, .5f, corner, corner, 270, 90);
                    }
                }
                using (var line = new Pen(Color.FromArgb(47,33,71)))
                    g.DrawLine(line, 0, Height-1, Width, Height-1);

                Func<int, int> ui = owner.Ui;
                var icon = new Rectangle(ui(19), ui(14), ui(29), ui(29));
                using (var sticker = Round(icon, ui(10)))
                using (var tint = new LinearGradientBrush(icon, Color.FromArgb(95,47,174), Color.FromArgb(57,30,110), 56f))
                    g.FillPath(tint, sticker);
                if(owner.BrandImage!=null)
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(owner.BrandImage, Rectangle.Inflate(icon,-ui(3),-ui(3)));
                }
                using (var title = new Font("Microsoft YaHei UI", 11, FontStyle.Bold))
                    TextRenderer.DrawText(g,"蛇蝎调度工具箱",title,new Rectangle(ui(57),0,ui(134),Height),
                        Color.FromArgb(237,222,255),TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter);
                var chip = new RectangleF(ui(193),ui(17),ui(74),ui(23));
                using (var shape = Round(chip,ui(11)))
                using (var fill = new SolidBrush(Color.FromArgb(115,78,50,129)))
                using (var edge = new Pen(Color.FromArgb(113,127,92,188)))
                {
                    g.FillPath(fill,shape);
                    g.DrawPath(edge,shape);
                }
                using (var subtitle = new Font("Microsoft YaHei UI", 8.5f))
                    TextRenderer.DrawText(g,"CORE LAB",subtitle,Rectangle.Round(chip),Color.FromArgb(221,197,255),
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
        }

        private sealed class CaptionButton : Button
        {
            private readonly int kind;
            private bool hovered, pressed, expanded;

            internal CaptionButton(string label, int kind, Action action)
            {
                this.kind = kind;
                Text = label;
                AccessibleName = label;
                FlatStyle = FlatStyle.Flat;
                FlatAppearance.BorderSize = 0;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                    ControlStyles.OptimizedDoubleBuffer, true);
                Click += (s,e) => action();
                MouseEnter += (s,e) => { hovered = true; Invalidate(); };
                MouseLeave += (s,e) => { hovered = pressed = false; Invalidate(); };
                MouseDown += (s,e) => { pressed = e.Button == MouseButtons.Left; Invalidate(); };
                MouseUp += (s,e) => { pressed = false; Invalidate(); };
            }

            internal void SetExpanded(bool value)
            {
                if (expanded == value) return;
                expanded = value;
                Text = AccessibleName = expanded ? "还原" : "最大化";
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                if (Width < 4 || Height < 4) return;
                Graphics g = e.Graphics;
                g.Clear(Color.FromArgb(16,11,28));
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float dpi = DeviceDpi/96f, x = Width/2f, y = Height/2f;
                bool hotClose = kind == 2 && hovered;
                Color plate = hotClose ? Color.FromArgb(pressed ? 201 : 255, 165,50,70) :
                    hovered ? Color.FromArgb(pressed ? 188 : 230,112,75,170) : Color.FromArgb(130,54,33,89);
                using (var outline = Round(new RectangleF(.5f,.5f,Width-1f,Height-1f),9*dpi))
                using (var fill = new SolidBrush(plate))
                using (var edge = new Pen(hotClose ? Color.FromArgb(179,56,76) : Color.FromArgb(124,113,79,162)))
                {
                    g.FillPath(fill,outline);
                    g.DrawPath(edge,outline);
                }
                using (var pen = new Pen(hotClose ? Color.White : Color.FromArgb(231,212,251),1.1f*dpi))
                {
                    float n = 4.4f*dpi;
                    if (kind == 0) g.DrawLine(pen,x-n,y+2*dpi,x+n,y+2*dpi);
                    else if (kind == 2) { g.DrawLine(pen,x-n,y-n,x+n,y+n); g.DrawLine(pen,x-n,y+n,x+n,y-n); }
                    else if (!expanded) g.DrawRectangle(pen,x-n,y-n,n*2,n*2);
                    else
                    {
                        float offset = 2.5f*dpi;
                        g.DrawLines(pen,new[] {new PointF(x-n+offset,y-n+offset),
                            new PointF(x-n+offset,y-n),new PointF(x+n,y-n),
                            new PointF(x+n,y+n-offset),new PointF(x+n-offset,y+n-offset)});
                        g.DrawRectangle(pen,x-n,y-n+offset,n*2-offset,n*2-offset);
                    }
                }
                if (Focused && ShowFocusCues)
                    ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(ClientRectangle,-4,-4));
            }
        }
    }
}
