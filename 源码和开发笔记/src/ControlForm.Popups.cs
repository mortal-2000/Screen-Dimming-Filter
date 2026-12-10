// ControlForm 的弹窗部分：说明 / 其他设置 / 自定义滑块三个浮窗的打开、跟随与收起。

using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Threading;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

namespace ScreenDimmer
{
    // 弹窗（帮助 / 其他设置 / 自定义滑块）的打开、跟随与自动收起。
    // 从 ControlForm.cs 里拆出来：这部分只跟 Popup 打交道，单独一个文件更好读。
    sealed partial class ControlForm
    {
        // ---- 弹窗 --------------------------------------------------------------

        static bool PopupOpen(Form form)
        {
            if (form == null || form.IsDisposed) return false;
            FloatForm popup = form as FloatForm;
            return popup == null || !popup.Retracting;   // 正在缩回去的不算“还开着
        }

        static void ClosePopup(Form form)
        {
            if (PopupOpen(form)) form.Close();
        }

        // 点按钮：同一个开着就关；换一个就直接变形过去，不先收起
        void ToggleCustom() { TogglePopup(PopupKind.Custom); }
        void ToggleHelp() { TogglePopup(PopupKind.Help); }
        void ToggleOther() { TogglePopup(PopupKind.Other); }

        void TogglePopup(PopupKind kind)
        {
            Form open = PopupForm(kind);
            if (PopupOpen(open))
            {
                open.Close();
                return;
            }
            OpenPopup(kind);
        }

        static Zone ZoneOf(PopupKind kind)
        {
            if (kind == PopupKind.Help) return Zone.BtnHelp;
            if (kind == PopupKind.Other) return Zone.BtnOther;
            return Zone.BtnCustom;
        }

        Form PopupForm(PopupKind kind)
        {
            if (kind == PopupKind.Custom) return custom;
            if (kind == PopupKind.Help) return help;
            if (kind == PopupKind.Other) return other;
            return null;
        }

        PopupKind KindOf(Form form)
        {
            if (form != null && form == custom) return PopupKind.Custom;
            if (form != null && form == help) return PopupKind.Help;
            if (form != null && form == other) return PopupKind.Other;
            return PopupKind.None;
        }

        FloatForm ActivePopup()
        {
            if (PopupOpen(custom)) return custom;
            if (PopupOpen(help)) return help;
            if (PopupOpen(other)) return other;
            return null;
        }

        RectangleF ButtonRectFor(PopupKind kind)
        {
            if (kind == PopupKind.Help) return ButtonRect(0);
            if (kind == PopupKind.Other) return ButtonRect(1);
            return ButtonRect(2);
        }

        void SetPopup(PopupKind kind, FloatForm form)
        {
            if (kind == PopupKind.Custom) custom = form as CustomForm;
            else if (kind == PopupKind.Help) help = form as HelpForm;
            else if (kind == PopupKind.Other) other = form as OtherForm;
        }

        FloatForm MakePopup(PopupKind kind)
        {
            if (kind == PopupKind.Help) return new HelpForm(this);
            if (kind == PopupKind.Other) return new OtherForm(this);
            return new CustomForm(this, logos);
        }

        void OpenPopup(PopupKind kind)
        {
            FloatForm open = ActivePopup();
            if (open != null && KindOf(open) == kind) { open.Activate(); return; }

            // 同一种窗正在缩回去时，不必等它演完：直接收掉再开新的
            FloatForm stale = PopupForm(kind) as FloatForm;
            if (stale != null && !stale.IsDisposed && stale.Retracting) stale.CloseNow();

            FloatForm made = MakePopup(kind);
            SetPopup(kind, made);
            Rectangle target = PlacePopup(made, ButtonRectFor(kind));
            PopupKind captured = kind;
            made.FormClosed += delegate
            {
                if (PopupForm(captured) == made) SetPopup(captured, null);
                // 光标还停在弹窗那一侧，离设置面板很远；记一笔，让 UpdateWindowAlpha
                // 先别把窗口收成球，留出走回来的时间（否则点完关闭下一秒就缩成球了）。
                if (!closing) popupClosedAt = UiClock.NowMs;
            };

            if (open != null && !open.IsDisposed)
            {
                // 新窗先扮成旧窗，再直接改长宽；旧窗不播收回动画。
                // 关键：新窗先强制画完一帧再关旧窗，否则切换瞬间会露出黑底。
                made.PrepareMorph(open.Bounds);
                made.Show(this);
                made.Update();
                open.CloseNow();
                made.MorphTo(target, 240);
            }
            else
            {
                made.Show(this);
                made.Update();
            }

            popupOpenedAt = UiClock.NowMs;
            popupClosedAt = -1;
            autoPopup = null;
            autoSawInside = false;
            autoAwayAt = -1;
        }

