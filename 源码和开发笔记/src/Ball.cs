// 悬浮球窗口：球面绘制、贴边缩减、拖动时的跟随。
// 位置与状态由 ControlForm 驱动。

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Threading;
using System.Windows.Forms;

namespace ScreenDimmer
{
    // ---- 悬浮球 -------------------------------------------------------------
    // 窗口"退出"时如果贴着屏幕左右边，胶囊先缩成一个印着当前亮度滑块的圆球
    // （收缩过程由 ControlForm 画，最后一帧和这里的 Draw 是同一个函数），
    // 交接之后由这里滑到边上：正好陷进去半个球，静息透明度 55%——必须一眼看见。
    // 光标一靠近就立刻展开成亮度调节窗，右键给菜单（不靠托盘也能退出）。
    sealed class BallForm : Form
    {
        internal const float IdleAlpha = 0.55f;
        internal const float SinkShare = 0.5f; // 贴边时藏进屏幕外的直径占比：正好一半
        const float LogoShare = 0.85f / 3f; // 球里 logo 半径 / 直径（原 1/3，用户要求直径 -15%）
        const int PopPx = 26;               // 光标离球多近就展开
        const int GearFadeMs = 250;         // 齿轮变形成滤镜 logo 的时长（用户指定 0.25s 平滑过渡）
        const float DockScale = 1f / 1.2f;  // 贴边缩小版的球径 = 拖动时的 1/1.2（用户指定 120%）
        const float GearMorphDeg = 70f;     // 齿轮化成 logo 时多转的角度，看起来是"转过去"而不是换掉
        const int DockMs = 440;
        const int FadeMs = 720;
        const int PopMs = 150;

        static readonly bool Probe =
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SCREEN_DIMMER_PROBE"));

        // 自动化测试用：关掉"光标靠近就展开"，否则鼠标还没按下去球就变成胶囊了
        static readonly bool NoHover =
            Environment.GetEnvironmentVariable("SCREEN_DIMMER_NOHOVER") == "1";

        internal static float LogoRadius(float diameter) { return diameter * LogoShare; }

        readonly ControlForm owner;
        readonly int diameter;
        readonly Anim sink = Anim.At(0f);
        readonly Anim fade = Anim.At(1f);
        readonly Anim arrive = Anim.At(1f);   // 从胶囊原位滑到边上
        // 球自己的动画泵：WinForms Timer 被 WM_TIMER 合并到 ~40fps，滑动看着一顿一顿，
        // 换成后台线程 PostMessage（和主窗口同一套路），动画时 8ms 一帧，空闲 20ms 只用来探光标
        const int WM_BALL_TICK = 0x8002;
        Thread pump;
        volatile bool pumpStop;
        volatile bool animating = true;
        int tickPending;
        int homeX, homeY, dockX, peekX;
        bool toRight;
        readonly Image picture;
        readonly SliderArt art;   // 动图：每一帧都从这儿取，picture 只是第一帧/静态图
        readonly float ratio, morph, detail;
        // 从设置面板缩出来的球：先画那颗齿轮，吸附到板边后再渐变成滤镜浓度对应的 logo
        readonly bool gearIntro;
        readonly float gearAngle;
        readonly Anim gearFade = Anim.At(0f);
        readonly long bornAt;
        bool armed, dead, closed;
        bool sunk;              // 现身时就已经贴在边上了（ControlForm 收球时滑过来的）
        int artStamp = -1;
        float shapeScale = -1f;  // 已经上到窗口 Region 的球径比例，变了才重建
        Region windowShape;

        // 球可以拖着走：拖动期间位置完全由鼠标决定，松手交给 ControlForm 判定
        // （落进关闭区就退出，否则就近贴边或者原地停住）
        bool dragging, dragMoved;
        bool edgeDock = true;
        Point dragGrab;
        internal Action<BallForm> DragBegan;
        internal Action<BallForm> DragEnded;
        internal Action<BallForm, Point> DragMoved;
        internal Action<BallForm, Point> DragDropped;

        internal bool Dragging { get { return dragging; } }

        // 球是不是已经陷进屏幕边（展开时窗口要贴在那一侧，见 ControlForm.GrowFrom）
        internal bool EdgeDocked { get { return edgeDock && sink.Value > 0.5f; } }
        internal bool EdgeRight { get { return toRight; } }

