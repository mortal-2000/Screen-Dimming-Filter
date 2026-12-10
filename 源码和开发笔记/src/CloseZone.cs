// 屏幕下方的「拖到此处关闭」提示区：弹入、发光、命中判定。

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ScreenDimmer
{
    // ---- 拖到这里的关闭区 ---------------------------------------------------
    // 拖悬浮球的时候，屏幕底边中间浮起一片红色光晕，中间一句「拖到此处隐藏」。
    // 逐像素 alpha 的分层窗口（UpdateLayeredWindow）：光晕是真的从中心淡到全透明，
    // 不是一块半透明色板，椭圆外面那圈不占任何像素、也不吃点击。
    // WS_EX_TRANSPARENT 保证它永远不碰鼠标 —— 拖动期间鼠标属于悬浮球。
    sealed class CloseZone : Form
    {
        const int HeightDip = 150;
        const float WidthShare = 0.42f;

        // 光晕逐像素算：光源在窗口下沿外边一点点，往上按 pow 衰减。
        // 不用 PathGradientBrush —— 它的插值在这个尺寸上会画出硬边和色块。
        // 本轮整体压到原来的 60%（用户觉得刺眼），球拖到上面时再回 20%：
        // 0.86 × 0.6 = 0.52，0.52 × 1.2 = 0.62。
        // 用户又说「拖到此处关闭」太不显眼：红色整体提亮（0.52 → 0.60、0.62 → 0.72）。
        const float GlowCore = 0.60f;   // 中心最大不透明度
        const float GlowHot = 0.72f;
        const float Falloff = 1.35f;
        static readonly Color CoreColor = Color.FromArgb(255, 74, 44);   // 中心偏橙红
        static readonly Color EdgeColor = Color.FromArgb(190, 26, 12);   // 边缘偏暗红

        // 文字跟着一起淡：alpha 238 → 143（-40%），悬停态 171（+20%）。
        // 红色提亮后字反而更该压下去（用户要求“字体透明度降低一些”）：
        // 143 → 116，悬停 171 → 142。
        static readonly Color Label = Color.FromArgb(116, 244, 239, 234);
        static readonly Color LabelHot = Color.FromArgb(142, 252, 255, 250);

        Bitmap face;
        Size faceSize;
        bool faceHot;
        bool hot;
        Rectangle area;      // 本次展示用的矩形（工作区或整屏），显示期间不再变，避免拖动时底线跳一下

        internal CloseZone()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            // 自己画到位图里交给 UpdateLayeredWindow，这里不让 WinForms 擦背景
            SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint, true);
        }

        // 不抢焦点：拖动球的时候焦点必须留在球上
        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00080000   // WS_EX_LAYERED
                            | 0x00000020   // WS_EX_TRANSPARENT（鼠标穿透）
                            | 0x08000000   // WS_EX_NOACTIVATE
                            | 0x00000080   // WS_EX_TOOLWINDOW
                            | 0x00000008;  // WS_EX_TOPMOST
                return cp;
            }
        }

        // 光晕的窗口矩形：贴工作区底边、水平居中
        internal static Rectangle Bands(Rectangle area)
        {
            int w = (int)Math.Round(area.Width * WidthShare);
            w = Math.Max(360, Math.Min(area.Width, w));
            int h = Math.Min(UiScale.Px(HeightDip), area.Height / 3);
            return new Rectangle(area.Left + (area.Width - w) / 2, area.Bottom - h, w, h);
        }

        // 底边该贴哪儿：任务栏在底下露着就贴工作区底边，没露（自动隐藏/被收起/这条边本来就没任务栏）
        // 就一路贴到屏幕最下端 —— 否则中间会空着一条和任务栏一样高的缝。
        internal static Rectangle AreaAt(Point cursor)
        {
            Screen screen = Screen.FromPoint(cursor);
            Rectangle work = screen.WorkingArea;
            Rectangle full = screen.Bounds;
            if (work.Bottom >= full.Bottom) return work;   // 底下本来就没东西占位
            return BarShowsAtBottom(screen, full) ? work : full;
        }

        // 任务栏此刻是不是真的露在这一屏的下边缘。自动隐藏时窗口整个滑到屏幕外（Top 顶到屏幕下沿），
        // 或者在屏幕外只剩两三个像素，那都不算“露着”。
        static bool BarShowsAtBottom(Screen screen, Rectangle full)
        {
            IntPtr tray = FindWindow("Shell_TrayWnd", null);
            if (tray == IntPtr.Zero) return false;
            if (!IsWindowVisible(tray)) return false;
            if (Screen.FromHandle(tray).Bounds != screen.Bounds) return false;   // 任务栏不在这一屏
            WindowRect r;
            if (!GetWindowRect(tray, out r)) return false;
            return r.Top < full.Bottom - 8 && r.Bottom >= full.Bottom - 2;
        }

        // 落点判定：光晕是椭圆的，四个角是空的，不该算进去
        internal static bool Hit(Rectangle area, Point p)
        {
            Rectangle box = Bands(area);
            if (!box.Contains(p)) return false;
            float rx = box.Width * 0.5f;
            float ry = box.Height * 0.62f;
            float dx = (p.X - (box.X + box.Width * 0.5f)) / rx;
            float dy = (p.Y - (box.Y + box.Height * 0.78f)) / ry;
            return dx * dx + dy * dy <= 1f;
        }

        internal bool Hot { get { return hot; } }

        // 判定用同一块矩形：拖动期间以显示时算下的为准，任务栏中途弹出来也不会让底线跳一下
        internal bool Contains(Point p)
        {
            if (area.Width <= 0) area = AreaAt(p);
            return Hit(area, p);
        }

        // 第一次用到才建窗口：平时这个类完全不存在于窗口列表里
        internal void ShowAt(Point cursor)
        {
            area = AreaAt(cursor);
            Rectangle box = Bands(area);
            if (Bounds != box) Bounds = box;          // 换屏幕/改分辨率时重摆
            hot = Hit(area, cursor);
            IntPtr created = Handle;                   // 先把句柄建出来再往上推位图
            GC.KeepAlive(created);
            ApplyFace();
            if (!Visible) Show();
        }

        internal void Track(Point cursor)
        {
            if (!Visible) { ShowAt(cursor); return; }
            bool inside = Hit(area, cursor);
            if (inside == hot) return;
            hot = inside;
            ApplyFace();
        }

        internal void HideZone()
        {
            hot = false;
            if (Visible) Hide();
        }

        // 平时不画：窗口内容全部来自 UpdateLayeredWindow
        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) { }

        protected override void Dispose(bool disposing)
        {
            if (disposing && face != null) { face.Dispose(); face = null; }
            base.Dispose(disposing);
        }

        void ApplyFace()
        {
            if (!IsHandleCreated) return;
            Size s = ClientSize;
            if (s.Width <= 0 || s.Height <= 0) return;
            if (face == null || faceSize != s || faceHot != hot)
            {
                if (face != null) face.Dispose();
                face = Render(s, hot);
                faceSize = s;
                faceHot = hot;
            }
            Push(face);
        }

        // 一片从屏幕底边升起来的红光 + 一行字
        static Bitmap Render(Size size, bool on)
        {
            int w = size.Width, h = size.Height;
            Bitmap bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);

            float cx = w * 0.5f;
            float cy = h * 1.02f;           // 光源在窗底边稍下方
            float rx = w * 0.55f;
            float ry = h * 1.12f;           // 竖向拉长，光从底边一路淡到窗口顶
            float amp = on ? GlowHot : GlowCore;

            BitmapData data = bmp.LockBits(new Rectangle(0, 0, w, h),
                ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            try
            {
                byte[] buf = new byte[w * h * 4];
                for (int y = 0; y < h; y++)
                {
                    float dy = (y - cy) / ry;
                    int row = y * w * 4;
                    for (int x = 0; x < w; x++)
                    {
                        float dx = (x - cx) / rx;
                        float d2 = dx * dx + dy * dy;
                        if (d2 >= 1f) continue;
                        float d = (float)Math.Sqrt(d2);
                        float k = 1f - d;
                        float a = (float)Math.Pow(k, Falloff) * amp;
                        int ai = (int)(a * 255f);
                        if (ai <= 0) continue;
                        int ri = EdgeColor.R + (CoreColor.R - EdgeColor.R) * (int)(k * 255f) / 255;
                        int gi = EdgeColor.G + (CoreColor.G - EdgeColor.G) * (int)(k * 255f) / 255;
                        int bi = EdgeColor.B + (CoreColor.B - EdgeColor.B) * (int)(k * 255f) / 255;
                        int i = row + x * 4;
                        buf[i + 0] = (byte)(bi * ai / 255);     // PArgb 预乘
                        buf[i + 1] = (byte)(gi * ai / 255);
                        buf[i + 2] = (byte)(ri * ai / 255);
                        buf[i + 3] = (byte)ai;
                    }
                }
                Marshal.Copy(buf, 0, data.Scan0, buf.Length);
            }
            finally { bmp.UnlockBits(data); }

            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                // 红光最下沿一道白色纺锤高光：叠在红晕上像被照亮的边，
                // 两层（软光 + 亮芯）叠出“细但不虚”的样子。
                DrawSpindle(g, w, h);
                // 注意：Skin.F 返回的是缓存共享的 Font，绝对不能 Dispose
                Ink.Text(g, "拖到此处关闭",
                    Skin.F(on ? 15.5f : 15f, FontStyle.Regular),
                    on ? LabelHot : Label,
                    new RectangleF(0f, h * 0.60f, w, h * 0.22f),
                    StringAlignment.Center, true);
            }
            return bmp;
        }

        // 修长纺锤状高光：水平线性渐变、两端 alpha 归零，轮廓用椭圆所以两头自然收尖。
        // 外层宽而淡（28% 宽、Px(7) 高），内层窄而亮（15% 宽、Px(3.2) 高），两层中心都压在
        // 窗口最下端（= 红色区域的底线）上：底边下面那半截本来就在屏幕外，露出来的是上半边，
        // 像一道贴着屏幕底边透出来的亮线。用户嫌细、嫌不亮：外层/内层各加粗一档、内层再提亮。
        static void DrawSpindle(Graphics g, int w, int h)
        {
            float line = h;                       // 红色区域的底线就是窗口底边
            float outerH = UiScale.Px(7.0f);
            float innerH = UiScale.Px(3.2f);
            Spindle(g, (w - w * 0.28f) * 0.5f, line + outerH * 0.5f, w * 0.28f, outerH, 148);
            Spindle(g, (w - w * 0.15f) * 0.5f, line + innerH * 0.5f, w * 0.15f, innerH, 236);
        }

        static void Spindle(Graphics g, float x, float bottom, float w, float h, int alpha)
        {
            if (w < 2f || h < 1f) return;
            RectangleF box = new RectangleF(x, bottom - h, w, h);
            using (GraphicsPath path = new GraphicsPath())
            {
                path.AddEllipse(box);
                using (LinearGradientBrush brush = new LinearGradientBrush(
                    new RectangleF(box.X, box.Y, w, Math.Max(1f, h)),
                    Color.FromArgb(0, 255, 255, 255), Color.FromArgb(0, 255, 255, 255),
                    LinearGradientMode.Horizontal))
                {
                    ColorBlend blend = new ColorBlend(3);
                    blend.Colors = new[]
                    {
                        Color.FromArgb(0, 255, 255, 255),
                        Color.FromArgb(alpha, 255, 255, 255),
                        Color.FromArgb(0, 255, 255, 255)
                    };
                    blend.Positions = new[] { 0f, 0.5f, 1f };
                    brush.InterpolationColors = blend;
                    g.FillPath(brush, path);
                }
            }
        }

        // 把位图按预乘 alpha 推进分层窗口
        void Push(Bitmap bmp)
        {
            IntPtr screen = Gdi.GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero) return;
            IntPtr dc = IntPtr.Zero, dib = IntPtr.Zero, bits = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                int w = bmp.Width, h = bmp.Height;
                dc = Gdi.CreateCompatibleDC(screen);
                if (dc == IntPtr.Zero) return;
                dib = Gdi.CreateDib(dc, w, h, out bits);
                if (dib == IntPtr.Zero || bits == IntPtr.Zero) return;
                old = Gdi.SelectObject(dc, dib);
                Gdi.RtlZeroMemory(bits, (IntPtr)(w * h * 4));

                BitmapData data = bmp.LockBits(new Rectangle(0, 0, w, h),
                    ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                try
                {
                    byte[] row = new byte[w * 4];
                    for (int y = 0; y < h; y++)
                    {
                        Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                        Marshal.Copy(row, 0, bits + y * w * 4, row.Length);
                    }
                }
                finally { bmp.UnlockBits(data); }

                Point dst = new Point(Left, Top), src = Point.Empty;
                Size size = new Size(w, h);
                BlendFunction blend = new BlendFunction();
                blend.SourceConstantAlpha = 255;
                blend.AlphaFormat = 1;
                UpdateLayeredWindow(Handle, IntPtr.Zero, ref dst, ref size,
                    dc, ref src, 0, ref blend, 2);
            }
            finally
            {
                if (old != IntPtr.Zero && dc != IntPtr.Zero) Gdi.SelectObject(dc, old);
                if (dib != IntPtr.Zero) Gdi.DeleteObject(dib);
                if (dc != IntPtr.Zero) Gdi.DeleteDC(dc);
                Gdi.ReleaseDC(IntPtr.Zero, screen);
            }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct BlendFunction
        {
            public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct WindowRect
        {
            public int Left, Top, Right, Bottom;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr FindWindow(string cls, string win);

        [DllImport("user32.dll")]
        static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        static extern bool GetWindowRect(IntPtr hWnd, out WindowRect r);

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dst, ref Point dstPos,
            ref Size size, IntPtr src, ref Point srcPos, int key, ref BlendFunction blend, int flags);
    }
}