        // 保留旧的入口名，渲染探针还在反射调用它们
        void ShowCustom() { OpenPopup(PopupKind.Custom); }
        void ShowHelp() { OpenPopup(PopupKind.Help); }
        void ShowOther() { OpenPopup(PopupKind.Other); }

        // 鼠标停在按钮上打开弹窗后，窗体不再收到 MouseMove，hot 会一直亮着
        // 打开弹窗 / 窗体失活时主动熄掉，白色高亮就不会跟着弹窗一起出现
        void ClearHot()
        {
            hot = Zone.None;
            hotA = 0f;
            sensHot = capHot = 0f;
            sensTwist = capTwist = 0f;
            sensBump = capBump = 0f;
            Invalidate();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            // 弹窗激活时不要熄掉设置面板的高亮，否则鼠标移回去前会闪一下
            // 真正切到别的程序（ActiveForm == null）才清
            if (ActiveForm == null) ClearHot();
            base.OnDeactivate(e);
        }

        // 弹窗该在哪儿：右侧放得下就贴右，否则贴左；左右都放不下时保持当前边。
        // 一旦选好边，只有设置面板真的贴住对应屏幕边、这一侧再也放不下时才换边；
        // 面板在屏幕中间来回拖动时不再“自己跑回去”。
        // 竖直方向同理：VMode 记住这次是贴面板顶、贴面板底还是按按钮居中，
        // 只有面板碰到工作区上/下缘时才改一次，之后一直保持。
        void PopupTarget(FloatForm form, RectangleF anchor, Rectangle area,
                         out int side, out Point target, out bool edge)
        {
            if (form.Height > area.Height) form.Height = area.Height;

            // 弹窗和面板之间留一条真实的缝（5dip），不再压在一起：压住只能盖住直边，
            // 两个圆角之间的月牙照样露出桌面。缝底下垫着一块 SeamForm（见 ControlForm.SyncSeam），
            // 它把两块板之间的空地填成一条深色凹槽，所以四角保持圆角也不会漏底。
            int gap = UiScale.Px(5);
            int w = form.Width;
            bool rightFits = Right + gap + w <= area.Right;
            bool leftFits = Left - w - gap >= area.Left;
            if (form.Side == 0)
            {
                // 第一次摆：优先右侧，其次左侧，都放不下就贴右再夹进屏幕。
                side = rightFits ? 1 : (leftFits ? -1 : 1);
            }
            else
            {
                side = form.Side;
                // 只要当前这一侧真的放不下、另一侧放得下，就换边；面板在中间
                // 来回拖动时两侧都放得下，side 保持不变，不会自己跑回右边。
                // 不额外要求“贴住屏幕边”：差十几像素时右边同样放不下，硬夹在
                // 右缘会让弹窗压在面板上，比提前换边更难看。
                if (side == 1 && !rightFits && leftFits) side = -1;
                else if (side == -1 && !leftFits && rightFits) side = 1;
            }

            int x = side == 1 ? Right + gap : Left - w - gap;
            if (x < area.Left) x = area.Left;
            if (x + w > area.Right) x = area.Right - w;
            if (x < area.Left) x = area.Left;

            // 竖直方向一律按“弹窗的真实上下界”算，不再用固定的中线/面板自身高度：
            //   贴面板顶（VMode=1）：弹窗 y=Top，要求 Top+h 没越出工作区下缘；
            //   贴面板底（VMode=2）：弹窗 y=Bottom-h，要求 Bottom-h 没越出工作区上缘。
            // 以前只判 fitsBottom=“面板底没出界”，贴顶分支从不检查自己的下沿，
            // 于是面板拖到屏幕下端时弹窗仍贴面板顶、被夹在底边，永远不翻转。
            // 换边加 6dip 迟滞：越界不超过一点点不折腾，越界且另一侧放得下才切。
            int h = form.Height;
            int slack = UiScale.Px(6);
            int overBottom = Top + h - area.Bottom;      // >0：贴顶会越出下缘
            int overTop = area.Top - (Bottom - h);       // >0：贴底会越出上缘
            if (form.VMode == 0)
                form.VMode = overBottom > 0 ? 2 : 1;
            else if (form.VMode == 1 && overBottom > slack && overTop <= 0) form.VMode = 2;
            else if (form.VMode == 2 && overTop > slack && overBottom <= 0) form.VMode = 1;

            int y;
            if (form.VMode == 2) y = Bottom - h;
            else y = Top;
            edge = form.VMode == 2;
            if (y < area.Top) { y = area.Top; edge = false; }
            if (y + h > area.Bottom) { y = area.Bottom - h; edge = true; }
            target = new Point(x, y);
        }