        internal BallForm(ControlForm owner, Point center, int diameter,
            Image picture, SliderArt art, float ratio, float morph, float detail,
            bool gearIntro, float gearAngle, bool settledDock = false)
        {
            this.owner = owner;
            this.picture = picture;
            this.art = art;
            this.ratio = ratio;
            this.morph = morph;
            this.detail = detail;
            this.gearIntro = gearIntro;
            this.gearAngle = gearAngle;
            this.diameter = Math.Max(12, diameter);
            bornAt = UiClock.NowMs;
            gearFade.Value = gearIntro ? 0f : 1f;

            int d = this.diameter;
            Rectangle area = Screen.FromPoint(center).WorkingArea;
            homeX = center.X - d / 2;
            homeY = Math.Max(area.Top + 2, Math.Min(area.Bottom - d - 2, center.Y - d / 2));
            // 贴着哪边就藏进哪边：中心偏右就贴右边，反之贴左边
            toRight = area.Right - center.X <= center.X - area.Left;            dockX = toRight
                ? area.Right - (int)Math.Round(d * (1f - SinkShare))
                : area.Left - (int)Math.Round(d * SinkShare);
            // 弹出位置：整个球刚好贴住屏幕边——只挪这么一点，光标不会从球下面跑掉
            peekX = toRight ? area.Right - d : area.Left;

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;
            SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint, true);
            ClientSize = new Size(d, d);
            Bounds = new Rectangle(homeX, homeY, d, d);
            ApplyShape();

            long now = UiClock.NowMs;
            // settledDock：ControlForm 收球时已经把窗口连同球一起滑到了贴边位置
            // （一边缩一边吸附），这里就不用再滑第二趟，直接以“已经陷进边里”的状态现身。
            sunk = settledDock;
            sink.Value = settledDock ? 1f : 0f;
            fade.Value = 1f;
            arrive.Value = settledDock ? 0f : 1f;
            if (!settledDock)
            {
                sink.Aim(1f, now, DockMs);
                arrive.Aim(0f, now, DockMs);
            }
            fade.Aim(IdleAlpha, now, Probe ? 1f : FadeMs);
            if (Probe) { sink.Value = 1f; arrive.Value = 0f; fade.Value = IdleAlpha; }
            Opacity = fade.Value;

            Shown += delegate
            {
                Apply(false);
                KeepAbove();
                StartPump();
                Trace.Log("ball up x=" + Left + " y=" + Top + " d=" + d +
                    " dock=" + dockX + " opacity=" + Opacity.ToString("0.00"));
            };
            FormClosing += OnCloseRequested;
        }

        // 框架/系统会往顶层窗口上塞一个最小尺寸（125% 缩放下是 170x47），
        // 球必须严格是 d×d，否则 Region 只盖住左上角一块。
        protected override void SetBoundsCore(int x, int y, int width, int height,
            BoundsSpecified specified)
        {
            int d = Math.Max(this.diameter, 12);
            base.SetBoundsCore(x, y, d, d, specified);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (!IsHandleCreated) return;
            int d = Math.Max(this.diameter, 12);
            if (ClientSize.Width != d || ClientSize.Height != d)
            {
                // 建句柄时被顶大的那一下：拉回来，尺寸稳了再上区域
                ClientSize = new Size(d, d);
                return;
            }
            ApplyShape();
        }

        void ApplyShape()
        {
            int d = Math.Max(this.diameter, 12);
            float size = Math.Max(3f, d * BallScale);
            float off = (d - size) / 2f;
            using (GraphicsPath shape = Ink.Round(new RectangleF(off, off, size, size), size / 2f))
            {
                Region old = Region;
                windowShape = new Region(shape);
                Region = windowShape;
                if (old != null) old.Dispose();
            }
        }

        internal Point Center
        {
            get { return new Point(Left + Width / 2, Top + Height / 2); }
        }

        // 贴边归位时整颗球（连同里面的 logo）缩到拖动时的 1/1.2 —— 用户指定：
        // 拖动那颗是"正常大小"，贴边的是缩小版。挂在 sink 上，和归位共用一条时间轴，
        // 所以按下拖走那一刻是"一边弹出来一边长大"，不会有尺寸突跳。
        float BallScale { get { return Ease.Lerp(1f, DockScale, sink.Value); } }

