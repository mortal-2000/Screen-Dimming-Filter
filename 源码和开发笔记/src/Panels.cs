// 额外浮窗：SeamForm（面板与弹窗之间的月牙缝）、FloatForm 基类（分层窗口 + 逐帧重生）、
// LogoSet，以及三个页面 HelpForm / OtherForm / CustomForm。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace ScreenDimmer
{
    // 接缝垫片：设置面板和额外窗口之间那条缝的"底"。
    // 两块板都是圆角的，并排留缝时两个圆弧之间必然空出一道月牙形的洞——背后是亮
    // 窗口时，那就是用户一直在说的"展开时的亮白边"。这块窗不裁板、不碰板：它把
    // 两块板的位置从区域里挖掉，只画两个圆弧中间那一小块，看起来就是同一个面往下
    // 陷进去的一道暗槽。窗口本身 click-through，不吃鼠标。
    sealed class SeamForm : Form
    {
        RectangleF panelPlate, popupPlate;
        float panelRadius, popupRadius;
        // 缝里压掉的亮度（0 = 跟板子同色，1 = 纯黑）。0.62 是上一版，黑得脱离板子。
        internal const float SeamShade = 0.14f;

        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010;

        internal SeamForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            // 和两块板同在 TopMost 那一层，再靠 SetWindowPos 插到弹窗下面。
            // 不是 TopMost 的话会被 overlay 那张全屏遮罩压住，缝就永远是黑的或者空的。
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.UserPaint | ControlStyles.Opaque, true);
            ClientSize = new Size(8, 8);
            Show();
            Visible = false;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00000020;       // WS_EX_TRANSPARENT：鼠标穿透
                cp.ExStyle |= 0x00000080;       // WS_EX_TOOLWINDOW：不进 Alt+Tab
                cp.ExStyle |= 0x08000000;       // WS_EX_NOACTIVATE
                return cp;
            }
        }

        internal void Place(int x, int y, int w, int h, RectangleF panelRect, float panelR,
            RectangleF popupRect, float popupR, IntPtr popupHandle)
        {
            if (w < 4 || h < 4) { Visible = false; return; }
            panelPlate = panelRect;
            panelRadius = panelR;
            popupPlate = popupRect;
            popupRadius = popupR;
            Bounds = new Rectangle(x, y, w, h);
            UpdateRegion();
            if (!Visible) Visible = true;
            // 插到弹窗正下方：两块板都压在上面，垫片只负责它们之间的缝
            if (popupHandle != IntPtr.Zero)
                SetWindowPos(Handle, popupHandle, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            Invalidate();
        }

        // 区域 = 自己这块矩形减去两块板。挖的是两块板"真正的"轮廓（半径由板自己传进来），
        // 之前这里写死 UiScale.Px(18)+2，比面板的实际圆角小 9px，于是圆角外侧那一条
        // 被判成"板占着"，垫片不敢画，背后还是透出来——就是那道白边。
        void UpdateRegion()
        {
            if (!IsHandleCreated) return;
            Rectangle c = ClientRectangle;
            if (c.Width < 4 || c.Height < 4) return;
            using (GraphicsPath cut = new GraphicsPath())
            {
                cut.FillMode = FillMode.Winding;
                AddPlate(cut, panelPlate, panelRadius);
                AddPlate(cut, popupPlate, popupRadius);
                using (Region next = new Region(c))
                {
                    next.Exclude(cut);
                    Region previous = Region;
                    Region = next;
                    if (previous != null) previous.Dispose();
                }
            }
        }

        void AddPlate(GraphicsPath path, RectangleF plate, float radius)
        {
            if (plate.Width < 8 || plate.Height < 8) return;
            // 用浮点原样算，别 Round：板和垫片的轮廓差半个像素，圆角上就会留一道透光边
            RectangleF local = new RectangleF(plate.X - Left, plate.Y - Top, plate.Width, plate.Height);
            using (GraphicsPath platePath = Ink.Round(local, Math.Max(1f, radius)))
                path.AddPath(platePath, false);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Rectangle r = ClientRectangle;
            if (r.Width < 2 || r.Height < 2) return;
            // 缝的底色跟两块板是同一套渐变，只压掉一点点亮度 —— 看上去是“两块板挨着的一道折痕”。
            // 以前这里混了 62% 纯黑，6px 的缝加上两头圆角之间的月牙，直接变成一条实心黑槽，
            // 用户看到的就是“设置和额外窗口之间有一块黑的”。缝不能黑到脱离板子，
            // 也不能完全不压：完全不压就和面板连成一片，反而看不出是两个窗。
            Color top = Ink.Mix(Skin.BodyTop, Color.Black, SeamShade);
            Color bottom = Ink.Mix(Skin.BodyBottom, Color.Black, SeamShade);
            using (LinearGradientBrush brush = new LinearGradientBrush(
                new Rectangle(0, 0, r.Width, Math.Max(2, r.Height)), top, bottom, 90f))
                e.Graphics.FillRectangle(brush, r);
        }
    }

    // 弹窗底板：无边框圆角 + 标题。子类只画内容；点空白处关闭，不画关闭叉。
    // 展开时贴着设置面板的右缘鼓出一小块，再膨胀到整窗大小；收起时原路缩回去。
    abstract class FloatForm : Form
    {
        bool contentPress;      // 在交互区域按下过：后续移动/抬起都算这次手势

        readonly Timer revealTimer = new Timer();
        readonly Anim reveal = Anim.At(0f, true);   // smoothstep：弹窗整块长大要两头都慢
        readonly Timer morphTimer = new Timer();
        readonly Anim morph = Anim.At(0f);
        // 从按钮里长出来：起点是按钮的屏幕矩形，终点是弹窗最终的屏幕矩形。
        // 窗口尺寸始终是最终尺寸，只让 Location 和可见区域一起按同一条曲线走，
        // 这样初始那一帧恰好是按钮的形状，内容不会被重新排版。
        Rectangle growFromScreen, growToScreen;
        float growRadius;
        bool hasGrow;
        bool retracting, allowClose, skipReveal, morphing;
        bool alphaFull;         // 免动画/跳过展开时直接满不透明
        // 左右换边：先原地收干净，再在另一边展开；收起期间目标位置每帧更新
        bool flipping;
        int flipSide;
        Point flipTarget;
        // 换边落地后要用的新按钮矩形：收起过程仍沿旧按钮原路缩回，
        // 收干净后才瞬移到这颗按钮上重新长出去。
        Rectangle flipAnchor;
        // 上下对齐：0 = 其他设置按按钮中线居中，1 = 贴面板顶，2 = 贴面板底。
        // 只由 ControlForm 在面板碰到屏幕边缘时改一次，之后一直保持。
        internal int VMode;
        // 上下贴边对齐时的缓动值（屏幕 Y），-1 = 尚未初始化
        internal float EdgeY = -1f;
        // 竖直对齐方式（VMode）翻转时不要瞬移：记下上一帧的对齐方式和缓动起点，
        // 用 260ms OutCubic 从旧位置补到新位置。
        internal int EdgeMode = -1;
        internal float EdgeFrom { get; set; }
        internal long EdgeAt = -1;
        internal const float EdgeMs = 260f;
        // 整窗透明度：从 0.2 开始，展开到 80% 时到 1，收起时反向；内容另有自己的渐显
        internal const float MinAlpha = 0.2f;
        // 这一帧之前窗口一直是全透明的：Show() 之后到第一次真正画完之前，客户区里是系统
        // 默认底色，哪怕只有 0.2 的不透明度也会闪一下浅色块。
        bool painted;

        Rectangle morphFrom, morphTo;
        // 渐显时反复 new Bitmap 会制造 GC 峰值，整块离屏画布按尺寸复用。
        Bitmap layer;

        // ---- 逐像素 alpha 呈现（UpdateLayeredWindow）----------------------------
        // 以前是每帧 SetWindowRgn（Region 长大）+ 每帧 SetLayeredWindowAttributes
        // （Form.Opacity 渐显），DWM 每帧都要把这块窗口重新合成一遍：新露出的那条带还
        // 没人画过，先合成一帧底色，下一帧才补上——展开额外窗口时"一帧一帧发暗"就是它。
        // 主窗（ControlForm）和关闭区（CloseZone）早就是这条路了，弹窗补上：
        // 整块板画进 32 位画布，位置/形状/透明度一次性提交，中间没有半成品状态。
        Bitmap stage;           // 提交用的分层画布（每帧重画，透明底）
        bool layerOk = true;    // ULW 可用；失败一次就退回 Region 老路
        float layerAlpha;       // 整窗恒定不透明度（替代 Form.Opacity）
        const int WS_EX_LAYERED = 0x00080000;

        // 探针 / 自测模式：不跑动画，窗口直接到位。
        static readonly bool NoAnim =
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SCREEN_DIMMER_PROBE"));

        protected FloatForm(int widthDip, int heightDip)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Skin.BodyBottom;
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Opaque, true);
            ClientSize = new Size(UiScale.Px(widthDip), UiScale.Px(heightDip));

            revealTimer.Interval = 15;
            revealTimer.Tick += delegate { StepReveal(); };
            morphTimer.Interval = 15;
            morphTimer.Tick += delegate { StepMorph(); };
            // 千万别写 Form.Opacity：那会让系统调 SetLayeredWindowAttributes，把整窗锁进
            // "常量 alpha" 模式，之后 UpdateLayeredWindow 直接失败（弹窗会整块消失）。
            // 首帧遮罩改由 layerAlpha 负责（见 painted / ApplyAlpha）。
            layerAlpha = 0f;
            ApplyRegion();
        }

        // 走 UpdateLayeredWindow 必须先挂上 WS_EX_LAYERED，否则提交直接
        // ERROR_INVALID_PARAMETER。抠掉 Opacity 的写入之后，这一位就只由这里负责。
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED;
                return cp;
            }
        }

        // 整窗透明度只当"首帧遮罩"用：画完第一帧之前锁在 0，之后一次性拉到 1，全程只写两下。
        // 以前这里按 reveal 逐帧改 Form.Opacity，系统每帧都要 SetLayeredWindowAttributes
        // 重新合成整窗，屏幕上就是一遍遍的闪暗（主窗口那边踩过同一个坑：见 ControlForm
        // 里 ULW 那段注释）。真正在动的透明度只有 WindowAlpha 这一条曲线，它乘在整张板
        // （底色 + 高光边 + 文字/按钮）上，所以板子和里面的内容是同一个透明度。
        void ApplyAlpha()
        {
            if (layerAlpha >= 1f) return;
            if (painted || alphaFull || NoAnim) layerAlpha = 1f;
        }

        // ---- 展开 / 收回 -------------------------------------------------------

        // 展开动画的起点就是按钮矩形本身。以前为了「从按钮上沿鼓出来」把起点整体上抬
        // 8dip，结果每块弹窗都比按钮高一截地冒出来，看着像浮在按钮上方。现在不抬了。
        internal static Rectangle GrowOrigin(Rectangle from)
        {
            return from;
        }

        // 按钮本身的圆角：Skin.Button 用的是 min(高/2, 11dip)。展开的第一帧要跟按钮
        // 严丝合缝，圆角就必须从这里起手，而不是随便取一个 14dip。
        internal static float ButtonRadius(Rectangle from)
        {
            return Math.Max(1f, Math.Min(from.Height * 0.5f, UiScale.Px(11)));
        }

        // 把“从按钮里长出来”的起点/终点交给弹窗：窗口尺寸保持最终大小，
        // 只让可见区域和窗口位置沿同一条曲线从按钮矩形走到弹窗矩形。
        // 这样展开的第一帧就是按钮的形状，内容不重排，只是被裁出来。
        internal void SetGrowStart(Rectangle from, Rectangle to)
        {
            growFromScreen = GrowOrigin(from);
            growToScreen = to;
            growRadius = ButtonRadius(from);
            hasGrow = true;
            Location = growFromScreen.Location;
            reveal.Value = 0f;
            ApplyRegion();
        }

        // 按钮/面板在动的时候，起点每帧跟着走，收起时才能原路缩回按钮当前位置。
        internal void SetGrowAnchor(Rectangle from)
        {
            growFromScreen = GrowOrigin(from);
        }

        // 展开完成后目标位置每帧更新（拖动面板时跟着走）。
        internal void SetGrowTarget(Rectangle to)
        {
            growToScreen = to;
            hasGrow = true;
        }

        static RectangleF LerpRect(Rectangle a, Rectangle b, float t)
        {
            return new RectangleF(
                Ease.Lerp(a.X, b.X, t), Ease.Lerp(a.Y, b.Y, t),
                Ease.Lerp(a.Width, b.Width, t), Ease.Lerp(a.Height, b.Height, t));
        }

        // 当前露出来的那块（客户区坐标）：从按钮矩形长到弹窗矩形。
        // 四条边各自从按钮的边插到弹窗的边：左/上/右/下各走各的，形状是“从按钮
        // 摊开成弹窗”，而不是整块矩形一边放大一边斜着平移过去（老版本位置用 t²、
        // 尺寸用 t，看起来就是一块小板朝斜上方滑走）。同一条 t 也带着圆角一起变。
        RectangleF GrowRect(float t)
        {
            float l = Ease.Lerp(growFromScreen.Left, growToScreen.Left, t);
            float tp = Ease.Lerp(growFromScreen.Top, growToScreen.Top, t);
            float r = Ease.Lerp(growFromScreen.Right, growToScreen.Right, t);
            float b = Ease.Lerp(growFromScreen.Bottom, growToScreen.Bottom, t);
            return RectangleF.FromLTRB(l, tp, Math.Max(l + 1f, r), Math.Max(tp + 1f, b));
        }

        internal RectangleF RevealRect
        {
            get
            {
                float w = Math.Max(1f, ClientSize.Width), h = Math.Max(1f, ClientSize.Height);
                float t = Ease.Clamp01(reveal.Value);
                if (!hasGrow || t >= 0.999f) return new RectangleF(0f, 0f, w, h);
                RectangleF cur = GrowRect(t);
                // 露出来的那块直接钉在客户区左上角，尺寸只跟 t 走：
                // StepReveal 每帧都把窗口搬到 GrowRect(t) 的左上角，所以客户区里
                // 永远是“左上角对齐、按 t 长大”的一块，跟窗口本身跑到哪儿无关。
                // 以前这里用 cur.X - Left 反推，一旦某帧窗口位置没跟着更新（形变中、
                // 换边、位置被夹），这块就会探出客户区，被画布/Region 沿窗口边切成
                // 直角——用户看到的“收起时外侧圆角没了”就是这么来的。
                RectangleF local = new RectangleF(0f, 0f,
                    Math.Max(1f, cur.Width), Math.Max(1f, cur.Height));
                // 保底：真要是比客户区还大，按尺寸夹回去，别让轮廓压到窗口边上
                if (local.Width > w) local.Width = w;
                if (local.Height > h) local.Height = h;
                return local;
            }
        }

        internal float RevealRadius
        {
            get
            {
                float t = Ease.Clamp01(reveal.Value);
                if (!hasGrow || t >= 0.999f) return UiScale.Px(18);
                // 圆角跟四条边用的是同一个 t：形状长多少、倒角就变多少，收尾时正好
                // 停在弹窗的 18dip。下限 1px 只是别让 Ink.Round 退化成直角。
                float r = Ease.Lerp(growRadius, UiScale.Px(18), t);
                return Math.Max(1f, Math.Min(r, Math.Min(ClientSize.Width, ClientSize.Height) * 0.5f));
            }
        }

        internal bool Retracting { get { return retracting; } }
        internal bool Morphing { get { return morphing; } }
        internal bool Flipping { get { return flipping; } }

        // 换边：保留窗口和内容，只把当前揭示区域收回去；收到底后
        // StepReveal 会把窗口搬到 flipTarget 再从另一边展开。
        internal void BeginFlip(int side, Point target, Rectangle anchor)
        {
            if (flipping || retracting || morphing) return;
            flipping = true;
            flipSide = side;
            flipTarget = target;
            flipAnchor = anchor;
            Trace.Log("popup flip begin side=" + side + " target=" + target.X + "," + target.Y +
                " from=" + Location.X + "," + Location.Y);
            reveal.Aim(0f, UiClock.NowMs, 120f);
            revealTimer.Start();
        }

        internal void SetFlipTarget(Point target, int side, Rectangle anchor)
        {
            flipTarget = target;
            flipSide = side;
            flipAnchor = anchor;
        }

        // 1 = 贴在设置面板右侧，-1 = 贴左侧；跨边拖动时用来判断要不要先收起来。
        internal int Side;

        // 整窗不透明度（底板那一层）：展开 5% 之前完全透明，5%→80% 从 0 递增到 1，
        // 之后满不透明。内容不在这条曲线上，它有自己的一条（见 ContentAlpha），
        // 两层各算各的、最后一次性合成，不做乘法——乘起来就是 alpha²。
        internal float WindowAlpha
        {
            get
            {
                if (NoAnim || alphaFull || morphing) return 1f;
                float t = Ease.Clamp01(reveal.Value);
                if (t <= 0.05f) return 0f;
                if (t >= 0.80f) return 1f;
                return (t - 0.05f) / 0.75f;
            }
        }

        // 内容（标题、文字、按钮）自己的一条：展开 80% 之前完全透明，80%→90% 线性升到满。
        // 它乘在“内容画布”上，与 WindowAlpha 相互独立。底板到 80% 刚好满不透明，
        // 内容再从这一刻开始淡入，两层接力、不会出现“半透明的半透明”。
        internal float ContentAlpha
        {
            get
            {
                if (NoAnim || alphaFull || morphing) return 1f;
                float t = Ease.Clamp01(reveal.Value);
                if (t <= 0.80f) return 0f;
                if (t >= 0.9f) return 1f;
                return (t - 0.80f) / 0.10f;
            }
        }

        // 切换额外窗口时，新窗先用旧窗的矩形出现，再平滑长到目标矩形；
        // 旧窗在这期间直接关掉，不再播一遍收起动画。
        internal void PrepareMorph(Rectangle from)
        {
            skipReveal = true;
            allowClose = false;
            retracting = false;
            morphing = true;
            Bounds = from;
            reveal.Value = 1f;
            ApplyRegion();
        }

        internal void MorphTo(Rectangle target, int ms)
        {
            morphFrom = Bounds;
            morphTo = target;
            if (NoAnim || ms <= 0)
            {
                morphing = false;
                Bounds = target;
                ApplyRegion();
                Repaint();
                Update();
                return;
            }
            morph.Value = 0f;
            morph.Aim(1f, UiClock.NowMs, ms);
            morphTimer.Start();
        }

        void StepMorph()
        {
            morph.Step(UiClock.NowMs);
            float t = Ease.Clamp01(morph.Value);
            Bounds = new Rectangle(
                (int)Math.Round(morphFrom.X + (morphTo.X - morphFrom.X) * t),
                (int)Math.Round(morphFrom.Y + (morphTo.Y - morphFrom.Y) * t),
                (int)Math.Round(morphFrom.Width + (morphTo.Width - morphFrom.Width) * t),
                (int)Math.Round(morphFrom.Height + (morphTo.Height - morphFrom.Height) * t));
            ApplyRegion();
            if (layerOk && IsHandleCreated)
            {
                Present();
            }
            else
            {
                Invalidate();
                Update();
            }
            if (morph.Value >= 0.999f)
            {
                morphing = false;
                morphTimer.Stop();
            }
        }

        internal void CloseNow()
        {
            allowClose = true;
            revealTimer.Stop();
            morphTimer.Stop();
            Close();
        }

        internal float Reveal
        {
            get { return reveal.Value; }
            set { reveal.Value = Ease.Clamp01(value); ApplyAlpha(); ApplyRegion(); }
        }

        protected void ResetRegion() { ApplyRegion(); }

        void ApplyRegion()
        {
            if (IsDisposed) return;
            // 走 ULW 时形状由像素 alpha 决定：窗口一个 Region 都不切。
            // 每帧 SetWindowRgn 会让 DWM 重新合成这块窗口，正是要消掉的闪。
            if (layerOk) return;
            RectangleF r = RevealRect;
            using (GraphicsPath path = Ink.Round(r, Math.Max(1f, RevealRadius)))
            {
                Region next = new Region(path);
                Region previous = Region;
                // 先把整块标记成待重画，再换区域；SetWindowRgn 触发的同步重画
                // 就会用底色铺满新露出的像素，而不是把白底先翻出来。
                Invalidate();
                Region = next;
                if (previous != null) previous.Dispose();
            }
        }

        void StepReveal()
        {
            reveal.Step(UiClock.NowMs);
            ApplyAlpha();
            // 可见区域和窗口位置用同一个 t 走：区域在客户区里看似不变，
            // 屏幕上却是从按钮矩形平滑长到弹窗矩形。
            if (hasGrow && !morphing)
            {
                RectangleF cur = GrowRect(Ease.Clamp01(reveal.Value));
                Location = new Point((int)Math.Round(cur.X), (int)Math.Round(cur.Y));
            }
            ApplyRegion();
                        if (layerOk && IsHandleCreated)
            {
                Present();
            }
            else
            {
                Invalidate();
                Update();   // 新露出的边缘立刻上色，避免默认背景白闪一帧
            }
            // 收缩到 80%（reveal=0.20）就换边重新展开：以前是收干净（0.001）才跳，
            // 视觉上就是“缩没了——空一瞬——另一边再从头长出来”。留 20% 的形体直接
            // 挪到另一侧接着往上长，中途不再归零。
            const float FlipHandoff = 0.20f;
            if (flipping && reveal.Value <= FlipHandoff)
            {
                // 换到另一边重新展开。目标位置是收起期间每帧由 TrackPopups 更新的，
                // 所以仍然贴着设置窗。
                float handoff = Ease.Clamp01(reveal.Value);
                flipping = false;
                Side = flipSide;
                EdgeY = flipTarget.Y;
                growFromScreen = GrowOrigin(flipAnchor);
                growToScreen = new Rectangle(flipTarget, Size);
                growRadius = ButtonRadius(flipAnchor);
                Location = new Point(
                    (int)Math.Round(GrowRect(handoff).X),
                    (int)Math.Round(GrowRect(handoff).Y));
                Trace.Log("popup flip landed side=" + Side + " from=" + Location.X + "," + Location.Y +
                    " to=" + flipTarget.X + "," + flipTarget.Y + " t=" + handoff.ToString("0.00"));
                reveal.Value = handoff;
                ApplyRegion();
                reveal.Aim(1f, UiClock.NowMs, Math.Max(90f, 240f * (1f - handoff)));
                Present();
                return;
            }
            if (reveal.Value >= 0.999f)
            {
                // 收尾对齐：最后一帧的插值会有小数，不钉死的话整个窗口会偏 1px
                if (hasGrow && !morphing) Location = growToScreen.Location;
                revealTimer.Stop();
                return;
            }
            if (retracting && reveal.Value <= 0.001f)
            {
                revealTimer.Stop();
                allowClose = true;
                Close();
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (skipReveal)
            {
                skipReveal = false;
                alphaFull = true;
                reveal.Value = 1f;
                ApplyAlpha();
                ApplyRegion();
                Present();
                return;
            }
            if (NoAnim)
            {
                alphaFull = true;
                if (hasGrow) Location = growToScreen.Location;
                Reveal = 1f;
                Present();
                return;
            }
            if (retracting)                 // 还没展开完就被要求关闭，直接收干净
            {
                reveal.Value = 0f;
                ApplyRegion();
                Present();
                revealTimer.Start();
                return;
            }
            reveal.Value = 0f;
            ApplyRegion();
            Present();                      // layerAlpha=0，等于占位不显形
            reveal.Aim(1f, UiClock.NowMs, 260f);
            revealTimer.Start();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!allowClose && !NoAnim && Visible && IsHandleCreated &&
                e.CloseReason != CloseReason.WindowsShutDown)
            {
                e.Cancel = true;                       // 先原路缩回，缩完再真关
                if (!retracting)
                {
                    retracting = true;
                    flipping = false;
                    reveal.Aim(0f, UiClock.NowMs, 170f);
                    revealTimer.Start();
                }
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            revealTimer.Stop();
            revealTimer.Dispose();
            morphTimer.Stop();
            morphTimer.Dispose();
            if (layer != null) { layer.Dispose(); layer = null; }
            if (stage != null) { stage.Dispose(); stage = null; }
            if (contentCanvas != null) { contentCanvas.Dispose(); contentCanvas = null; }
            base.OnFormClosed(e);
        }

        protected float F { get { return UiScale.Factor; } }

        protected static RectangleF Dip(float x, float y, float w, float h)
        {
            float f = UiScale.Factor;
            return new RectangleF(x * f, y * f, w * f, h * f);
        }

        protected abstract string TitleText { get; }
        protected abstract void DrawContent(Graphics g);

        // 实清底色：Region 换边/长出来时，新像素在 OnPaint 之前先由这里铺色，
        // 不会露出一帧纯黑。主窗也用了同样的做法。
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (layerOk) return;    // 分层窗口的像素只认 ULW，窗口 DC 铺了也看不见
            e.Graphics.Clear(Skin.BodyBottom);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            // 走 ULW 之后，画到窗口 DC 上的东西一概不上屏：子类里那些为了悬停/拖动
            // 反馈调的 Invalidate() 全都会落到这里，所以这里必须重新提交一帧分层画布，
            // 否则鼠标移上去颜色不变、拖动时数值不动（以前“额外窗口不能实时互动”）。
            if (layerOk && ClientSize.Width > 1 && ClientSize.Height > 1)
            {
                Present();
                return;
            }
            e.Graphics.Clear(Skin.BodyBottom);
            PaintBody(e.Graphics);
        }

        // 一块板的全部像素：形状 + 高光边 + 标题/内容。窗口 DC（回退路径）和分层画布
        // 共用这一份，不许在这里 Clear——分层画布的底是透明的，清成实色就没有圆角了。
        void PaintBody(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            // 弹窗底板同样是不透明渐变，文字压在实色上，可以吃子像素抗锯齿：
            // 静止时比灰阶抗锯齿清晰一档（和主窗口 PaintBody 保持一致）。
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            float w = ClientSize.Width, h = ClientSize.Height;
            // 身体按“当前可见区域”画，而不是永远按整窗画：
            // 窗口 Region 用的就是 RevealRect + RevealRadius，两者形状完全一致，
            // 角上才不会再露出一块方的深色底（以前 region 半径 11dip、身体圆角 18dip，
            // 生长初期多出来的那道月牙就是用户看到的“没倒角的矩形”）。
            RectangleF shape = RevealRect;
            float radius = Math.Max(1f, RevealRadius);
            if (shape.Width < 2f || shape.Height < 2f)
            {
                shape = new RectangleF(0f, 0f, w, h);
                radius = UiScale.Px(18);
            }
            // 圆角半径不许超过短边的一半：超过之后 GDI+ 的圆弧互相穿过去，
            // 轮廓会退化成带尖角的方框（窄卡片收回时外侧那两道“没倒角”的边）。
            radius = Math.Min(radius, Math.Min(shape.Width, shape.Height) * 0.5f);
            // 展开途中：底板和内容各走各的显形曲线；内容还要跟着四条边一起缩放，
            // 所以先画进一张最终排版的画布，再按当前形状拉伸叠加上去。
            float t = Ease.Clamp01(reveal.Value);
            bool growing = hasGrow && !morphing && t < 0.999f;
            float plateA = growing ? WindowAlpha : 1f;
            float contentA = growing ? ContentAlpha : 1f;
            Color top = plateA >= 0.999f ? Skin.BodyTop : Ink.Alpha(Skin.BodyTop, plateA);
            Color bottom = plateA >= 0.999f ? Skin.BodyBottom : Ink.Alpha(Skin.BodyBottom, plateA);
            using (GraphicsPath body = Ink.Round(shape, radius))
            {
                Ink.Fill(g, body, new LinearGradientBrush(
                    shape, top, bottom, 90f));
                Ink.Edge(g, body, Color.FromArgb((int)Math.Round(70 * plateA), 255, 255, 255), 1f);
                // 身体已经落到屏幕上了，从这一刻起允许 ApplyAlpha 把窗口透出来。
                painted = true;

                // 内容一律裁到板上：走 ULW 之后窗口不再切 Region，还没长到的地方要是
                // 画了内容，就直接盖在设置面板和桌面上（生长初期会看到内容飘在板外面）。
                GraphicsState state = g.Save();
                g.SetClip(body, CombineMode.Replace);
                try
                {
                    if (contentA > 0.004f && growing)
                        DrawChromeScaled(g, shape, w, h, contentA);
                    else if (contentA > 0.004f)
                        DrawChrome(g);
                }
                finally
                {
                    g.Restore(state);
                }
            }
        }

        // 展开途中的内容：按最终排版画一张，再整块缩放到当前形状上，顺便乘上内容透明度。
        // 文字因此不会溢出板外（外面还有 body 那道裁切），也不会在长度不够时重新折行。
        void DrawChromeScaled(Graphics g, RectangleF shape, float w, float h, float alpha)
        {
            Bitmap bmp = ContentCanvas((int)Math.Round(w), (int)Math.Round(h));
            using (Graphics cg = Graphics.FromImage(bmp))
            {
                cg.Clear(Color.Transparent);
                cg.SmoothingMode = SmoothingMode.AntiAlias;
                cg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                cg.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                DrawChrome(cg);
            }
            using (ImageAttributes attr = new ImageAttributes())
            {
                ColorMatrix cm = new ColorMatrix();
                cm.Matrix33 = Math.Max(0f, Math.Min(1f, alpha));
                attr.SetColorMatrix(cm, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                GraphicsState state = g.Save();
                // 等比缩放：以前 x / y 各用各的比例，形状从按钮长到弹窗的途中宽高比一直在变，
                // 说明文字就被单独横向或纵向拉长（变形最明显的一段）。现在取两个方向里
                // 较小的那个比例，整块等比缩放、居中放进当前形状里；长满了 k=1，和常态排版重合。
                float kx = shape.Width / bmp.Width, ky = shape.Height / bmp.Height;
                float k = Math.Min(kx, ky);
                if (k > 0.995f) k = 1f;
                g.TranslateTransform(
                    shape.X + (shape.Width - bmp.Width * k) * 0.5f,
                    shape.Y + (shape.Height - bmp.Height * k) * 0.5f);
                g.ScaleTransform(k, k);
                InterpolationMode old = g.InterpolationMode;
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.DrawImage(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height),
                    0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, attr);
                g.InterpolationMode = old;
                g.Restore(state);
            }
        }

        Bitmap contentCanvas;

        Bitmap ContentCanvas(int w, int h)
        {
            if (w < 1) w = 1;
            if (h < 1) h = 1;
            if (contentCanvas == null || contentCanvas.Width != w || contentCanvas.Height != h)
            {
                if (contentCanvas != null) contentCanvas.Dispose();
                contentCanvas = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            }
            return contentCanvas;
        }

        Bitmap Layer(int w, int h)
        {
            if (layer == null || layer.Width != w || layer.Height != h)
            {
                if (layer != null) layer.Dispose();
                layer = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            }
            return layer;
        }

        // 分层窗提交过一帧之后，WinForms 基本不再派发 OnPaint（WM_PAINT 进得了 WndProc，
        // OnPaint 却一次都不来），窗口就停在上一帧上——悬停颜色不变、拖动数字不动。
        // 所以反馈类重画不能只 Invalidate()，统一走这里：能提交分层帧就立刻提交。
        protected void Repaint()
        {
            if (layerOk && IsHandleCreated && ClientSize.Width > 1 && ClientSize.Height > 1)
            {
                Present();
                return;
            }
            Invalidate();
            Update();
        }

        // 一帧：画进分层画布 → 一次性提交。位置已经在调用前设好（Push 里一起交给 ULW）。
        // 失败（句柄没建好等）就退回老的 Region 路径，绝不让窗口停在"提交失败"的状态上。
        void Present()
        {
            int w = ClientSize.Width, h = ClientSize.Height;
            if (!layerOk || w < 2 || h < 2 || !IsHandleCreated)
            {
                ApplyRegion();
                Invalidate();
                Update();
                return;
            }
            try
            {
                if (stage == null || stage.Width != w || stage.Height != h)
                {
                    if (stage != null) stage.Dispose();
                    stage = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                }
                using (Graphics g = Graphics.FromImage(stage))
                {
                    g.Clear(Color.Transparent);
                    PaintBody(g);
                }
                if (Push(stage)) return;
            }
            catch (Exception ex)
            {
                Trace.Log("popup present failed: " + ex.GetType().Name + ": " + ex.Message);
            }
            layerOk = false;
            Trace.Log("popup ulw off at " + ClientSize);
            ApplyRegion();
            Invalidate();
            Update();
        }

        // 位图按预乘 alpha 推进分层窗口（手法和 CloseZone.Push 一致）
        bool Push(Bitmap bmp)
        {
            IntPtr screen = Gdi.GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero) return false;
            IntPtr dc = IntPtr.Zero, dib = IntPtr.Zero, bits = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                int w = bmp.Width, h = bmp.Height;
                dc = Gdi.CreateCompatibleDC(screen);
                if (dc == IntPtr.Zero) return false;
                dib = Gdi.CreateDib(dc, w, h, out bits);
                if (dib == IntPtr.Zero || bits == IntPtr.Zero) return false;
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
                blend.BlendOp = 0;                        // AC_SRC_OVER
                blend.BlendFlags = 0;
                // 整窗只剩“首帧还没画完”这一层遮罩：展开时的显形已经拆成两条曲线，
                // 底板由 WindowAlpha 逐像素乘、内容由 ContentAlpha 逐像素乘。
                blend.SourceConstantAlpha = (byte)Math.Round(
                    255 * Math.Max(0f, Math.Min(1f, layerAlpha)));
                blend.AlphaFormat = 1;                    // AC_SRC_ALPHA
                return UpdateLayeredWindow(Handle, IntPtr.Zero, ref dst, ref size,
                    dc, ref src, 0, ref blend, 2);        // ULW_ALPHA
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

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dst, ref Point dstPos,
            ref Size size, IntPtr src, ref Point srcPos, int key, ref BlendFunction blend, int flags);

        void DrawChrome(Graphics g)
        {
            Skin.Label(g, TitleText, Skin.F(TitleSize, FontStyle.Bold), Skin.TextColor,
                TitleBox, StringAlignment.Near, 1f);

            // 右上角不画关闭叉：这些窗本来点空白处就关，多一个叉只是多一块抢眼的白线。
            DrawContent(g);
        }

        // 标题字号：说明页放大 20%（10 → 12），其余弹窗保持原样。
        protected virtual float TitleSize { get { return 10f; } }

        // 标题的位置：默认贴左上。说明页要把四周留白拉齐，于是自己改这个框。
        protected virtual RectangleF TitleBox { get { return Dip(16f, 8f, 240f, 26f); } }

        // 额外窗口：左右键都算数。交互区域触发逻辑并抓鼠标（滑条要能维持拖动），
        // 非交互区域一律关闭；关闭叉两个键都认。
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left && e.Button != MouseButtons.Right) return;
            if (ContentHit(e.Location))
            {
                contentPress = true;
                Capture = true;
                OnContentDown(e);
                return;
            }
            Close();   // 空白处：任一键关闭
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (contentPress) OnContentDrag(e);
            else OnContentHover(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!contentPress) return;
            if (e.Button != MouseButtons.Left && e.Button != MouseButtons.Right) return;
            contentPress = false;
            Capture = false;
            OnContentUp(e);
        }

        protected virtual bool ContentHit(Point p) { return false; }
        protected virtual void OnContentDown(MouseEventArgs e) { }
        protected virtual void OnContentDrag(MouseEventArgs e) { }
        protected virtual void OnContentHover(MouseEventArgs e) { }
        protected virtual void OnContentUp(MouseEventArgs e) { }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0014)   // WM_ERASEBKGND：用底色真刷一遍，别只回 1 留下白底
            {
                using (Graphics g = Graphics.FromHdc(m.WParam)) g.Clear(Skin.BodyBottom);
                m.Result = (IntPtr)1;
                return;
            }
            base.WndProc(ref m);
        }

        protected override bool ShowWithoutActivation { get { return true; } }
    }

    // 自定义滑块图：%APPDATA%\ScreenDimmer\logos 里的 PNG / WebP / GIF，按文件名自然排序，最多 10 张。
    // 所有图进来就裁掉透明留白、等比缩小，动图逐帧播放——绘制端只管把 Frame 贴上去。
    sealed class LogoSet : IDisposable
    {
        internal const int Limit = 10;

        readonly List<string> files = new List<string>();
        readonly List<SliderArt> arts = new List<SliderArt>();
        SliderArt current, second;
        float secondWeight;

        // 一张图不轮换；多张时总周期固定 12 秒，张数越多切得越快。
        internal float Interval = 0f;
        internal int Version;
        internal event EventHandler Changed;

        internal int Count { get { return arts.Count; } }
        internal SliderArt CurrentArt { get { return current; } }
        internal SliderArt SecondArt { get { return second; } }
        internal Image Current { get { return current != null ? current.Frame : null; } }
        internal Image Second { get { return second != null ? second.Frame : null; } }
        internal float SecondWeight { get { return secondWeight; } }
        internal List<string> Files { get { return files; } }
        internal List<SliderArt> Arts { get { return arts; } }

        // 列表行是“文件”一行一个，解不出来的文件没有 art；按路径找，别用行号对。
        internal SliderArt ArtFor(string path)
        {
            for (int i = 0; i < arts.Count; i++)
                if (string.Equals(arts[i].FilePath, path, StringComparison.OrdinalIgnoreCase))
                    return arts[i];
            return null;
        }

        // 动图帧号（带上当前图的身份）：变了就要重画，没变就不动。
        internal int FrameStamp
        {
            get
            {
                int stamp = current != null ? current.GetHashCode() * 131 + current.FrameStamp : 0;
                if (second != null) stamp = stamp * 131 + second.GetHashCode() * 17 + second.FrameStamp;
                return stamp;
            }
        }

        static int Natural(string a, string b)
        {
            int i = 0, j = 0;
            while (i < a.Length && j < b.Length)
            {
                if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
                {
                    int si = i, sj = j;
                    while (i < a.Length && char.IsDigit(a[i])) i++;
                    while (j < b.Length && char.IsDigit(b[j])) j++;
                    long na, nb;
                    long.TryParse(a.Substring(si, i - si), out na);
                    long.TryParse(b.Substring(sj, j - sj), out nb);
                    if (na != nb) return na < nb ? -1 : 1;
                }
                else
                {
                    char ca = char.ToLowerInvariant(a[i]), cb = char.ToLowerInvariant(b[j]);
                    if (ca != cb) return ca < cb ? -1 : 1;
                    i++;
                    j++;
                }
            }
            return (a.Length - i).CompareTo(b.Length - j);
        }

        internal void Reload()
        {
            Trace.SetPhase("logos");
            long reloadAt = Stopwatch.GetTimestamp();
            foreach (SliderArt art in arts) art.Dispose();
            arts.Clear();
            files.Clear();

            string folder = Prefs.LogoFolder;
            try
            {
                if (!Directory.Exists(folder)) Directory.CreateDirectory(folder);
                foreach (string path in Directory.GetFiles(folder))
                {
                    if (!MediaLoader.Handles(path)) continue;
                    files.Add(path);
                }
            }
            catch (Exception ex)
            {
                Trace.Log("logo scan failed: " + ex.GetType().Name + " at " + folder);
            }

            files.Sort(delegate (string a, string b) { return Natural(Path.GetFileName(a), Path.GetFileName(b)); });
            while (files.Count > Limit) files.RemoveAt(files.Count - 1);

            foreach (string path in files)
            {
                try
                {
                    SliderArt art = SliderArt.Load(path);
                    if (art != null) arts.Add(art);
                }
                catch (Exception ex)
                {
                    Trace.Log("logo load failed " + Path.GetFileName(path) + ": " + ex.GetType().Name);
                }
            }
            current = arts.Count > 0 ? arts[0] : null;
            second = null;
            secondWeight = 0f;
            Interval = arts.Count > 1 ? Math.Max(1f, 12f / arts.Count) : 0f;
            Version++;
            Trace.Log("logos " + arts.Count + "/" + files.Count + " in " +
                ((Stopwatch.GetTimestamp() - reloadAt) * 1000.0 / Stopwatch.Frequency).ToString("0") + "ms");
            EventHandler handler = Changed;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        // 每帧算一次当前图 / 淡出图，跨图渐变 0.35 秒（轮换很快时自动缩短）。
        internal void Prepare()
        {
            int n = arts.Count;
            second = null;
            secondWeight = 0f;
            if (n == 0) { current = null; return; }
            if (n == 1 || Interval < 0.05f) { current = arts[0]; return; }

            double per = Interval * 1000.0;
            double position = (UiClock.NowMs % (long)(per * n)) / per;
            int index = (int)position;
            if (index < 0 || index >= n) index = 0;
            current = arts[index];
            float phase = (float)(position - index);
            float fade = Math.Min(0.35f, Interval * 0.25f);
            if (fade < 0.01f) return;
            if (phase > 1f - fade)
            {
                second = arts[(index + 1) % n];
                secondWeight = (phase - (1f - fade)) / fade;
            }
        }

        // 复制进 logos 目录：同名就加 (2)(3)…，总量封顶 10 张。
        internal int Import(string[] paths)
        {
            string folder = Prefs.LogoFolder;
            int added = 0;
            try { Directory.CreateDirectory(folder); } catch { }
            foreach (string source in paths)
            {
                if (files.Count + added >= Limit) break;
                if (!MediaLoader.Handles(source)) continue;
                try
                {
                    // 先真解一遍再复制：扩展名对但系统缺解码器的文件（比如没装 HEIF 扩展）
                    // 直接跳过并提示，不能进列表之后变成一张空白。
                    MediaFrames probe = MediaLoader.Load(source, 48);
                    if (probe == null)
                    {
                        Trace.Log("logo import skipped (undecodable): " + Path.GetFileName(source));
                        continue;
                    }
                    probe.Dispose();

                    string name = Path.GetFileName(source);
                    string target = Path.Combine(folder, name);
                    int index = 2;
                    while (File.Exists(target))
                    {
                        target = Path.Combine(folder,
                            Path.GetFileNameWithoutExtension(name) + " (" + index + ")" +
                            Path.GetExtension(name));
                        index++;
                    }
                    File.Copy(source, target);
                    added++;
                }
                catch (Exception ex) { Trace.Log("logo import failed: " + ex.GetType().Name); }
            }
            Reload();
            return added;
        }

        internal void Delete(string path)
        {
            try { File.Delete(path); }
            catch (Exception ex) { Trace.Log("logo delete failed: " + ex.GetType().Name); }
            Reload();
        }

        public void Dispose()
        {
            foreach (SliderArt art in arts) art.Dispose();
            arts.Clear();
        }
    }

    // 自定义滑块：导入 / 排序 / 删除。旋转固定关闭，轮换速度按张数自动算。
    sealed class CustomForm : FloatForm
    {
        sealed class Row
        {
            internal RectangleF Box, Delete, Thumb;
            internal string File;
        }

        readonly ControlForm owner;
        readonly LogoSet logos;
        readonly List<Row> rows = new List<Row>();
        RectangleF addBox;
        RectangleF scaleLabel, scaleValue, previewBox, outlineBox, scaleArea;
        bool scaleDrag;
        int hot;
        string message = "";
        bool dropHot;
        int dropCount;

        // 勾选按钮的“靠近放大、按下缩小回弹”和滑条的“靠近增厚”共用一只 15ms 弹簧定时器：
        // 只有真的还在动的时候才跑，落定即停，空闲时一点开销都没有。
        readonly Timer springTimer = new Timer();
        float tickScale = 1f, tickAim = 1f;
        float scaleGrow, scaleGrowAim;
        const float TickHot = 1.14f, TickPress = 0.86f;

        internal CustomForm(ControlForm form, LogoSet set) : base(212, 470)
        {
            owner = form;
            logos = set;
            AllowDrop = true;                 // 支持从资源管理器多选拖进来
            springTimer.Interval = 15;
            springTimer.Tick += StepSpring;
            BuildLayout();
            set.Changed += OnChanged;
        }

        protected override string TitleText { get { return "自定义滑块"; } }

        void OnChanged(object sender, EventArgs e)
        {
            BuildLayout();
            Repaint();
        }

        // 一只弹簧带两个量：勾选按钮的缩放、滑条的靠近增厚。指数逼近（每 15ms 走 34%），
        // 差值够小就归位并停表 —— 静止时这个窗一帧都不重画。
        void StepSpring(object sender, EventArgs e)
        {
            tickScale += (tickAim - tickScale) * 0.34f;
            scaleGrow += (scaleGrowAim - scaleGrow) * 0.34f;
            bool tickDone = Math.Abs(tickAim - tickScale) < 0.004f;
            bool growDone = Math.Abs(scaleGrowAim - scaleGrow) < 0.004f;
            if (tickDone) tickScale = tickAim;
            if (growDone) scaleGrow = scaleGrowAim;
            if (tickDone && growDone) springTimer.Stop();
            Repaint();
        }

        void AimTick(float aim)
        {
            if (Math.Abs(tickAim - aim) < 0.0005f) return;
            tickAim = aim;
            if (!springTimer.Enabled) springTimer.Start();
        }

        void AimScaleGrow(float aim)
        {
            if (Math.Abs(scaleGrowAim - aim) < 0.0005f) return;
            scaleGrowAim = aim;
            if (!springTimer.Enabled) springTimer.Start();
        }

        void BuildLayout()
        {
            rows.Clear();
            // 说明文字占了四行，列表从 78 开始，行距压到 22.4，第十行底部 300.6，
            // 离下面的“添加图片”还有 9px。
            for (int i = 0; i < LogoSet.Limit; i++)
            {
                float top = 78f + i * 22.4f;
                Row row = new Row();
                row.Box = Dip(12f, top, 188f, 21f);
                row.Thumb = Dip(16f, top + 2f, 17f, 17f);
                row.Delete = Dip(174f, top + 2f, 22f, 17f);
                if (i < logos.Files.Count) row.File = logos.Files[i];
                rows.Add(row);
            }
            addBox = Dip(12f, 310f, 188f, 30f);
            // 下半区四个元素之间统一留 11dip 的缝：以前“调整大小”那一行离滑条 4px、
            // 滑条离“黑色描边”30px、描边离底部说明 6px，视觉上挤成两坨。
            scaleLabel = Dip(16f, 351f, 64f, 12f);
            scaleValue = Dip(78f, 351f, 46f, 12f);
            previewBox = Dip(158f, 347f, 44f, 44f);
            // 滑条整体左移 4dip、下移 9dip，长度从 136 收到 112：右端 124 离预览框还有 34dip。
            scaleArea = Dip(12f, 374f, 112f, SliderKit.ThicknessDip);
            outlineBox = Dip(12f, 405f, 188f, 18f);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                springTimer.Dispose();
                logos.Changed -= OnChanged;
            }
            base.Dispose(disposing);
        }

        protected override void DrawContent(Graphics g)
        {
            // 顶部四行：第一行是上限说明，格式清单在“GIF/”后面强制换行，一行放不下
            // 就再折一行。字号写死不再缩：宁可多占一行，也不能把字压成 6 点几。
            Skin.Label(g, "最多十张，会自动缩放", Skin.F(7f, FontStyle.Regular),
                Skin.Dim, Dip(12f, 34f, 196f, 11f), StringAlignment.Near, 1f);
            Skin.Label(g, "支持格式：JPG/JPEG/PNG/GIF/", Skin.F(6.6f, FontStyle.Regular),
                Skin.Dim, Dip(12f, 45f, 196f, 10f), StringAlignment.Near, 1f);
            Skin.Label(g, "WebP/WebM/MP4/TIFF/ICO/BMP/", Skin.F(6.6f, FontStyle.Regular),
                Skin.Dim, Dip(12f, 54f, 196f, 10f), StringAlignment.Near, 1f);
            Skin.Label(g, "SVG/HEIC", Skin.F(6.6f, FontStyle.Regular),
                Skin.Dim, Dip(12f, 63f, 196f, 10f), StringAlignment.Near, 1f);

            if (logos.Count == 0)
                Skin.Label(g, "你添加了滚木", Skin.F(8.5f, FontStyle.Regular), Skin.Dim,
                    Dip(12f, 150f, 188f, 20f), StringAlignment.Center, 1f);

            for (int i = 0; i < rows.Count; i++)
            {
                Row row = rows[i];
                if (row.File == null) continue;
                bool hovered = hot == 100 + i;
                if (hovered)
                {
                    using (GraphicsPath path = Ink.Round(row.Box, UiScale.Px(8f)))
                        Ink.Fill(g, path, Color.FromArgb(44, 255, 255, 255));
                }
                SliderArt art = logos.ArtFor(row.File);
                if (art != null)
                    Skin.Picture(g, art.First, row.Thumb.Left + row.Thumb.Width / 2f,
                        row.Thumb.Top + row.Thumb.Height / 2f, row.Thumb.Width, 1f, 0f);
                else
                    Skin.Label(g, "!", Skin.F(9f, FontStyle.Bold), Skin.Dim,
                        row.Thumb, StringAlignment.Center, 1f);
                Skin.Label(g, Path.GetFileName(row.File), Skin.F(8f, FontStyle.Regular), Skin.TextColor,
                    new RectangleF(row.Thumb.Right + 8f, row.Box.Top, 130f * F, row.Box.Height),
                    StringAlignment.Near, 1f);

                using (Pen pen = new Pen(Color.FromArgb(hot == 200 + i ? 235 : 150, Skin.Dim),
                    Math.Max(1f, F)))
                {
                    float a = row.Delete.Width * 0.3f;
                    RectangleF d = row.Delete;
                    g.DrawLine(pen, d.Left + a, d.Top + a, d.Right - a, d.Bottom - a);
                    g.DrawLine(pen, d.Right - a, d.Top + a, d.Left + a, d.Bottom - a);
                }
            }

            Skin.Button(g, addBox, "＋ 添加图片", hot == 1 ? 1f : 0f, 1f);

            if (!string.IsNullOrEmpty(message))
                Skin.Label(g, message, Skin.F(7.5f, FontStyle.Regular), Skin.Warm,
                    Dip(12f, 296f, 188f, 13f), StringAlignment.Near, 1f);

            // 调整大小：0.5~2 倍等比缩放。滑条和控制面板那两根是同一个 SliderKit
            // （槽厚、滑块半径、靠近增厚、值↔坐标全一致），滑块也画成小一号的齿轮。
            Color dim = logos.Count > 0 ? Skin.TextColor : Skin.Dim;
            Skin.Label(g, "调整大小", Skin.F(8f, FontStyle.Regular), dim,
                scaleLabel, StringAlignment.Near, 1f);
            float scale = Math.Max(0.5f, Math.Min(2f, Prefs.ArtScale));
            Skin.Label(g, scale.ToString("0.00") + "×", Skin.F(8f, FontStyle.Bold), dim,
                scaleValue, StringAlignment.Near, 1f);
            float t = (scale - 0.5f) * 0.6666667f;   // =(x-0.5)/1.5，乘法比除法便宜
            SliderKit kit = SliderKit.Make(scaleArea, scaleGrow, F);
            float live = logos.Count > 0 ? 1f : 0.45f;
            kit.Draw(g, t, live, Color.Empty);
            // 齿轮外接半径由组件算：去齿直径 = 槽高，靠近滑条 ×1.15、贴近齿轮 ×1.15。
            // 转角按参数表：静息 180° 朝向，靠近滑条再转 180°、贴住齿轮再 +120°。
            float popHot = hot == 2 ? 1f : 0f;
            Skin.Gear(g, kit.X(t), kit.Y, kit.Gear(scaleGrow, popHot),
                180f + 180f * scaleGrow + 120f * popHot, live, 0.2f, popHot);

            using (GraphicsPath plate = Ink.Round(previewBox, UiScale.Px(9f)))
            {
                Ink.Fill(g, plate, Color.FromArgb(150, 0, 0, 0));
                Ink.Edge(g, plate, Color.FromArgb(46, 255, 255, 255), Math.Max(1f, F));
                if (logos.CurrentArt != null)
                {
                    float box = UiScale.Px(20f);
                    GraphicsState clip = g.Save();
                    g.SetClip(plate);
                    Skin.ArtPicture(g, logos.CurrentArt.Frame,
                        previewBox.Left + previewBox.Width / 2f,
                        previewBox.Top + previewBox.Height / 2f,
                        box, 1f, 0f, Prefs.ArtScale, Prefs.ArtOutline);
                    g.Restore(clip);
                }
            }

            // 黑色描边：勾选后自定义图外面垫 2px、80% 不透明度的黑边。
            // 按钮本身带一点“活气”：指针靠近放大 14%，按下缩到 86%，松手弹回来。
            RectangleF tickBase = new RectangleF(outlineBox.Left, outlineBox.Top + 2f * F,
                14f * F, 14f * F);
            RectangleF tick = tickBase;
            if (Math.Abs(tickScale - 1f) > 0.002f)
            {
                float tw = tickBase.Width * tickScale;
                float th = tickBase.Height * tickScale;
                tick = new RectangleF(tickBase.X + (tickBase.Width - tw) * 0.5f,
                    tickBase.Y + (tickBase.Height - th) * 0.5f, tw, th);
            }
            using (GraphicsPath box = Ink.Round(tick, 4f * F * tickScale))
            {
                Ink.Fill(g, box, Prefs.ArtOutline
                    ? Color.FromArgb(230, Skin.Warm)
                    : Color.FromArgb(160, 0, 0, 0));
                Ink.Edge(g, box, Color.FromArgb(Prefs.ArtOutline ? 220 : 90, 255, 255, 255),
                    Math.Max(1f, F));
            }
            if (Prefs.ArtOutline)
            {
                using (Pen pen = new Pen(Color.FromArgb(235, 24, 20, 14), Math.Max(1.6f, F * 1.4f)))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    g.DrawLines(pen, new PointF[]
                    {
                        new PointF(tick.Left + tick.Width * 0.24f, tick.Top + tick.Height * 0.52f),
                        new PointF(tick.Left + tick.Width * 0.43f, tick.Top + tick.Height * 0.72f),
                        new PointF(tick.Left + tick.Width * 0.78f, tick.Top + tick.Height * 0.28f),
                    });
                }
            }
            Skin.Label(g, "黑色描边（2px，40%）", Skin.F(8f, FontStyle.Regular), dim,
                new RectangleF(tickBase.Right + 6f * F, outlineBox.Top, 150f * F, outlineBox.Height),
                StringAlignment.Near, 1f);

            // 自定义图会把整颗球的旋转关掉（左上胶囊上的图固定朝上）。
            float alpha = logos.Count > 0 ? 1f : 0.4f;
            Skin.Label(g, "使用自定义滑块会关闭滑块旋转", Skin.F(8f, FontStyle.Regular), Skin.Dim,
                Dip(14f, 434f, 186f, 14f), StringAlignment.Near, alpha);

            // 拖拽多选文件进来：整块列表区亮一圈，底部提示松手导入几张。
            if (dropHot)
            {
                RectangleF frame = new RectangleF(6f * F, 30f * F,
                    Width - 12f * F, Height - 38f * F);
                using (GraphicsPath path = Ink.Round(frame, 10f * F))
                    Ink.Edge(g, path, Color.FromArgb(210, Skin.Warm), 2f * F);
                Skin.Label(g, "松开即可导入 " + dropCount + " 张", Skin.F(9f, FontStyle.Regular),
                    Skin.Warm, Dip(12f, 296f, 188f, 14f), StringAlignment.Center, 1f);
            }
        }

        static bool IsImageFile(string path)
        {
            return MediaLoader.Handles(path);
        }

        static int ImageCount(IDataObject data)
        {
            if (data == null || !data.GetDataPresent(DataFormats.FileDrop)) return 0;
            string[] files = data.GetData(DataFormats.FileDrop) as string[];
            if (files == null) return 0;
            int count = 0;
            for (int i = 0; i < files.Length; i++) if (IsImageFile(files[i])) count++;
            return count;
        }

        protected override void OnDragEnter(DragEventArgs e)
        {
            base.OnDragEnter(e);
            e.Effect = ImageCount(e.Data) > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        }

        protected override void OnDragOver(DragEventArgs e)
        {
            base.OnDragOver(e);
            int count = ImageCount(e.Data);
            e.Effect = count > 0 ? DragDropEffects.Copy : DragDropEffects.None;
            bool over = count > 0;
            if (over != dropHot || count != dropCount)
            {
                dropHot = over;
                dropCount = count;
                Repaint();
            }
        }

        protected override void OnDragLeave(EventArgs e)
        {
            base.OnDragLeave(e);
            dropHot = false;
            dropCount = 0;
            Repaint();
        }

        protected override void OnDragDrop(DragEventArgs e)
        {
            base.OnDragDrop(e);
            dropHot = false;
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            List<string> picked = new List<string>();
            if (files != null)
                for (int i = 0; i < files.Length; i++)
                    if (IsImageFile(files[i])) picked.Add(files[i]);
            int added = logos.Import(picked.ToArray());
            message = added == 0 ? "没有可导入的图片" : "已添加 " + added + " 张";
            dropCount = 0;
            owner.OnLogosChanged();
            Repaint();
        }

        // 横坐标 → 0.5~2.0 倍：两端各留一个滑块半径，拖到头正好是 0.5 / 2.0。
        // 结果量化到 1%，和界面上的两位小数对齐，后面渲染时少一串浮点尾巴。
        void SetScale(Point p)
        {
            SliderKit kit = SliderKit.Make(scaleArea, scaleGrow, F);
            float v = 0.5f + 1.5f * kit.Value(p);
            v = (float)Math.Round(v * 100f) * 0.01f;
            if (v == Prefs.ArtScale) return;
            Prefs.ArtScale = v;
            owner.Invalidate();
            Repaint();
        }

        // 滚一格 = 5%：和控制面板两根滑条同一档，同样量化到 1%、同样夹在 0.5~2.0。
        void StepScale(int dir)
        {
            if (dir == 0) return;
            float v = Prefs.ArtScale + (dir > 0 ? 0.05f : -0.05f);
            if (v < 0.5f) v = 0.5f;
            else if (v > 2f) v = 2f;
            v = (float)Math.Round(v * 100f) * 0.01f;
            if (v == Prefs.ArtScale) return;
            Prefs.ArtScale = v;
            owner.Invalidate();
            Repaint();
        }

        // 滚轮：指针在滑条上下 12dip 的带子里就调倍率（和控制面板的滑条一个手感），
        // 别处不拦——列表本来没有滚动条。
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (HandleWheel(e.Delta, PointToScreen(e.Location))) return;
            base.OnMouseWheel(e);
        }

        // 这张窗不抢焦点，WM_MOUSEWHEEL 的焦点路由经常到不了它，
        // 所以控制面板的全局滚轮钩子会按屏幕坐标把滚轮转进来。
        internal bool HandleWheel(int delta, Point screenPt)
        {
            if (delta == 0 || !Visible || IsDisposed) return false;
            SliderKit kit = SliderKit.Make(scaleArea, scaleGrow, F);
            float pad = UiScale.Px(SliderKit.NearPx);
            if (!kit.Near(PointToClient(screenPt), pad, pad)) return false;
            StepScale(delta > 0 ? 1 : -1);
            AimScaleGrow(1f);
            return true;
        }

        bool HitScale(Point p)
        {
            SliderKit kit = SliderKit.Make(scaleArea, scaleGrow, F);
            return kit.Near(p, UiScale.Px(SliderKit.NearPx), UiScale.Px(SliderKit.NearPx));
        }

        int Hit(Point p)
        {
            if (addBox.Contains(p)) return 1;
            if (HitScale(p)) return 2;
            if (outlineBox.Contains(p)) return 3;
            for (int i = 0; i < rows.Count; i++)
            {
                if (rows[i].File == null) continue;
                if (rows[i].Delete.Contains(p)) return 200 + i;
                if (rows[i].Box.Contains(p)) return 100 + i;
            }
            return 0;
        }

        protected override bool ContentHit(Point p)
        {
            if (Hit(p) != 0) return true;
            // 预览框和“调整大小 1.00×”这些只看的区域也算内容：
            // 以前它们落在 Hit==0 里，点一下整张窗就直接收掉了，很容易误触。
            return previewBox.Contains(p) || scaleLabel.Contains(p) || scaleValue.Contains(p);
        }

        protected override void OnContentHover(MouseEventArgs e)
        {
            int zone = Hit(e.Location);
            if (zone != hot) { hot = zone; Repaint(); }
            AimScaleGrow(zone == 2 ? 1f : 0f);
            AimTick(zone == 3 ? TickHot : 1f);
            Cursor = zone == 0 ? Cursors.Default : Cursors.Hand;
        }

        // 指针离开整张窗（不再有 MouseMove）时把悬停态收回，免得按钮一直停在大号。
        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hot != 0) { hot = 0; Repaint(); }
            AimScaleGrow(0f);
            AimTick(1f);
            Cursor = Cursors.Default;
        }

        protected override void OnContentDown(MouseEventArgs e)
        {
            int zone = Hit(e.Location);
            if (zone == 2)
            {
                scaleDrag = true;
                SetScale(e.Location);
                return;
            }
            if (zone == 3)
            {
                AimTick(TickPress);   // 按下去先缩，松手在 OnContentUp 里弹回
                Prefs.ArtOutline = !Prefs.ArtOutline;
                Prefs.Save();
                owner.Invalidate();
                Repaint();
                return;
            }
            if (zone == 1)
            {
                using (OpenFileDialog dialog = new OpenFileDialog())
                {
                    dialog.Multiselect = true;
                    dialog.Filter = MediaLoader.DialogFilter;
                    dialog.Title = "选择滑块图片";
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    int added = logos.Import(dialog.FileNames);
                    message = added == 0 ? "没有可导入的图片" : "已添加 " + added + " 张";
                    owner.OnLogosChanged();
                    Repaint();
                }
                return;
            }
            if (zone >= 200 && zone < 300)
            {
                Row row = rows[zone - 200];
                logos.Delete(row.File);
                message = "已删除";
                owner.OnLogosChanged();
                return;
            }
        }

        protected override void OnContentDrag(MouseEventArgs e)
        {
            if (scaleDrag) SetScale(e.Location);
        }

        protected override void OnContentUp(MouseEventArgs e)
        {
            if (scaleDrag)
            {
                scaleDrag = false;
                Prefs.Save();
            }
            // 松手：还压在勾选按钮上就弹回“靠近放大”，否则回原样。
            AimTick(outlineBox.Contains(e.Location) ? TickHot : 1f);
        }
    }

    // 说明：所有功能一页列清，自绘滚动。
    sealed class HelpForm : FloatForm
    {
        struct Line
        {
            internal string Text;
            internal bool Head;
            internal int Link;   // 0 普通 1 反馈邮箱（点击复制） 2 git 仓库（点击复制）
            internal int Link2;  // 一行两个链接时右边那段（0 没有）
            internal int Split;  // 右边那段从第几个字符开始（-1 没有）
            internal float Height;
            internal float HotA, HotB;  // 悬停进度 0→1（0.15 秒平滑放大到 105%）
            internal RectangleF Rect;   // 上一次画在客户区的命中矩形（第一段 / 整行）
            internal RectangleF Rect2;  // 右边那段链接的命中矩形
        }

        // 链接种类
        const int LinkNone = 0, LinkMail = 1, LinkGit = 2;

        // 反馈邮箱：点说明里的那一行就把它复制走（用户要求的交互）
        const string FeedbackMail = "3206935098@qq.com";
        const string FeedbackCopied = "反馈邮箱已复制";
        // git 仓库：点一下复制地址（用户要求：浏览器跳转不稳，改成和邮箱一样点击复制）
        const string RepoUrl = "https://github.com/mortal-2000/Screen-Dimming-Filter";
        const string RepoLabel = "git仓库";
        const string RepoCopied = "仓库地址已复制";
        // 两个链接排在同一行：说明文本里用空格隔开，这里按空格切开；显示时整对居中，
        // 中间的空隙再比文本里少一个空格宽（用户要求：居中、间隔收一个空格）
        // 鼠标靠近时链接文字放大 5%（整段等比几何缩放，字号和颜色都不动）
        const float LinkSize = 8.5f;
        const float LinkHoverScale = 1.05f;

        // 说明文本在 src\说明文本.txt：以 "# " 开头的是小标题，空行分段。
        // 构建时用 /resource: 打进程序（build.ps1），改文字不用再动代码。
        static readonly string[] Fallback =
        {
            "# 基础",
            "滑块：拖动或滚动调整",
            "按住：拖动窗口",
            "点一下滑块：直接打开设置",
            "将窗口拖到屏幕中下方以关闭应用",
            "# 设置",
            "自适应滤镜：遇频闪/亮斑临时加浓",
            "自定义滑块：最多10张素材，自动扫描缩放",
            "滚轮：在窗口上调浓度，在滑条上调数值",
            "# 声明",
            "该应用由@bilibili摸头神力庇佑制作",
            "git仓库        反馈邮箱",
        };

        static string[] content;

        static string[] Content
        {
            get
            {
                if (content == null) content = LoadContent();
                return content;
            }
        }

        static string[] LoadContent()
        {
            try
            {
                using (Stream s = typeof(HelpForm).Assembly.GetManifestResourceStream("ScreenDimmer.HelpText"))
                {
                    if (s != null)
                    {
                        using (StreamReader reader = new StreamReader(s, Encoding.UTF8))
                        {
                            List<string> list = new List<string>();
                            string line;
                            while ((line = reader.ReadLine()) != null) list.Add(line.TrimEnd());
                            while (list.Count > 0 && list[list.Count - 1].Length == 0)
                                list.RemoveAt(list.Count - 1);
                            if (list.Count > 0) return list.ToArray();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // 资源读不出来就退回内置副本：说明页不能因为一个文件打不开就空着。
                Trace.Log("help text load failed: " + ex.GetType().Name + " " + ex.Message);
            }
            return Fallback;
        }

        // 宽度按最长那句中文定：304dip 里正文区 268dip（125% 下 335px），
        // 现在最长的一句是“将窗口拖到屏幕中下方以关闭应用”，仍在 335px 以内不折行。
        // 四周留白一律 18dip：标题从 (18,18) 起，正文接在标题带下面
        // （18+26 标题带 +4 间隙 = 48），最后一行离窗口底也是 18。
        const int WidthDip = 304;
        // 收窄的下限：再窄“使用说明”这个标题和最长的那几句就挤了
        const int MinWidthDip = 250;
        const int PadXDip = 18, PadTopDip = 48, PadBottomDip = 18;

        // 说明页标题放大 20%：10 → 12pt；左端仍和正文同一条 18dip 线，只向右微移 1.5dip
        // （用户要求“放大 20% 并向右移动一点，左端对齐”）。
        protected override float TitleSize { get { return 12f; } }

        // 本轮：窗口内的元素（标题、正文、链接）整体上移 4px（用户指定）。
        // 窗口本身的框不动，所以底部留白会多出这 4px。
        const float LiftPx = 4f;

        protected override RectangleF TitleBox
        {
            get { return Dip(PadXDip + 1.5f, PadXDip - LiftPx / F, 240f, 26f); }
        }

        readonly List<Line> lines = new List<Line>();
        int contentHeight;
        int hoverLink = -1;   // 鼠标指着的链接行（-1 没有）
        int hoverPart;        // 那行里的第几段链接（0 左 1 右）
        // 链接悬停放大：0.15 秒走完全程，曲线在绘制那边用 smoothstep，所以进去出来
        // 都是两头慢中间快；用一个 15ms 的计时器推进，全部到位就停。
        const int LinkHoverMs = 150;
        readonly Timer linkTimer = new Timer();
        long linkTick = -1;
        // 「反馈邮箱已复制」的小提示：弹出后 1.5 秒淡出，用一个 60ms 的计时器驱动重绘
        readonly Timer toastTimer = new Timer();
        long toastAt = -1;
        string toastText = FeedbackCopied;

        internal HelpForm(ControlForm form) : base(WidthDip, 300)
        {
            // 宽度不再写死：先按 304dip 排一遍，量出排出来最宽的那一句，再把窗口收窄到
            // “那句 + 左右各 18dip 留白”。这样靠外那一侧就贴着文字右端，留白和左边一样宽
            // （用户要求）；否则正文区固定 268dip 时右侧会空出一条。
            int widthDip = WidthDip;
            using (Bitmap canvas = new Bitmap(1, 1))
            using (Graphics g = Graphics.FromImage(canvas))
            {
                for (int pass = 0; pass < 4; pass++)
                {
                    float widest = BuildLines(g, widthDip);
                    int fit = (int)Math.Ceiling(widest / F) + PadXDip * 2 + 1;
                    fit = Math.Max(MinWidthDip, Math.Min(WidthDip, fit));
                    if (Math.Abs(fit - widthDip) <= 1)
                    {
                        widthDip = fit;
                        break;
                    }
                    widthDip = fit;
                }
            }
            // 内容有多少就长多高，说明页不再留一页空白；底部只有 18dip 留白，
            // 复制提示改到标题行右侧，不再单独占一条底带（用户要求四边等距）。
            ClientSize = new Size(UiScale.Px(widthDip),
                UiScale.Px(contentHeight + PadTopDip + PadBottomDip));
            ResetRegion();

            toastTimer.Interval = 60;
            toastTimer.Tick += delegate
            {
                Repaint();
                if (UiClock.NowMs - toastAt > 1500) toastTimer.Stop();
            };

            linkTimer.Interval = 15;
            linkTimer.Tick += delegate { StepLinks(); };
        }

        // 推进所有链接的悬停进度：朝“鼠标正指着这一段”的目标走，0.5 秒走完全程。
        static float LinkMove(float value, float target, float step)
        {
            if (value < target) return Math.Min(target, value + step);
            if (value > target) return Math.Max(target, value - step);
            return value;
        }

        void StepLinks()
        {
            long now = UiClock.NowMs;
            // 第一拍只用来对时：dt 要从这一拍起算。否则第一拍 dt=0、进度不动，
            // 下面「到目标了就停表」会当场把计时器停掉，动画永远停在 0。
            if (linkTick < 0) { linkTick = now; return; }
            float step = Math.Min(1f, (now - linkTick) / (float)LinkHoverMs);
            linkTick = now;
            bool busy = false;
            for (int i = 0; i < lines.Count; i++)
            {
                Line line = lines[i];
                if (line.Link == LinkNone) continue;
                float targetA = i == hoverLink && hoverPart == 0 ? 1f : 0f;
                float targetB = i == hoverLink && hoverPart == 1 ? 1f : 0f;
                float a = LinkMove(line.HotA, targetA, step);
                float b = LinkMove(line.HotB, targetB, step);
                if (a != line.HotA || b != line.HotB)
                {
                    line.HotA = a;
                    line.HotB = b;
                    lines[i] = line;
                }
                // 看「到没到目标」，而不是「这一拍挪没挪」：step 小的时候容易误判
                if (a != targetA || b != targetB) busy = true;
            }
            Repaint();
            if (!busy) linkTimer.Stop();
        }

        // 悬停判定变了就重启推进：计时器只在有动画的时候跑
        void KickLinks()
        {
            linkTick = -1;
            linkTimer.Start();
        }

        // 按给定宽度排一遍行，返回排出来最宽那一行的像素宽度（窗口收窄要用它反推）。
        // 每次重排都从头来：lines / contentHeight 是累加的，不清掉会越排越长。
        float BuildLines(Graphics g, int widthDip)
        {
            lines.Clear();
            contentHeight = 0;
            // 长句按字符折行：中文逐字断，英文 / 数字 / 邮箱整段不许拆。
            float width = (widthDip - PadXDip * 2) * F;
            float widest = 0f;
            foreach (string text in Content)
            {
                bool head = text.StartsWith("#");
                string body = head ? text.Substring(1).Trim() : text;
                if (body.Length == 0) { AddLine(string.Empty, false, LinkNone); continue; }
                // 正文里带邮箱 / 写“git仓库地址”的那一行自动算超链接：不用在说明文本里写字法
                if (!head && body.StartsWith(RepoLabel))
                {
                    // 「git仓库地址        反馈邮箱」：标签后面第一个非空格处切开，
                    // 左边是仓库、右边是反馈邮箱；绘制时整对居中、间隔收掉一个空格。
                    int at = RepoLabel.Length;
                    while (at < body.Length && body[at] == ' ') at++;
                    if (at < body.Length)
                    {
                        AddLine(body, false, LinkGit, at, LinkMail);
                        widest = Math.Max(widest, Measure(g, body, FontFor(false)));
                        continue;
                    }
                }
                int link = !head && body.StartsWith(RepoLabel) ? LinkGit
                         : (!head && HasMail(body) ? LinkMail : LinkNone);
                foreach (string piece in Wrap(g, body, FontFor(head), width))
                {
                    AddLine(piece, head, link);
                    widest = Math.Max(widest, Measure(g, piece, FontFor(head)));
                }
            }
            return widest;
        }

        static Font FontFor(bool head)
        {
            return head ? Skin.F(9.5f, FontStyle.Bold) : Skin.F(8.5f, FontStyle.Regular);
        }

        // 量宽用 Typographic：默认格式会在两端各多算一圈字距，照它定窗口宽度的话
        // 右边留白会比左边宽一截（用户要求四边等距）。
        static float Measure(Graphics g, string text, Font font)
        {
            return g.MeasureString(text, font, int.MaxValue,
                StringFormat.GenericTypographic).Width;
        }

        void AddLine(string text, bool head, int link)
        {
            AddLine(text, head, link, -1, LinkNone);
        }

        void AddLine(string text, bool head, int link, int split, int link2)
        {
            Line line = new Line();
            line.Text = text;
            line.Head = head;
            line.Link = link;
            line.Split = split;
            line.Link2 = link2;
            line.Height = head ? 30f : 18f;
            lines.Add(line);
            contentHeight += (int)line.Height;
        }

        static bool HasMail(string text)
        {
            return text.IndexOf('@') >= 0 && text.IndexOf('.') > text.IndexOf('@');
        }

        // 把一串文字切成不可再分的单位：连着的英文 / 数字 / 邮箱算一个单位。
        static List<string> Units(string text)
        {
            List<string> units = new List<string>();
            StringBuilder run = new StringBuilder();
            foreach (char c in text)
            {
                bool word = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                            (c >= '0' && c <= '9') || c == '@' || c == '.' || c == '_' ||
                            c == '/' || c == '-' || c == '+' || c == '%' || c == '~' ||
                            c == '×';
                if (word) { run.Append(c); continue; }
                if (run.Length > 0) { units.Add(run.ToString()); run.Length = 0; }
                units.Add(c.ToString());
            }
            if (run.Length > 0) units.Add(run.ToString());
            return units;
        }

        static List<string> Wrap(Graphics g, string text, Font font, float width)
        {
            List<string> result = new List<string>();
            StringBuilder line = new StringBuilder();
            foreach (string unit in Units(text))
            {
                if (line.Length > 0 &&
                    Measure(g, line.ToString() + unit, font) > width)
                {
                    result.Add(line.ToString());
                    line.Length = 0;
                    if (unit == " ") continue;
                }
                line.Append(unit);
            }
            if (line.Length > 0) result.Add(line.ToString());
            if (result.Count == 0) result.Add(string.Empty);
            return result;
        }

        protected override string TitleText { get { return "使用说明"; } }

        RectangleF View
        {
            get
            {
                return new RectangleF(UiScale.Px(PadXDip), UiScale.Px(PadTopDip) - LiftPx,
                    Math.Max(40f, ClientSize.Width - UiScale.Px(PadXDip * 2)),
                    Math.Max(20f, ClientSize.Height - UiScale.Px(PadTopDip + PadBottomDip)));
            }
        }

        protected override void DrawContent(Graphics g)
        {
            RectangleF view = View;
            GraphicsState state = g.Save();
            g.SetClip(view, CombineMode.Replace);

            float y = view.Top;
            for (int i = 0; i < lines.Count; i++)
            {
                Line line = lines[i];
                float height = line.Height * F;
                RectangleF box = new RectangleF(view.Left, y, view.Width, height);
                line.Rect = box;
                lines[i] = line;
                if (y + height >= view.Top && y <= view.Bottom)
                {
                    // 鼠标停在链接上：0.15 秒平滑放大到 105%（只是几何放大，字号和颜色都不动）
                    if (line.Link2 != LinkNone && line.Split > 0)
                    {
                        // 一行两段链接（仓库 + 反馈邮箱）：整对左对齐到正文左端（本轮用户要求
                        // 全部左端对齐，不再居中），中间的空隙比说明文本里少一个空格。
                        // 位置一律用常态字号量，悬停放大时另一段不会跟着挪。
                        Font normal = Skin.F(LinkSize, FontStyle.Regular);
                        string left = line.Text.Substring(0, line.Split).TrimEnd();
                        string right = line.Text.Substring(line.Split);
                        float leftW = g.MeasureString(left, normal).Width;
                        float rightW = g.MeasureString(right, normal).Width;
                        int spaces = Math.Max(1, (line.Split - left.Length) - 1);
                        float gap = SpaceAdvance(g, new string(' ', spaces), normal);
                        if (gap < 1f) gap = SpaceAdvance(g, " ", normal);
                        float x1 = box.Left;
                        float x2 = x1 + leftW + gap;
                        RectangleF leftBox = new RectangleF(x1, box.Top,
                            Math.Max(20f, leftW + 8f * F), height);
                        RectangleF rightBox = new RectangleF(x2, box.Top,
                            Math.Max(20f, rightW + 8f * F), height);
                        // 两段都从左端起画：5% 的放大量朝右扩，框里留的余量够了
                        DrawLinkRun(g, left, leftBox, line.HotA, false);
                        DrawLinkRun(g, right, rightBox, line.HotB, false);
                        // 命中区只圈文字本身（左右各放宽 2dip）：点在空白处不算
                        line.Rect = new RectangleF(x1 - 2f * F, box.Top,
                            leftW + 4f * F, height);
                        line.Rect2 = new RectangleF(x2 - 2f * F, box.Top,
                            rightW + 4f * F, height);
                        lines[i] = line;
                    }
                    else if (line.Link != LinkNone)
                    {
                        DrawLinkRun(g, line.Text, box, line.HotA, false);
                        line.Rect = new RectangleF(box.Left - 2f * F, box.Top,
                            g.MeasureString(line.Text, Skin.F(LinkSize, FontStyle.Regular)).Width + 4f * F,
                            height);
                        lines[i] = line;
                    }
                    else
                    {
                        Font font = line.Head ? Skin.F(9.5f, FontStyle.Bold)
                            : Skin.F(LinkSize, FontStyle.Regular);
                        // 排版框按“墨迹”（Typographic 量宽）定，但 DrawString 的排版宽度
                        // 比墨迹宽一截（两端各带一点字距），框正好卡墨迹时会触发省略号。
                        // 画的时候把框向右放宽，文字位置不变，只是不再裁切。
                        Skin.Label(g, line.Text, font, line.Head ? Skin.Warm : Skin.TextColor,
                            new RectangleF(box.X, box.Y, box.Width + 24f, box.Height),
                            StringAlignment.Near, 1f);
                        line.Rect = box;
                        lines[i] = line;
                    }
                }
                y += height;
            }
            g.Restore(state);

            DrawToast(g, view);
        }

        // 一段超链接文字：常态 8.5pt。鼠标靠近时**不换字号、不变色**，整段以左端
        // （anchorRight 时以右端）为锚点在 0.5 秒内平滑放大到 120% —— 画布级几何缩放，
        // 字形等比，不会被单独横向/纵向拉长；底下那条细线跟着一起放大。
        void DrawLinkRun(Graphics g, string text, RectangleF area, float hot, bool anchorRight)
        {
            Font font = Skin.F(LinkSize, FontStyle.Regular);
            float k = 1f + (LinkHoverScale - 1f) * Ease.Smooth(Ease.Clamp01(hot));
            float textW = g.MeasureString(text, font).Width;
            RectangleF draw = new RectangleF(area.Left, area.Top,
                Math.Max(area.Width, textW * k + 4f * F), area.Height);
            GraphicsState state = g.Save();
            if (k > 1.0005f)
            {
                // 左边那段以左端为锚往外长，右边那段以右端为锚往回收着长：
                // 两边都朝窗内膨胀，120% 时才不会被视口裁掉。
                float ax = anchorRight ? area.Right : area.Left;
                g.TranslateTransform(ax, area.Top);
                g.ScaleTransform(k, k);
                g.TranslateTransform(-ax, -area.Top);
            }
            Skin.Label(g, text, font, Skin.Warm, draw, StringAlignment.Near, 1f);
            DrawLinkUnderline(g, area, textW);
            g.Restore(state);
        }

        // 细下划线：长度按常态字号的文字宽度算，和文字在同一个坐标系里，缩放时一起放大。
        // 颜色和粗细不随悬停变化（用户要求：放大可以，不要变色）。
        void DrawLinkUnderline(Graphics g, RectangleF area, float textW)
        {
            float under = Math.Min(area.Right - 2f * F, area.Left + textW + 1f * F);
            using (Pen pen = new Pen(Color.FromArgb(120, Skin.Warm), Math.Max(1f, F)))
                g.DrawLine(pen, area.Left + 1f * F, area.Top + 16.5f * F, under, area.Top + 16.5f * F);
        }

        // 一串空格的净宽度：MeasureString 对结尾空格各家算法不一，前后挂哨兵量差值最稳
        static float SpaceAdvance(Graphics g, string spaces, Font font)
        {
            if (string.IsNullOrEmpty(spaces)) return 0f;
            return g.MeasureString(spaces + "|", font).Width - g.MeasureString("|", font).Width;
        }

        // 点击反馈：标题行右侧的一颗小胶囊，1.5 秒后淡出。文案由调用方给
        // （复制仓库 / 复制邮箱各不一样）。放在标题行而不是压在正文上：说明页最后一行
        // 正好是链接本身，盖上去谁也看不清；同时不再单独占一条底带，四边留白就能等距。
        void DrawToast(Graphics g, RectangleF view)
        {
            if (toastAt < 0) return;
            long age = UiClock.NowMs - toastAt;
            if (age > 1500) { toastAt = -1; return; }
            float fade = age > 1100 ? (1500 - age) / 400f : 1f;
            if (fade < 0f) fade = 0f;

            Font font = Skin.F(8.5f, FontStyle.Regular);
            string text = string.IsNullOrEmpty(toastText) ? FeedbackCopied : toastText;
            float textW = g.MeasureString(text, font).Width;
            float w = textW + 20f * F;
            float h = 22f * F;
            RectangleF title = TitleBox;
            RectangleF box = new RectangleF(
                ClientSize.Width - UiScale.Px(PadXDip) - w,
                title.Top + (title.Height - h) * 0.5f, w, h);
            using (GraphicsPath path = Ink.Round(box, h * 0.5f))
                Ink.Fill(g, path, Color.FromArgb((int)(222 * fade), 40, 43, 52));
            Skin.Label(g, text, font,
                Color.FromArgb((int)(245 * fade), 255, 178, 84), box, StringAlignment.Center, 1f);
        }

        void ShowToast(string text)
        {
            toastText = text;
            toastAt = UiClock.NowMs;
            toastTimer.Start();
            Repaint();
        }

        // 命中超链接：返回被指到的那一行（-1 没指到），part 给出行里的第几段（0 左 1 右）。
        // 鼠标悬停和点击都用它。
        int LinkAt(Point p, out int part)
        {
            part = 0;
            for (int i = 0; i < lines.Count; i++)
            {
                Line line = lines[i];
                if (line.Link == LinkNone) continue;
                if (Fits(line.Rect, p)) { part = 0; return i; }
                if (line.Link2 != LinkNone && Fits(line.Rect2, p)) { part = 1; return i; }
            }
            return -1;
        }

        int LinkAt(Point p)
        {
            int part;
            return LinkAt(p, out part);
        }

        static bool Fits(RectangleF box, Point p)
        {
            return box.Height > 0f && p.X >= box.Left && p.X <= box.Right &&
                   p.Y >= box.Top && p.Y <= box.Bottom;
        }

        protected override bool ContentHit(Point p) { return LinkAt(p) >= 0; }

        // 悬停高亮：放大、加粗、手型光标都在 DrawContent 里按 hoverLink / hoverPart 画
        protected override void OnContentHover(MouseEventArgs e)
        {
            int part;
            int hot = LinkAt(e.Location, out part);
            if (hot == hoverLink && part == hoverPart) return;
            hoverLink = hot;
            hoverPart = part;
            Cursor = hot >= 0 ? Cursors.Hand : Cursors.Default;
            KickLinks();
            Repaint();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoverLink < 0) return;
            hoverLink = -1;
            hoverPart = 0;
            Cursor = Cursors.Default;
            KickLinks();
            Repaint();
        }

        protected override void OnContentUp(MouseEventArgs e)
        {
            base.OnContentUp(e);
            int part;
            int hit = LinkAt(e.Location, out part);
            if (hit < 0) return;
            int kind = part == 0 ? lines[hit].Link : lines[hit].Link2;
            if (kind == LinkGit) CopyRepo();
            else if (kind == LinkMail) CopyMail();
        }

        // git 仓库：点一下把地址写进剪贴板（用户要求改成和邮箱一样的点击复制）。
        // 原先走 ShellExecute 拉起默认浏览器，但用户机器上 Edge 被以管理员权限运行的
        // 实例占着，普通权限进程再去拉起只会弹“未响应，是否用普通权限重启”，点了没反应；
        // 改成复制之后就不再跟浏览器权限较劲了。
        void CopyRepo()
        {
            if (CopyText(RepoUrl, "help: repo address copied")) ShowToast(RepoCopied);
        }

        // 反馈邮箱：写进剪贴板，再在窗口底部弹一条“反馈邮箱已复制”
        void CopyMail()
        {
            if (CopyText(FeedbackMail, "help: feedback mail copied")) ShowToast(FeedbackCopied);
        }

        static bool CopyText(string text, string log)
        {
            try
            {
                Clipboard.SetText(text);
                Trace.Log(log);
                return true;
            }
            catch (Exception ex)
            {
                Trace.Log("help: clipboard failed " + ex.GetType().Name);
                return false;
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            toastTimer.Stop();
            toastTimer.Dispose();
            linkTimer.Stop();
            linkTimer.Dispose();
            base.OnFormClosed(e);
        }

    }

    // 其他设置：不透明度上限 + 采样密集度 + 开机自启动 + 滚轮调节反转。
    sealed class OtherForm : FloatForm
    {
        // 一根滑条的全部动画状态：两根滑条各持一份，绘制/推进完全共用一套代码。
        sealed class Knob
        {
            internal float Focus, Show;      // 目标值 / 显示值（平滑追）
            internal float Spin, Hot, Thumb; // 自转、靠近轨道、贴住齿轮
            internal float Twist, Overspin, DragSpin, DragAngle;
            internal float Bump, Grow;       // 数值弹一下 / 轨道加粗
            internal bool Press;
            internal bool WasNearTrack, WasNearThumb;
            internal long WheelAt = -1;
        }

        readonly ControlForm owner;
        RectangleF check1, check2;
        RectangleF sensLabel, sensValue, sensTrack;
        RectangleF densLabel, densValue, densTrack;
        readonly Knob sens = new Knob();
        readonly Knob dens = new Knob();
        readonly Timer animTimer = new Timer();
        long gearStamp = -1;
        // 基础半径按齿轮表的加性公式：端头 8.4dip + 留白 3.6dip = 12.0dip
        // （125% 下 15px，和弹窗滑条那颗一样大）。下面靠近/贴住各用 SliderKit 的
        // GearStepDip 往上加，不再乘 1.1/0.2 那套百分比。
        const float SensGear = 8.4f + SliderKit.GearPadDip;
        const float SensOverspinStep = 8.3f;
        const int SensIdleMs = 260;
        // 第一条滑条管“滤镜不透明度上限”：50%~85%，一格 5%（上限 7 格走完）。
        const float CapMin = 50f, CapMax = 85f;
        const float CapStep = 5f;
        const float CapSpan = CapMax - CapMin;
        // 第二条管“采样密集度”：1.0~3.0，一格 0.1；格边长 = 40px ÷ 密集度
        // （1.0 隔 40px、2.0 隔 20px、3.0 约 13px），采样频率 = 10 + 密集度 × 5 Hz。
        const float DensMin = 1.0f, DensMax = 3.0f;
        const float DensStep = 0.1f;
        const float DensSpan = DensMax - DensMin;

        internal OtherForm(ControlForm form) : base(167, 231)
        {
            owner = form;
            // 滑条整体右移 3px（用户要求），两条轨道、两个数值框一起挪。
            sensLabel = Dip(12f, 38f, 92f, 18f);
            sensValue = Dip(98.2f, 36f, 50f, 20f);
            sensTrack = Dip(13.4f, 63f, 134.2f, 16.8f);

            densLabel = Dip(12f, 90f, 92f, 18f);
            densValue = Dip(98.2f, 88f, 50f, 20f);
            densTrack = Dip(13.4f, 115f, 134.2f, 16.8f);

            // 勾选项上端到第二条滑条下端的距离 = “其他设置”文字下端到“不透明度上限”
            // 文字上端的距离（约 13dip），两个勾选项仍彼此相隔 34dip。
            check1 = Dip(12f, 144.8f, 143f, 34f);
            check2 = Dip(12f, 178.8f, 143f, 34f);
            sens.Focus = sens.Show = Prefs.OpacityCap;
            dens.Focus = dens.Show = Prefs.DensityValue;
            animTimer.Interval = 16;
            animTimer.Tick += delegate { StepGear(); };
        }

        protected override string TitleText { get { return "其他设置"; } }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            // 浮窗正好开在光标下时不会收到 MouseMove，也得让齿轮先转起来
            KickGear();
        }

        protected override void DrawContent(Graphics g)
        {
            DrawKnob(g, sens, sensLabel, "不透明度上限", sensValue,
                ((int)Math.Round(sens.Show)) + "%", sensTrack, CapMin, CapSpan);
            DrawKnob(g, dens, densLabel, "采样密集度", densValue,
                dens.Show.ToString("0.0") + "×", densTrack, DensMin, DensSpan);

            Check(g, check1, Prefs.AutoStart, "开机自启动", "这玩意真的要介绍吗");
            Check(g, check2, Prefs.WheelReverse, "滚轮调节反转", "滚轮方向整体取反");
        }

        // 一根滑条：标签 + 数值 + 槽 + 齿轮，两条滑条共用这一份画法。
        void DrawKnob(Graphics g, Knob k, RectangleF label, string title,
            RectangleF valueBox, string valueText, RectangleF area, float min, float span)
        {
            Skin.Label(g, title, Skin.F(10f, FontStyle.Regular), Skin.TextColor,
                label, StringAlignment.Near, 1f);
            Skin.Label(g, valueText, Skin.F(10.5f, FontStyle.Bold),
                Ink.Mix(Skin.Warm, Skin.TextColor, Math.Min(1f, k.Bump)),
                valueBox, StringAlignment.Far, 1f);

            float t = KnobRatio(k, min, span);
            // 和设置面板同一条公式：靠近轨道时槽上下加粗 15%，齿轮再随靠近程度长大。
            SliderKit kit = SliderKit.Make(area, k.Grow, F);
            kit.Draw(g, t, 1f, Color.Empty);
            Skin.Gear(g, kit.X(t), kit.Y,
                // 和设置面板那两根同一套加性尺寸：靠近滑条 +1.2dip 半径（125% 下 +1.5px），
                // 再贴住滑块又 +1.2dip。以前这里是 ×(1.1+0.2)，一靠近直接胖三成，
                // 同一屏里比面板的齿轮还大一圈。
                SensGear * F + SliderKit.GearStepDip * F * (k.Grow + k.Thumb),
                k.Spin + k.Twist + k.Overspin + k.DragSpin, 1f,
                0.05f + 0.2f * k.Hot, k.Hot);
        }

        static float KnobRatio(Knob k, float min, float span)
        {
            if (span < 0.0001f) return 0f;
            return Math.Max(0f, Math.Min(1f, (k.Show - min) / span));
        }

        RectangleF Touch(RectangleF track)
        {
            return new RectangleF(track.Left - 4f * F, track.Top - 8f * F,
                track.Width + 8f * F, track.Height + 16f * F);
        }

        void StepGear()
        {
            long now = UiClock.NowMs;
            float dt = gearStamp < 0 ? 16f : Math.Min(50f, (float)(now - gearStamp));
            gearStamp = now;

            // 先让显示值追焦点，再拿显示值算滑块位置/齿轮角度
            bool dirty = Ease.Follow(ref sens.Show, sens.Focus, dt, 60.0);
            int cap = (int)Math.Round(sens.Show);
            if (cap != Prefs.OpacityCap)
            {
                Prefs.OpacityCap = cap;
                owner.OnOpacityCapChanged();
            }

            dirty |= Ease.Follow(ref dens.Show, dens.Focus, dt, 60.0);
            int tenths = (int)Math.Round(dens.Show * 10f);
            if (tenths != Prefs.DensityTenths) Prefs.DensityTenths = tenths;

            // 每帧重新看光标，而不是只信 hover 事件：浮窗可能被 owner 拖着走，
            // 光标不动时 hot 不会刷新，滑块滚转也得跟上。
            Point cursor = UiProbe.Client(this);
            bool inside = ClientRectangle.Contains(cursor);
            dirty |= StepKnob(sens, now, dt, cursor, inside, sensTrack,
                KnobRatio(sens, CapMin, CapSpan), "cap");
            dirty |= StepKnob(dens, now, dt, cursor, inside, densTrack,
                KnobRatio(dens, DensMin, DensSpan), "dens");

            if (!dirty) { animTimer.Stop(); gearStamp = -1; return; }
            Repaint();
        }

        bool StepKnob(Knob k, long now, float dt, Point cursor, bool inside,
            RectangleF area, float t, string name)
        {
            float radius = area.Height / 2f;
            float thumbX = area.Left + radius + (area.Width - radius * 2f) * t;
            float thumbY = area.Top + area.Height / 2f;
            bool nearTrack = inside &&
                cursor.X >= area.Left - 4f * F && cursor.X <= area.Right + 4f * F &&
                cursor.Y >= area.Top - 8f * F && cursor.Y <= area.Bottom + 8f * F;
            float reach = SensGear * F + UiScale.Px(1.2f) * k.Hot + 8f * F;
            float dx = cursor.X - thumbX, dy = cursor.Y - thumbY;
            bool nearThumb = inside && dx * dx + dy * dy <= reach * reach;
            if (nearTrack != k.WasNearTrack || nearThumb != k.WasNearThumb)
            {
                Trace.Log("other " + name + " hover track=" + nearTrack + " thumb=" + nearThumb +
                    " cursor=" + cursor.X + "," + cursor.Y);
                k.WasNearTrack = nearTrack;
                k.WasNearThumb = nearThumb;
            }

            bool dirty = Ease.Follow(ref k.Spin, -110f + 250f * t, dt, 60.0);
            dirty |= Ease.Follow(ref k.Hot, nearTrack ? 1f : 0f, dt, 80.0);
            dirty |= Ease.Follow(ref k.Thumb, nearThumb ? 1f : 0f, dt, 80.0);
            dirty |= Ease.Follow(ref k.Twist, nearThumb ? 360f : (nearTrack ? 180f : 0f), dt, 90.0);
            dirty |= Ease.Follow(ref k.DragSpin, k.DragAngle, dt, 35.0);
            if (k.WheelAt < 0 || now - k.WheelAt > SensIdleMs)
                dirty |= Ease.Follow(ref k.Overspin, 0f, dt, 110.0);
            dirty |= Ease.Follow(ref k.Bump, 0f, dt, 150.0);
            // 鼠标靠近滑条时槽加粗，和设置面板那两条完全一个手感
            dirty |= Ease.Follow(ref k.Grow, nearTrack ? 1f : 0f, dt, 55.0);
            return dirty;
        }

        void KickGear()
        {
            if (!animTimer.Enabled) animTimer.Start();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            NudgeWheel(e.Delta);
        }

        // 全局滚轮钩子拿不到这个窗的焦点，由 ControlForm 按屏幕坐标转进来。
        internal bool HandleWheel(int delta)
        {
            if (delta == 0) return false;
            NudgeWheel(delta);
            return true;
        }

        void NudgeWheel(int delta)
        {
            // 滚轮只推目标值，滑块由 StepGear 平滑追过去。
            // 光标在哪条滑条上就调哪条：上条 5%/格，下条 0.1/格。
            // 方向跟设置页一致（向上滚 = 数值变小），反转开关再整体取反。
            int sign = ControlForm.WheelSign(delta);
            Point cursor = UiProbe.Client(this);
            bool overDens = Touch(densTrack).Contains(cursor);
            Knob k = overDens ? dens : sens;
            float min = overDens ? DensMin : CapMin;
            float max = overDens ? DensMax : CapMax;
            float step = overDens ? DensStep : CapStep;
            float next = k.Focus + sign * step;
            next = Math.Max(min, Math.Min(max, next));
            next = overDens ? (float)Math.Round(next * 10f) / 10f : (float)Math.Round(next);
            if (Math.Abs(next - k.Focus) < 0.001f)
            {
                k.Overspin = GearMotion.Nudge(k.Overspin, sign, SensOverspinStep);
                k.Bump = 1f;
                k.WheelAt = UiClock.NowMs;
            }
            else
            {
                k.Focus = next;
            }
            KickGear();
            Repaint();
        }

        // 勾选项：方框 17dip，标题 10，说明 8。
        void Check(Graphics g, RectangleF row, bool on, string title, string hint)
        {
            RectangleF box = new RectangleF(row.Left + 3f * F, row.Top + 8f * F, 17f * F, 17f * F);
            using (GraphicsPath path = Ink.Round(box, 4.5f * F))
            {
                Ink.Fill(g, path, Color.FromArgb(on ? 62 : 30, 255, 255, 255));
                Ink.Edge(g, path, Color.FromArgb(on ? 170 : 80, on ? Skin.Warm : Color.White), 1f);
            }
            if (on)
            {
                using (Pen pen = new Pen(Skin.Warm, 1.9f * F))
                {
                    g.DrawLine(pen, box.Left + 4f * F, box.Top + 8.5f * F, box.Left + 7.5f * F, box.Bottom - 4f * F);
                    g.DrawLine(pen, box.Left + 7.5f * F, box.Bottom - 4f * F, box.Right - 3.5f * F, box.Top + 5f * F);
                }
            }
            Skin.Label(g, title, Skin.F(10f, FontStyle.Regular), Skin.TextColor,
                new RectangleF(box.Right + 9f * F, row.Top + 2f * F,
                    Math.Max(40f, row.Right - box.Right - 6f * F), 17f * F),
                StringAlignment.Near, 1f);
            Skin.Label(g, hint, Skin.F(8f, FontStyle.Regular), Skin.Soft,
                new RectangleF(box.Right + 9f * F, row.Top + 18f * F,
                    Math.Max(40f, row.Right - box.Right - 6f * F), 14f * F),
                StringAlignment.Near, 1f);
        }

        int Hit(Point p)
        {
            if (Touch(sensTrack).Contains(p)) return 2;
            if (Touch(densTrack).Contains(p)) return 4;
            if (check1.Contains(p)) return 1;
            if (check2.Contains(p)) return 3;
            return 0;
        }

        protected override bool ContentHit(Point p) { return Hit(p) != 0; }

        protected override void OnContentHover(MouseEventArgs e)
        {
            int zone = Hit(e.Location);
            // 离开滑条/滑块时也要踢一脚，否则定时器已停，sensTwist 会停在 360° 不回正
            KickGear();
            Cursor = zone == 0 ? Cursors.Default : Cursors.Hand;
        }

        protected override void OnContentDown(MouseEventArgs e)
        {
            sens.Press = dens.Press = false;
            int zone = Hit(e.Location);
            if (zone == 1)
            {
                Prefs.AutoStart = !Prefs.AutoStart;
                Startup.Apply(Prefs.AutoStart);
                Prefs.Save();
                Repaint();
                return;
            }
            if (zone == 3)
            {
                // 只翻转取值方向，不改已经滚过的数值
                Prefs.WheelReverse = !Prefs.WheelReverse;
                Prefs.Save();
                Trace.Log("wheel reverse=" + Prefs.WheelReverse);
                Repaint();
                return;
            }
            if (zone == 2 || zone == 4)
            {
                Knob k = zone == 2 ? sens : dens;
                k.Press = true;
                k.DragAngle = 0f;
                Capture = true;
                if (zone == 2) SetSens(e.X); else SetDens(e.X);
                KickGear();
            }
        }

        protected override void OnContentDrag(MouseEventArgs e)
        {
            if (sens.Press)
            {
                SetSens(e.X);
                UpdateDragAngle(e.X, sensTrack, sens);
            }
            else if (dens.Press)
            {
                SetDens(e.X);
                UpdateDragAngle(e.X, densTrack, dens);
            }
            else
            {
                return;
            }
            Trace.Log("other drag x=" + e.X);
            KickGear();
        }

        protected override void OnContentUp(MouseEventArgs e)
        {
            if (!sens.Press && !dens.Press) return;
            sens.Press = dens.Press = false;
            Capture = false;
            sens.DragAngle = dens.DragAngle = 0f;
            Prefs.Save();
            KickGear();
            Repaint();
        }

        // 越过端点继续拖：和设置页两条滑条完全同一套积分公式。
        void UpdateDragAngle(int x, RectangleF area, Knob k)
        {
            float radius = area.Height / 2f;
            float left = area.Left + radius, right = area.Right - radius;
            float over = x > right ? x - right : (x < left ? left - x : 0f);
            if (over <= 0f) { k.DragAngle = 0f; return; }
            float angle = GearMotion.DragAngle(over / F);
            k.DragAngle = x > right ? angle : -angle;
        }

        // 像素 x → 0..1（两端各留一个滑块半径）
        static float KnobT(int x, RectangleF area)
        {
            float radius = area.Height / 2f;
            float span = Math.Max(1f, area.Width - radius * 2f);
            return Math.Max(0f, Math.Min(1f, (x - (area.Left + radius)) / span));
        }

        void SetSens(int x)
        {
            float v = CapMin + CapSpan * KnobT(x, sensTrack);
            v = (float)Math.Round(v);
            if (Math.Abs(v - sens.Show) < 0.001f && Math.Abs(v - Prefs.OpacityCap) < 0.001f) return;
            // 拖动是直接操作，不走滚轮那套平滑
            sens.Focus = sens.Show = Prefs.OpacityCap = (int)v;
            owner.OnOpacityCapChanged();
            KickGear();
            Repaint();
        }

        void SetDens(int x)
        {
            float v = DensMin + DensSpan * KnobT(x, densTrack);
            v = (float)Math.Round(v * 10f) / 10f;
            if (Math.Abs(v - dens.Show) < 0.001f && Math.Abs(v - Prefs.DensityValue) < 0.001f) return;
            dens.Focus = dens.Show = v;
            Prefs.DensityTenths = (int)Math.Round(v * 10f);
            KickGear();
            Repaint();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            animTimer.Stop();
            animTimer.Dispose();
            base.OnFormClosed(e);
        }
    }

    // 监听显示器亮度键：这台机器没有可回读的面板亮度接口，只能从按键判断用户手动调了亮度。
    static class BrightnessKeys
    {
        const int WH_KEYBOARD_LL = 13;
        const int WM_KEYDOWN = 0x0100;
        const int WM_SYSKEYDOWN = 0x0104;
        const int VK_BRIGHTNESS_DOWN = 0x6F;
        const int VK_BRIGHTNESS_UP = 0x70;

        [StructLayout(LayoutKind.Sequential)]
        struct KBDLLHOOKSTRUCT
        {
            public int vkCode;
            public int scanCode;
            public int flags;
            public int time;
            public IntPtr dwExtraInfo;
        }

        delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        static LowLevelKeyboardProc proc;   // 保留强引用，否则委托会被回收
        static IntPtr hookId = IntPtr.Zero;

        internal static event Action Triggered;

        internal static bool Install()
        {
            if (hookId != IntPtr.Zero) return true;
            try
            {
                proc = HookProc;
                hookId = NativeMethods.SetWindowsHookEx(WH_KEYBOARD_LL, proc,
                    NativeMethods.GetModuleHandle(null), 0);
                Trace.Log("brightness hook=" + (hookId != IntPtr.Zero));
            }
            catch (Exception ex)
            {
                Trace.Log("brightness hook failed: " + ex.GetType().Name);
                hookId = IntPtr.Zero;
            }
            return hookId != IntPtr.Zero;
        }

        internal static void Uninstall()
        {
            if (hookId == IntPtr.Zero) return;
            try { NativeMethods.UnhookWindowsHookEx(hookId); } catch { }
            hookId = IntPtr.Zero;
            proc = null;
        }

        static IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                int msg = wParam.ToInt32();
                if (nCode >= 0 && (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN))
                {
                    KBDLLHOOKSTRUCT info = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(
                        lParam, typeof(KBDLLHOOKSTRUCT));
                    if (info.vkCode == VK_BRIGHTNESS_DOWN || info.vkCode == VK_BRIGHTNESS_UP)
                    {
                        Action handler = Triggered;
                        if (handler != null) handler();
                    }
                }
            }
            catch { }
            return NativeMethods.CallNextHookEx(hookId, nCode, wParam, lParam);
        }
    }
}