        // 摆好最终位置，并把“从按钮里长出来”的起点/终点一起交给弹窗。
        // 返回值为最终屏幕矩形（窗口在生长动画期间只是 Location 在变，尺寸不变）。
        Rectangle PlacePopup(FloatForm form, RectangleF anchor)
        {
            Rectangle area = Screen.FromControl(this).WorkingArea;
            // 初始竖直摆法不再在这里单独猜一套：交给 PopupTarget 用真实上下界判
            // （默认贴面板顶，真放不下才贴底），免得首帧和之后每帧各算一套、一开就抖一下。
            form.VMode = 0;

            int side;
            Point target;
            bool edge;
            PopupTarget(form, anchor, area, out side, out target, out edge);
            form.Side = side;
            form.EdgeY = target.Y;
            form.EdgeMode = form.VMode;   // 首帧不要触发翻转缓动
            form.EdgeAt = -1;
            Rectangle end = new Rectangle(target, form.Size);
            // 起点是按钮在屏幕上的真实矩形；终点是弹窗最终矩形。
            Rectangle btn = RectangleToScreen(Rectangle.Round(anchor));
            form.SetGrowStart(btn, end);
            return end;
        }

        // 每帧追目标：左右瞬间跟住；竖直平时也瞬间跟住，只有撞到工作区
        // 上下缘、需要和面板边对齐时才用非线性缓动补过去。
        void TrackPopups(double dt)
        {
            FloatForm form = ActivePopup();
            if (form == null || form.IsDisposed || form.Morphing) return;

            Rectangle area = Screen.FromControl(this).WorkingArea;
            RectangleF anchor = ButtonRectFor(KindOf(form));
            int side;
            Point target;
            bool edge;
            PopupTarget(form, anchor, area, out side, out target, out edge);
            Rectangle btnScr = RectangleToScreen(Rectangle.Round(anchor));

            // 换边：先沿“旧按钮 ← 弹窗”的原路收回去，收干净后再瞬移到新按钮上
            // 从另一边长出去。收起期间不能改起点，否则弹窗会横跨屏幕滑过去。
            if (form.Flipping)
            {
                form.SetFlipTarget(target, side, btnScr);
                return;
            }
            // 正在展开/收起时不抢窗口位置：位置由 Reveal 的插值决定，
            // 否则每帧被拽回最终位置，看起来就不是“从按钮里长出来”了。
            // 但终点要跟着面板实时更新——面板在展开途中被拖走时，弹窗得跟着滑过去，
            // 而不是等长到 100% 才追上（起点也跟着按钮走，两边一起平移）。
            if (form.Reveal < 0.999f)
            {
                form.SetGrowAnchor(btnScr);
                form.SetGrowTarget(new Rectangle(target.X, target.Y, form.Width, form.Height));
                return;
            }
            if (side != form.Side)
            {
                Trace.Log("popup side " + form.Side + " -> " + side + " target=" + target.X + "," + target.Y);
                form.SetGrowAnchor(btnScr);
                form.BeginFlip(side, target, btnScr);
                return;
            }

            // 竖直方向平时实时跟住，只有"贴顶 ←→ 贴底"翻转时才补一段非线性缓动：
            // 面板拖到屏幕上下缘，弹窗要滑到另一端，不能原地瞬移过去。
            if (form.EdgeMode != form.VMode)
            {
                if (form.EdgeMode >= 0 && form.EdgeY >= 0f && Math.Abs(form.EdgeY - target.Y) > 1f)
                {
                    form.EdgeFrom = form.EdgeY;
                    form.EdgeAt = UiClock.NowMs;
                    Trace.Log("popup vmode " + form.EdgeMode + "->" + form.VMode +
                        " slide " + form.EdgeFrom.ToString("0") + "->" + target.Y);
                }
                form.EdgeMode = form.VMode;
            }
            int y = target.Y;
            if (form.EdgeAt >= 0)
            {
                float k = Ease.OutCubic(Ease.Clamp01(
                    (float)(UiClock.NowMs - form.EdgeAt) / FloatForm.EdgeMs));
                y = (int)Math.Round(Ease.Lerp(form.EdgeFrom, target.Y, k));
                if (k >= 0.999f) form.EdgeAt = -1;
            }
            form.EdgeY = y;

            // 展开完成后，起点/终点每帧跟着按钮和面板走：下次收起、换边
            // 都从按钮当前的位置原路缩回去。
            form.SetGrowAnchor(btnScr);
            form.SetGrowTarget(new Rectangle(target.X, y, form.Width, form.Height));
            if (form.Left != target.X || form.Top != y) form.Location = new Point(target.X, y);
        }

