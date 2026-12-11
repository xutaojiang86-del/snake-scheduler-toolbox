using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SnakeScheduler
{
    internal sealed class StartupSurface : Control
    {
        private const uint GetClientAreaAnimation = 0x1042;
        private readonly Bitmap logo;
        private readonly Font title = new Font("Microsoft YaHei UI", 20, FontStyle.Bold);
        private readonly Font subtitle = new Font("Consolas", 9);
        private readonly Stopwatch shown = new Stopwatch();
        private readonly Timer timer = new Timer { Interval = 33 };
        private readonly bool animate;
        private bool complete;

        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
        private static extern bool SystemParametersInfo(uint action, uint param, out int value, uint flags);

        internal StartupSurface(Bitmap logo)
        {
            this.logo = logo;
            BackColor = Color.FromArgb(18,12,31);
            Text = AccessibleName = "蛇蝎调度工具箱正在载入";
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Opaque, true);
            int enabled;
            animate = !SystemParametersInfo(GetClientAreaAnimation, 0, out enabled, 0) || enabled != 0;
            timer.Tick += (s,e)=>{
                if (complete && (!Visible || shown.ElapsedMilliseconds >= MinimumDuration))
                    Dispose();
                else if (animate && Visible)
                    Invalidate(Stage);
            };
        }

        internal void Complete()
        {
            if (complete) return;
            complete = true;
            if (!Visible || shown.ElapsedMilliseconds >= MinimumDuration) Dispose();
            else timer.Start();
        }

        private int MinimumDuration { get { return animate ? 420 : 250; } }
        private float PixelScale { get { return DeviceDpi / 96f; } }
        private int Px(int size) { return (int)Math.Round(size * PixelScale); }
        private Rectangle Stage
        {
            get { return new Rectangle(Width/2-Px(198), Height/2-Px(155), Px(396), Px(260)); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 2 || Height < 2) return;
            if (!shown.IsRunning)
            {
                shown.Start();
                if (animate) timer.Start();
            }
            Graphics g = e.Graphics;
            using (var wash = new LinearGradientBrush(ClientRectangle,
                Color.FromArgb(32,19,48),Color.FromArgb(10,7,17),123f))
                g.FillRectangle(wash,e.ClipRectangle);
            if (!e.ClipRectangle.IntersectsWith(Stage)) return;

            float s = PixelScale;
            long elapsed = shown.ElapsedMilliseconds;
            float ease = animate ? 1f-(float)Math.Pow(1-Math.Min(1,elapsed/330d),3) : 1f;
            double wave = animate ? elapsed * (2*Math.PI/2200d) : 0.75;
            PointF center = new PointF(Width/2f,Height/2f-(67+6*(1-ease))*s);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            PaintLens(g,center,s*(0.90f+0.10f*ease),wave);

            var format = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;
            int mid = Height/2;
            TextRenderer.DrawText(g,"蛇蝎调度工具箱",title,new Rectangle(0,mid+Px(14),Width,Px(42)),
                Color.FromArgb(245,233,255),format);
            TextRenderer.DrawText(g,"C O R E   L A B   /   S C H E D U L E R",subtitle,
                new Rectangle(0,mid+Px(55),Width,Px(22)),Color.FromArgb(182,155,211),format);

            var track = new RectangleF(Width/2f-66*s,mid+92*s,132*s,2*s);
            using(var rail = new SolidBrush(Color.FromArgb(66,46,89)))g.FillRectangle(rail,track);
            float travel = animate ? (float)(0.5-0.5*Math.Cos(wave)) : 0.5f;
            var scan = new RectangleF(track.X+travel*96*s,track.Y,36*s,track.Height);
            using(var accent = new LinearGradientBrush(scan,Color.FromArgb(128,65,199),Color.FromArgb(229,194,255),0f))
                g.FillRectangle(accent,scan);
        }

        private void PaintLens(Graphics g, PointF c, float s, double wave)
        {
            // The same contours continue into the glass, with a magnified bend.
            using(var thread = new Pen(Color.FromArgb(90,95,59,134),s))
                Contours(g,thread,c,s,false);
            using(var outline = LensPath(c,s,wave))
            using(var inner = LensPath(c,0.948f*s,wave))
            {
                RectangleF bounds = outline.GetBounds();
                using(var shadow = new SolidBrush(Color.FromArgb(100,5,3,11)))
                {
                    var state = g.Save();
                    g.TranslateTransform(0,3*s);
                    g.FillPath(shadow,outline);
                    g.Restore(state);
                }

                using(var glass = new LinearGradientBrush(bounds,Color.FromArgb(210,68,45,100),Color.FromArgb(218,23,14,42),68f))
                {
                    glass.InterpolationColors = new ColorBlend {
                        Positions = new[]{0f,0.40f,0.73f,1f},
                        Colors = new[]{Color.FromArgb(210,111,78,151),Color.FromArgb(210,54,33,89),
                            Color.FromArgb(205,29,17,48),Color.FromArgb(225,64,34,99)}
                    };
                    g.FillPath(glass,outline);
                }

                float highlight = (float)(0.32+0.16*Math.Sin(wave));
                var clip = g.Save();
                g.SetClip(outline,CombineMode.Intersect);
                using(var bent = new Pen(Color.FromArgb(106,173,131,227),1.3f*s))
                    Contours(g,bent,c,s,true);
                using(var reflection = new LinearGradientBrush(bounds,Color.Transparent,Color.Transparent,57f))
                {
                    reflection.InterpolationColors = new ColorBlend {
                        Positions = new[]{0f,highlight-0.13f,highlight,highlight+0.16f,1f},
                        Colors = new[]{Color.Transparent,Color.FromArgb(17,188,149,245),Color.FromArgb(113,235,216,255),
                            Color.FromArgb(20,163,112,229),Color.Transparent}
                    };
                    g.FillRectangle(reflection,bounds);
                }
                g.Restore(clip);

                using(var lowerEdge = new Pen(Color.FromArgb(128,171,102,233),1.4f*s))
                    g.DrawPath(lowerEdge,outline);
                using(var rim = new LinearGradientBrush(bounds,Color.Transparent,Color.Transparent,105f))
                {
                    rim.InterpolationColors = new ColorBlend {
                        Positions = new[]{0f,highlight,0.69f,1f},
                        Colors = new[]{Color.FromArgb(108,206,153,255),Color.FromArgb(236,247,234,255),
                            Color.FromArgb(43,141,100,218),Color.FromArgb(186,165,119,249)}
                    };
                    using(var specular = new Pen(rim,1.9f*s))g.DrawPath(specular,outline);
                }
                using(var lip = new Pen(Color.FromArgb(77,224,206,255),s))g.DrawPath(lip,inner);
            }

            if(logo!=null)
            {
                var frame = Rectangle.Round(new RectangleF(c.X-44*s,c.Y-44*s,88*s,88*s));
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(logo,frame);
                g.PixelOffsetMode = PixelOffsetMode.Default;
            }
        }

        private static GraphicsPath LensPath(PointF c, float s, double wave)
        {
            var points = new PointF[32];
            for(int i=0;i<points.Length;i++)
            {
                double a = 2*Math.PI*i/points.Length;
                double x = Math.Cos(a), y = Math.Sin(a);
                // A rounded square with a low amplitude travelling wave at its rim.
                double r = 1+0.033*Math.Sin(3*a-wave)+0.019*Math.Cos(2*a+wave);
                points[i] = new PointF(c.X+(float)(63*s*r*Math.Sign(x)*Math.Pow(Math.Abs(x),0.66)),
                    c.Y+(float)(58*s*r*Math.Sign(y)*Math.Pow(Math.Abs(y),0.66)));
            }
            var path = new GraphicsPath();
            path.AddClosedCurve(points,0.53f);
            return path;
        }

        private static void Contours(Graphics g, Pen pen, PointF c, float s, bool throughLens)
        {
            for(int i=0;i<4;i++)
            {
                float y = c.Y+(i-1.5f)*11*s;
                float bend = (throughLens ? 37 : 18)*s;
                g.DrawBezier(pen,c.X-186*s,y+30*s,c.X-52*s,y+bend,
                    c.X+31*s,y-bend,c.X+186*s,y-26*s);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Dispose();
                title.Dispose();
                subtitle.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