        // ---- 动画 ----------------------------------------------------------

        void Step()
        {
            long now = UiClock.NowMs;
            bool moving = false;
            if (sink.Step(now)) moving = true;
            if (arrive.Step(now)) moving = true;
            if (fade.Step(now)) moving = true;
            if (gearFade.Step(now)) moving = true;
            // 吸附到板边（自由球则是落定 0.6 秒）之后，齿轮才开始变成滤镜浓度 logo；
            // 多等 120ms，让吸附那一下先停稳，不然齿轮和位移一起动会显得很赶
            if (gearIntro && gearFade.To < 1f && !gearFade.Running &&
                now >= bornAt + (sunk ? 120f : (edgeDock ? DockMs + 120f : 600f)))
            {
                gearFade.Aim(1f, now, GearFadeMs);
                Trace.Log("ball: gear -> logo");
            }
            // 齿轮变成 logo 之前它一直在按 60°/s 转：这一段必须每帧重画
            bool gearLive = gearIntro && gearFade.Value < 0.999f;
            animating = sink.Running || arrive.Running || fade.Running || gearFade.Running || gearLive;
            // 自定义 GIF：球里的帧也要跟着走，否则球上只停第一帧
            if (art != null && art.Animated && art.FrameStamp != artStamp)
            {
                artStamp = art.FrameStamp;
                Invalidate();
            }
            Hover(now);
            if (gearLive) moving = true;
            Apply(moving);
        }

        void StartPump()
        {
            if (pump != null) return;
            pumpStop = false;
            pump = new Thread(PumpLoop);
            pump.IsBackground = true;
            pump.Priority = ThreadPriority.AboveNormal;
            pump.Start();
        }

        void StopPump()
        {
            pumpStop = true;
            pump = null;
            HiRes.SetExtra(false);
        }