        void UpdatePopupAutoClose(long now)
        {
            if (moving || dragged || Control.MouseButtons != MouseButtons.None)
            {
                autoAwayAt = -1;
                return;
            }

            // 只对使用说明 / 其他设置生效；自定义滑块保持常开
            FloatForm form = PopupOpen(help) ? (FloatForm)help :
                PopupOpen(other) ? (FloatForm)other : null;
            if (form == null)
            {
                autoPopup = null;
                autoSawInside = false;
                autoAwayAt = -1;
                return;
            }

            if (form != autoPopup)
            {
                autoPopup = form;
                autoSawInside = false;
                autoAwayAt = -1;
                return;
            }
            // 换边/展开途中弹窗会从按钮附近扫过鼠标，这时不能把“扫过”
            // 当成用户进过弹窗，否则落地后 250ms 就被误关。
            if (form.Flipping || form.Reveal < 0.999f)
            {
                autoAwayAt = -1;
                autoSawInside = false;
                return;
            }
            if (now - popupOpenedAt < 600) return;   // 刚打开时鼠标多半还在按钮上

            if (form.Bounds.Contains(Cursor.Position))
            {
                autoSawInside = true;
                autoAwayAt = -1;
                return;
            }
            if (!autoSawInside) return;
            if (autoAwayAt < 0) autoAwayAt = now;
            else if (now - autoAwayAt >= 250)
            {
                autoAwayAt = -1;
                autoSawInside = false;
                form.Close();
            }
        }

        void ClosePopups()
        {
            autoPopup = null;
            autoSawInside = false;
            autoAwayAt = -1;
            ClosePopup(custom);
            ClosePopup(help);
            ClosePopup(other);
        }

        internal void OnLogosChanged() { UpdateLogo(true); Invalidate(); }

        internal void ApplyPrefs()
        {
            ReengageFilter();
            KeepAbove();
            Invalidate();
        }

        internal void ResetPosition()
        {
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            Point location = new Point(
                area.Left + area.Width / 2 - Width / 2,
                area.Top + (int)Math.Round(area.Height * 0.75) - Height / 2);
            Location = ClampToArea(location);
            if (mode == Mode.Capsule)
            {
                capsuleRect = Bounds;
                panelRect = PanelRectFor(capsuleRect);
            }
            else
            {
                capsuleRect = new Rectangle(Location.X, Bounds.Bottom - CapsuleHeight,
                    CapsuleWidth, CapsuleHeight);
                panelRect = Bounds;
            }
            Prefs.Where = AnchorPoint();
            ScheduleSave();
            ResetWindowAlpha();
        }
    }
}