        void PumpLoop()
        {
            while (!pumpStop)
            {
                bool fast = animating;
                HiRes.SetExtra(fast);
                Thread.Sleep(fast ? 8 : 20);
                if (pumpStop) break;
                // 上一帧还没被主线程消化就不要再塞
                if (Interlocked.Exchange(ref tickPending, 1) != 0) continue;
                try
                {
                    if (IsDisposed || !IsHandleCreated) { tickPending = 0; continue; }
                    NativeMethods.PostMessage(Handle, WM_BALL_TICK, IntPtr.Zero, IntPtr.Zero);
                }
                catch { tickPending = 0; }
            }
            HiRes.SetExtra(false);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_BALL_TICK)
            {
                tickPending = 0;
                Step();
                return;
            }
            base.WndProc(ref m);
        }

        void Apply(bool moving)
        {
            // 球径跟着贴边状态变（83.3% ↔ 100%）：区域和画面必须同一帧一起换，
            // 否则会出现"窗口区域已经是小的、画面还是大的"那种裁掉一圈的样子。
            float scale = BallScale;
            if (Math.Abs(scale - shapeScale) > 0.002f)
            {
                shapeScale = scale;
                ApplyShape();
                moving = true;
            }
            if (dragging)
            {
                // 拖动时位置归鼠标；不透明度钉死 1.0，不再跟着 fade.Value 爬。
                // 以前的写法是边拖边把 0.55 追到 1.0，只要动画被打断（捕获丢失、
                // 重入、定时器丢帧）就会停在半透明，看起来就是球一边拖一边变暗。
                if (Opacity < 1.0) Opacity = 1.0;
                if (moving) Invalidate();
                return;
            }
            int x = (int)Math.Round(Ease.Lerp(peekX, dockX, sink.Value) +
                (homeX - dockX) * arrive.Value);
            if (Left != x)
            {
                Location = new Point(x, homeY);
                KeepAbove();
                moving = true;
            }
            double a = fade.Value;
            if (Math.Abs(Opacity - a) > 0.004) Opacity = a;
            if (moving) Invalidate();
        }

        // 光标靠近就立刻展开：不做“先探出半个球、再等 0.1 秒”那一步。
        // 仍然保留上弦：收起后光标若就停在球上，要先离开一次，免得收起↔展开来回抖。
        void Hover(long now)
        {
            if (dead || closed || Probe || dragging || NoHover) return;
            // 手指已经按在球上了：别在这一刻自动展开（否则右键/左键会被抢走）
            if (Control.MouseButtons != MouseButtons.None) return;
            Point p = UiProbe.Client(this);
            Rectangle box = new Rectangle(0, 0, Width, Height);
            if (!armed)
            {
                // 收起那一下光标可能就停在球边：先要求离开“展开圈”一次，
                // 之后靠近才展开，避免刚收完就立刻弹回来。
                if (Rectangle.Inflate(box, PopPx, PopPx).Contains(p)) return;
                armed = true;
                Trace.Log("ball arm p=" + p);
            }
            if (!Rectangle.Inflate(box, PopPx, PopPx).Contains(p)) return;
            Trace.Log("ball: hover expand p=" + p);
            Expand(false);
        }

        // ---- 展开 ----------------------------------------------------------

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (dead || closed) return;
            if (e.Button == MouseButtons.Right)
            {
                // 没有菜单：右键直接开设置，退出走球的拖动关闭区。
                Trace.Log("ball: right click settings");
                Expand(true);
                return;
            }
            if (e.Button != MouseButtons.Left) return;
            dragging = true;
            dragMoved = false;
            dragGrab = new Point(Cursor.Position.X - Left, Cursor.Position.Y - Top);
            Capture = true;             // 不抓鼠标的话拖出球体之后就收不到 WM_MOUSEMOVE
            long now = UiClock.NowMs;
            sink.Aim(0f, now, PopMs);
            fade.Aim(1f, now, PopMs);
            // 按下这一帧就直接满不透明，并且把自己抬到 TOPMOST 最上层：
            // 拖动过程中屏幕底下一直在变（屏闪/遮罩/其它窗），半透明是一眼就能看出来的
            // “变暗”。1.0 的球窗完全不参与混合，任何下层都透不过来。
            fade.Jump(1f);
            Opacity = 1.0;
            KeepAbove();
            if (DragBegan != null) DragBegan(this);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!dragging) return;
            Point cursor = Cursor.Position;
            int x = cursor.X - dragGrab.X;
            int y = cursor.Y - dragGrab.Y;
            if (!dragMoved && (Math.Abs(x - Left) > 3 || Math.Abs(y - Top) > 3))
            {
                dragMoved = true;
                Trace.Log("ball: drag start " + Bounds);
            }
            if (!dragMoved) return;
            if (Left != x || Top != y)
            {
                Location = new Point(x, y);
                Invalidate();
            }
            if (DragMoved != null) DragMoved(this, Center);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            if (Capture) Capture = false;
            if (!dragging)
            {
                Expand(false);
                return;
            }
            dragging = false;
            if (!dragMoved)
            {
                long now = UiClock.NowMs;
                sink.Aim(edgeDock ? 1f : 0f, now, DockMs);
                fade.Aim(IdleAlpha, now, FadeMs);
                if (DragEnded != null) DragEnded(this);
                Expand(false);
                return;
            }
            dragMoved = false;
            Trace.Log("ball: drag end " + Bounds);
            if (DragEnded != null) DragEnded(this);
            if (DragDropped != null) DragDropped(this, Center);
        }

        // 松手之后重新安家：贴着左右边就继续陷进去，否则原地停住（不再弹回边上）。
        // 位置不再受工作区限制：球可以停在任务栏上、也可以半个身子挂在屏幕边外，
        // 只有在"整个球跑到所有显示器之外、鼠标再也够不着"的时候才拉回来。
        // 展开时如果这个位置开不出设置面板，由 ControlForm 在展开动画里把球/窗口
        // 一起滑到最近的能展开的位置（用户要求：边移动边展开）。
        internal void Rehome(Point center, bool dockToEdge)
        {
            int d = Math.Max(this.diameter, 12);
            Rectangle all = SystemInformation.VirtualScreen;
            int cx = Math.Max(all.Left + 2, Math.Min(all.Right - 2, center.X));
            int cy = Math.Max(all.Top + 2, Math.Min(all.Bottom - 2, center.Y));
            center = new Point(cx, cy);
            Rectangle area = Screen.FromPoint(center).WorkingArea;
            homeX = cx - d / 2;
            homeY = cy - d / 2;
            if (dockToEdge)
            {
                edgeDock = true;
                toRight = area.Right - center.X <= center.X - area.Left;
                dockX = toRight
                    ? area.Right - (int)Math.Round(d * (1f - SinkShare))
                    : area.Left - (int)Math.Round(d * SinkShare);
                peekX = toRight ? area.Right - d : area.Left;
            }
            else
            {
                edgeDock = false;
                dockX = homeX;
                peekX = homeX;
            }
            long now = UiClock.NowMs;
            sink.Value = 0f;
            arrive.Value = 1f;
            arrive.Aim(1f, now, 1f);
            Bounds = new Rectangle(homeX, homeY, d, d);
            armed = false;                  // 松手时光标就在球上，先别展开
            sink.Aim(dockToEdge ? 1f : 0f, now, dockToEdge ? 380f : 1f);
            fade.Aim(IdleAlpha, now, FadeMs);
            KeepAbove();
            Invalidate();
            Trace.Log("ball: rehome " + Bounds + (dockToEdge ? " dock" : " free"));
        }

        internal void Expand(bool settings)
        {            if (dead || closed) return;
            dead = true;
            StopPump();
            Trace.Log(settings ? "ball: expand settings" : "ball: expand brightness");
            owner.ExpandFromBall(this, settings);
        }

        internal void CloseBall()
        {
            if (closed) return;
            closed = true;
            dead = true;
            StopPump();
            if (!IsDisposed) Hide();
            // 不能在自己的鼠标消息里 Dispose 自己：等这一轮消息处理完再释放
            try { BeginInvoke(new Action(DisposeNow)); }
            catch { DisposeNow(); }
        }

        void DisposeNow()
        {
            try { if (!IsDisposed) Dispose(); }
            catch { }
        }

        protected override void Dispose(bool disposing)
        {
            pumpStop = true;
            base.Dispose(disposing);
        }

        // 球被 Alt+F4 之类关掉时，当成"展开回设置窗"，别让程序少一个入口
        void OnCloseRequested(object sender, FormClosingEventArgs e)
        {
            if (closed) return;
            e.Cancel = true;
            Expand(true);
        }

        void KeepAbove()
        {
            if (!IsHandleCreated) return;
            // 只把自己抬回 TOPMOST。overlay 是整屏黑遮罩，创建后由 ControlForm 摆好，
            // 这里绝不能再把它插来插去：那会让全屏分层窗口反复重排，界面一明一暗。
            NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE |
                NativeMethods.SWP_NOACTIVATE);
        }

        // ---- 绘制 ----------------------------------------------------------

        protected override void OnPaintBackground(PaintEventArgs e) { }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Skin.BodyBottom);
            int d = Math.Max(3, ClientSize.Width);
            float size = Math.Max(3f, d * BallScale);
            float off = (d - size) / 2f;
            // t：0 = 还是那颗齿轮，1 = 完全变成滤镜 logo。缩放和额外的转入角度都跟着 t 走，
            // 两个图形在中间是"叠着转过去"的，而不是一个淡出一个淡入（那样看着才像瞬间换掉）。
            float t = gearIntro ? Ease.Smooth(gearFade.Value) : 1f;
            // 齿轮的基础自转只取"从球出现到现在"的增量：面板交出来的角度里已经含着
            // 那一刻的基础角度，两边接起来就是连续的一条 60°/s，交接不跳。
            float spin = gearAngle + (UiClock.GearBase(UiClock.NowMs) - UiClock.GearBase(bornAt));
            Draw(g, new RectangleF(off, off, size, size),
                art != null ? art.Frame : picture, ratio, morph, detail, 0f,
                gearIntro ? 1f - gearFade.Value : 0f, spin + GearMorphDeg * t,
                Ease.Lerp(1f, 1.16f, t), Ease.Lerp(0.84f, 1f, t));
        }

        // 球面：竖渐变底 + 下半球压暗 + 当前 logo + 一圈亮边。
        // 收缩动画的最后一帧也调这个，所以交接时像素完全一致。
        internal static void Draw(Graphics g, RectangleF box, Image picture,
            float ratio, float morph, float detail, float spin)
        {
            Draw(g, box, picture, ratio, morph, detail, spin, 0f, 0f);
        }

        // gearAlpha：从设置面板交接过来的球先画齿轮（1），吸附后渐变成滤镜 logo（0）
        internal static void Draw(Graphics g, RectangleF box, Image picture,
            float ratio, float morph, float detail, float spin,
            float gearAlpha, float gearSpin, float gearScale = 1f, float logoScale = 1f)
        {
            float d = Math.Min(box.Width, box.Height);
            if (d < 3f) return;
            float cx = box.Left + box.Width / 2f, cy = box.Top + box.Height / 2f;
            float r = d / 2f - 0.5f;
            RectangleF circle = new RectangleF(cx - r, cy - r, r * 2f, r * 2f);
            RectangleF shade = new RectangleF(cx - r, cy + r * 0.05f,
                Math.Max(2f, r * 2f), Math.Max(2f, r * 1.9f));

            using (GraphicsPath path = Ink.Round(circle, r))
            {
                using (LinearGradientBrush body = new LinearGradientBrush(circle,
                    Skin.BodyTop, Skin.BodyBottom, 90f))
                    Ink.Fill(g, path, body);

                GraphicsState state = g.Save();
                g.SetClip(path, CombineMode.Replace);
                using (GraphicsPath dark = Ink.Round(shade, r))
                using (LinearGradientBrush dim = new LinearGradientBrush(shade,
                    Color.FromArgb(0, 0, 0, 0), Color.FromArgb(104, 0, 0, 0), 90f))
                    Ink.Fill(g, dark, dim);
                if (gearAlpha > 0.004f)
                    Skin.Gear(g, cx, cy, d * LogoShare * gearScale, gearSpin, gearAlpha, 0f, 0f);
                float picAlpha = 1f - gearAlpha;
                if (picAlpha > 0.004f)
                {
                    if (picture != null)
                        Skin.ArtPicture(g, picture, cx, cy, d * 0.72f, picAlpha, spin,
                            Prefs.ArtScale, Prefs.ArtOutline);
                    else
                        Skin.Thumb(g, cx, cy, d * LogoShare * logoScale, ratio, morph, detail,
                            spin, 0f, 1f, picAlpha);
                }
                g.Restore(state);

                Ink.Edge(g, path, Color.FromArgb(96, 186, 192, 206), 1f);
            }
        }

        // 收缩途中把球面叠在胶囊上：先画到离屏位图，再按 alpha 整体淡进来。
        // GDI+ 直接画没法逐像素给透明度，只有这一条路。
        internal static void DrawFaded(Graphics g, RectangleF box, float alpha,
            Image picture, float ratio, float morph, float detail, float spin,
            float gearAlpha = 0f, float gearSpin = 0f,
            float gearScale = 1f, float logoScale = 1f)
        {
            if (alpha <= 0.004f || box.Width < 3f) return;
            int w = Math.Max(1, (int)Math.Ceiling(box.Width));
            int h = Math.Max(1, (int)Math.Ceiling(box.Height));
            Rectangle target = new Rectangle((int)Math.Round(box.Left),
                (int)Math.Round(box.Top), w, h);
            using (Bitmap layer = new Bitmap(w, h, PixelFormat.Format32bppPArgb))
            {
                using (Graphics off = Graphics.FromImage(layer))
                {
                    off.SmoothingMode = SmoothingMode.AntiAlias;
                    off.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    Draw(off, new RectangleF(0f, 0f, w, h), picture, ratio, morph, detail,
                        spin, gearAlpha, gearSpin, gearScale, logoScale);
                }
                if (alpha < 0.996f)
                {
                    ColorMatrix matrix = new ColorMatrix();
                    matrix.Matrix33 = alpha;
                    using (ImageAttributes attributes = new ImageAttributes())
                    {
                        attributes.SetColorMatrix(matrix);
                        g.DrawImage(layer, target, 0, 0, w, h, GraphicsUnit.Pixel, attributes);
                    }
                }
                else g.DrawImage(layer, target);
            }
        }
    }

    // ---- 通知区图标 ---------------------------------------------------------
    // 这一版把托盘图标和球上的右键菜单一起删了：球是唯一入口，右键开设置，
    // 退出走拖动关闭区，程序不再往通知区里塞东西。
}
