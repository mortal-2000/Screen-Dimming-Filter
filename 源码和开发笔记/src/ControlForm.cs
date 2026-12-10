// 主窗口：胶囊 ⇄ 球 ⇄ 面板 三态状态机、动画推进、输入路由与绘制。
// 弹窗相关代码在 ControlForm.Popups.cs。

using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

namespace ScreenDimmer
{
    // 胶囊窗口：自己的渐隐 / 收球、滤镜浓度淡出、置顶与位置记忆
    // 形态只有一套窗口在变：胶囊（调节不透明度）、设置面板（向下长出四行设置）、
    // 以及两者收边时化成的悬浮球——始终是同一个 ControlForm，不另开窗口。
    sealed partial class ControlForm : Form
    {
        const int TickMs = 22;
        const int LeavePx = 10;           // 离开窗口 10px 就开始计时
        const int AwayGraceMs = 100;      // 光标离开连续这么久就直接收成球，不再渐隐（用户要 0.1s）
        const int PopupGraceMs = 1200;    // 额外窗口关掉后留给光标走回设置面板的时间
        const int FilterYieldMs = 400;
        const int ExitFadeMs = 300;
        // 定期把自己抬成 TOPMOST 只是兜底：以前每 60 tick（约 2.5s）就重排一次 z 序，
        // 每次都让 DWM 重新合成一遍所有顶层窗口，在部分显卡上就是“隔一会儿闪一下”。
        // 真正改变层级的地方（展开/收起/弹窗/球）都各自显式调 KeepAbove，
        // 再加上切窗口（WM_ACTIVATE/WM_SHOWWINDOW）那一下的 KeepAbove，兜底 25s 足够。
        const int TopmostTicks = 600;
        const int SaveDebounceMs = 400;
        const int LogoThrottleMs = 90;
        const int OpenMs = 460;
        const int CloseMs = 380;
        const int WheelNearPx = 10;       // 光标离窗 10px 内滚轮都能调
        // 设置里光标离滑条多近算“靠近”：齿轮第一档放大、滑条增厚、滚轮也能调，
        // 三个判断共用这一个数（齿轮表里写的 5px）。
        const int SliderNearPx = 5;
        const float MinSens = 0.5f, MaxSens = 2f; // 滚轮灵敏度范围（×基础步长）
        const int BallMs = 440; // 条缩成悬浮球的时长
        // 归边提前量：完全收缩前的最后 0.1 秒就开始归边（用户要求两段在这里重叠）
        const int BallDockLeadMs = 100;
        const int BallDockSlideMs = 280; // 归边滑行的最短时长（Ease.Smooth，两头慢中间快）
        const int BallDockSlideMaxMs = 560; // 球离边很远（最多一整屏）时也别滑太久
        const int BallNearPx = 130;       // 胶囊中心离屏幕左右边多近才收成球
        const int ReopenMs = 520; // 球长回窗口的时长（要够稳，和收起同一节奏）
        // 贴边展开时“自适应左移”那一段的基础时长：用户嫌它慢半拍（球都长开一半了窗口才滑到位），
        // 这里直接按基础速度改 —— 比 ReopenMs 快 50%，不是在外面乘个系数。
        // 它自带一条时间轴（growSlideAnim），和球的形变解耦，所以改这个数只影响滑动那一段。
        const int GrowSlideMs = ReopenMs * 2 / 3;   // 520 → 347，正好快 1.5 倍
        // 松开悬浮球展开时，整块窗口往左让出来的量：球贴着左边那半圆，窗口稍微偏左一点看着更稳。
        const float GrowShiftDip = 5f;
        // 胶囊宽度再收 33px（275 -> 242）：窗口右圆头的圆心要跟滑条右圆头的圆心落在同一点。
        const float CapsuleDip = 193.6f, HeightDip = 34f;
        // 胶囊里的横向布局全部按 dip 直接给（注释是 125% 下的像素）：
        //   数字块 -2..52（整体左移 7px、再上移 3px），滑条槽从 57 起。
        const float LabelLeftDip = -1.6f;     // -2px
        const float LabelRightDip = 41.6f;    // 52px
        const float LabelDownDip = 0.8f;      // +1px（上一版上移 3px 之后又整体下移 2px）
        const float TrackLeftDip = 45.6f;     // 57px
        // 拖动区 / 浓度区的分界竖线：滑条**左端再往左** 1.5 个“滑块靠近后的半径”
        // （125% 下 10 × 1.5 = 15px，线落在 57 - 15 = 42px）。
        // 线左边按住是搬窗，右边按住是调浓度。
        const float SplitGrowK = 1.5f;
        // 面板自己一套尺寸，不再跟胶囊联动。
        // 本轮面板收窄 20px（330→310），高度不能跟着宽度一起缩：高度仍按旧宽 264dip 算，
        // 再把上端向上扩 6px（底部仍钉在胶囊底边），所以 264 只留给高度公式用。
        const float PanelRefWidDip = 264f;  // 330px：只用来算面板高度
        const float PanelWidDip = 248f;     // 310px
        const float PanelAspect = 1.02f;  // 面板再往上长一点，给立体滑条留出呼吸空
        // 窗口顶部累计向下 30px 25% 缩放下是 24dip），让顶边和各段间距更均匀
        // 顶边再下 5dip：底部仍钉在胶囊底边，面板整体矮一点
        const float PanelTrim = 4f;
        // 窗口上端再向下缩 16dip（125% 缩放下正好 20px），底边仍钉在胶囊底边。
        const float BasePanelHeightDip = PanelRefWidDip * PanelAspect - 24f - PanelTrim - 16f;
        // 本轮上端向上扩 6px：窗口变高 6px，底边仍钉在胶囊上，上边界整体上移 6px。
        static float PanelHeightDip { get { return BasePanelHeightDip; } }
        // 鼠标靠近滑条时 logo 放大到 1.25 倍（齿轮表 125% 那张：8 → 10px，正好 ×1.25）
        const float ThumbGrow = 1.25f;
        // 自定义滑块图比默认滑块再大一圈：图已裁掉四周透明留白，1.22 倍看起来正好。
        const float ArtGrow = 1.22f;
        const float PanelCorner = 26f;    // 面板四角倒角，左下齿轮和这个圆弧同心
        const float GearDrop = 3f;        // 齿轮和“设置”一起比倒角圆心再往下挪一
        const float GearNearDeg = 180f;   // 靠近任一齿轮：顺时针转 180°
        const float GearHotDeg = 120f;    // 再靠近滑块本体：额外再转 120°
        const float GearSpinDeg = 180f;   // 左下齿轮靠近时转 180°（和另外三颗走同一套）
        const float GearSpinMs = 1000f;
        // 左下装饰齿轮“贴近”时的加性放大：+1.6dip（125% 下 +2px），静息 16 -> 18px。
        // 它只有两档（没有“靠近滑条”那一档），所以增量比滑条行内齿轮的 1.2dip 大一点。
        // 注意用浮点 Factor：UiScale.Px(1.6) 在 125% 下会取整成 2px，看着对，
        // 但 100% 下会取整成 2px（应为 1.6px），齿轮会比设计值大一圈。
        const float GearHotGrowDip = 1.6f;
        // 设置面板两条滑条的“跟值自转”：拖动/滚轮改值时齿轮跟着数值转。
        // 角度区间 0° -> +540°，共 540°（一圈半）；只跟数值不跟方向，往回拖就原路转回去。
        const float DragSpinFrom = 0f;
        const float DragSpinSpan = 540f;
        // 胶囊滑块的转角：两端各留 1/8 死区，中间 3/4 行程固定逆时针扫 180°。
        // GDI 角度“数值增大 = 顺时针”，要逆时针走就得让数值往下掉：
        //   左八分点（ratio <= 1/8）固定 150°：开口朝左下 30°（8 点钟方向）
        //   右八分点（ratio >= 7/8）固定 -30°：开口朝右上 30°（2 点钟方向）
        const float SpinDeadFrac = 1f / 8f;   // 两端死区各占满行程的比例
        const float SpinStartDeg = 150f;      // 左八分点的转角（度，GDI 顺时针为正）
        const float SpinSweepDeg = 180f;      // 左八分点 -> 右八分点共扫 180°
        // 三个按钮：左上打开使用说明，右上打开其他设置，下面整条打开自定义滑块
        static readonly string[] ButtonText = { "使用说明", "其他设置", "自定义滑块" };
        const float TextTall = 1.18f;     // 基础标签的纵向拉伸比

        internal enum Zone
        {
            None, Track, Body, Sens, Max, Bar, BtnHelp, BtnOther, BtnCustom
        }

        internal enum Mode { Capsule, Growing, Panel, Shrinking, Balling, PanelBall }

        internal enum PopupKind { None, Help, Other, Custom }

        sealed class CapsuleUi
        {
            internal RectangleF Track, Label;
            // 滑块圆心能走到的范围：比 Track 长（Track 只管画和“靠近放大”的判定）
            internal RectangleF Travel;
            internal PointF Thumb;
            internal float ThumbRadius, ThumbInset, Ratio, Spin;
        }

        sealed class PanelUi
        {
            internal RectangleF Label1, Value1, Label2, Value2, Track1, Track2;
            internal RectangleF BtnHelp, BtnOther, BtnCustom, Title, Rule;
            internal PointF Gear;
            internal float GearRadius, ThumbR;
            internal SliderKit Kit1, Kit2;
        }

        // 三个按钮的实时形状：方块和文字各有一份偏移，互动的挤占全靠它算
        sealed class BtnShape
        {
            internal float X, Y, W, H;

            internal static BtnShape From(RectangleF r)
            {
                BtnShape s = new BtnShape();
                s.X = r.X; s.Y = r.Y; s.W = r.Width; s.H = r.Height;
                return s;
            }

            internal RectangleF Box { get { return new RectangleF(X, Y, W, H); } }
        }

        readonly OverlayForm overlay;
        readonly ScreenFlash flash;
        readonly LogoSet logos = new LogoSet();

        // 动画泵：WM_TIMER 在这台机器上被系统合并成 ~25ms 一帧（只有 40fps
        // 展开/收起看着一顿一顿），所以改用后台线 Sleep + PostMessage 驱动
        // 空闲时降 55ms（约 18fps），有动画时 15ms（约 60fps）
        const int WM_TICK = 0x8001;
        const int GapFast = 12; // 动画 ≥60fps（Sleep 精度靠 HiRes 提到 1ms）
        const int GapIdle = 42; // 静止 ≈24fps
        Thread pump;
        volatile bool pumpStop;
        volatile int tickGap = GapIdle;
        int tickPending;
        bool dirtyLast;

        Mode mode;
        Rectangle capsuleRect;
        Rectangle panelRect;
        // 从悬浮球展开时整窗往左让出来的像素（没让就是 0）和让位那一下摆的 x。
        // 窗口一旦被用户拖走，这两个都不再算数；AnchorPoint 存盘时只在这种“还停在
        // 让位后那一格”的情况下把量加回去，否则每展开一次再退出，记住的 x 就往左爬 5dip。
        int growShift;
        int growSpotX = int.MinValue;
        Region windowRegion;
        readonly Anim open = Anim.At(0f);

        int ticks;
        int artStamp = -1;
        long lastTick = -1;
        long lastTrim;
        bool engaged;
        double windowAlpha = 1.0;
        long awayAt = -1;         // 光标开始离开的时刻（连续离开 AwayGraceMs 后收球）
        long ballCoolUntil = -1;  // 刚从球展开：这段时间内不许再收球（否则球↔条会来回抖）
        long popupClosedAt = -1;  // 额外窗口刚关：光标还停在弹窗那一侧，先别急着收球
        bool strictLeave;         // 从球展开的窗：光标一离开就收，不吃宽限也不吃冷却
        int opacityLog;           // 只记前 300 次透明度变化，别把日志写爆

        double filterAlpha = 1.0;
        double filterTarget = 1.0;
        double filterSpeed;
        bool filterYielded;
        bool closing;
        // 滚轮只推“焦点”，真正显示/生效的值按固定速度追焦点，避免一格一格跳
        float opacityFocus, opacityShow;
        float flashFocus, flashShow; // 第 1 条：自适应屏闪强度 0~100
        float wheelSensFocus, wheelSensShow; // 第 2 条：滚轮灵敏度 0.5~2.0

        double overlayAlpha;
        static readonly bool Diagnostics =
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SCREEN_DIMMER_TRACE"));
        // 渲染探针：不起采样线 / 全局钩子 / 定时器，只把界面画到 bitmap 上
        static readonly bool Probe =
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SCREEN_DIMMER_PROBE"));
        // 自动化交互测试：合成鼠标消息挪不动真实光标，那就别让“鼠标离开”把窗口收起来
        static readonly bool NoHide =
            Environment.GetEnvironmentVariable("SCREEN_DIMMER_NOHIDE") == "1";
        // 屏闪曲线诊断：SCREEN_DIMMER_FLASHLOG=1 时按 9Hz 记下自适应追加浓度的真实曲线，
        // 用来判断“切换窗口闪很多次”到底是追加层在冲，还是别的层。
        static readonly bool FlashLog =
            Environment.GetEnvironmentVariable("SCREEN_DIMMER_FLASHLOG") == "1";
        int flashLogTicks;
        int diagTicks;
        // 帧耗时采样（只 SCREEN_DIMMER_TRACE 下工作，用来定位展开卡顿）
        long paintSumTicks, paintMaxTicks, tickSumTicks, tickMaxTicks;
        int paintCount, tickCount;
        double dtSum, dtMax;
        long statsAt;
        // 分段计时：0 清底 1 底板 2 胶囊 3 面板整体 4 文案 5 滑条 6 齿轮 7 按钮 8 左下装饰
        readonly long[] segTicks = new long[9];
        readonly int[] segCount = new int[9];
        // 外部重绘探针：不是自己 Invalidate 出来的 WM_PAINT（切窗口、被别的窗口盖住
        // 再露出来、DWM 重排）记一笔，用来抓“切窗口时窗口闪”到底是不是在重画。
        // 空闲时本窗口一秒才几帧，所以这里冒出来的每一行都是外部原因。
        long lastSelfPaint = -100000;

        long Seg(int slot, long since)
        {
            long now = Stopwatch.GetTimestamp();
            if (Diagnostics && since != 0)
            {
                segTicks[slot] += now - since;
                segCount[slot]++;
            }
            return Diagnostics ? now : 0;
        }

        string SegLine(double f)
        {
            string s = "";
            for (int i = 0; i < segCount.Length; i++)
            {
                if (segCount[i] == 0) continue;
                if (s.Length > 0) s += " ";
                s += i + "=" + (segTicks[i] * f / segCount[i]).ToString("0.00");
            }
            return s;
        }

        // 一次按 = 一次手势：按下时的区域决定“松开算点击还是拖动”
        // 左右键完全等价，不再分“左键拖 / 右键点击”
        bool moving, dragged;
        bool pressing, pressMoved;
        Point moveFrom, locFrom, pressFrom;
        Zone pressZone;
        // 按下的时刻：兜底的“左键其实已经抬了”要等按住够久才认，别吃掉手快的单击
        long pressAt;
        // 拖着胶囊走的时候先化成球：dragBall 期间窗口只是球的载具，球心钉在 dragHome
        // （客户区坐标）上；松手后原路长回胶囊，胶囊中心落在光标处
        bool dragBall;
        PointF dragHome;
        // 按住左下角齿轮拖：整块设置面板缩成球搬走，松手再长回面板
        bool gearDrag;
        // 展开途中按在左下角：这次按下不走“点击”，拖起来就把窗口拉回滑块
        bool grabCorner;
        Zone hot;
        float hotA;

        readonly Anim thumbScale = Anim.At(1f);
        readonly Anim thumbDetail = Anim.At(0f);
        float thumbMorph;
        float thumbNear;
        float adjustPulse;   // 刚调过浓度（拖动或滚轮）的保持计时：这段时间内目标是“调整态”
        float adjustLevel;   // 调整态的实际强度 0..1：只由 Ease.Follow 平滑跟随，永不瞬变
        // 滚轮那一路单独的强度：滚轮调节时光圈只亮一半、中间的圆收 10%，
        // 和“按住滑条拖”整圈亮起的样子区分开（滚轮是隔着桌面调的，不该抢成主体）。
        float wheelPulse;
        float wheelLevel;
        // 太阳外圈齿的角度拆成两段：ringBase 跟着滑块值走，ringLift 只在靠近时抬 180°
        // 这样靠近 +180°、离开 -180°、拖动时又和本体同步，三种动作互不打架
        float ringBase, ringLift;
        // 调整态光圈的颜色：默认暖色，放了自定义图就取当前帧的主色调。
        // 走到哪一帧、光圈就是哪一帧的颜色；换帧时按 90ms 追过去，不会一格一格地跳。
        Color ringTint = Skin.Warm;
        float sensBump, capBump;
        // 三颗设置页齿轮（两条滑条上的 + 左下装饰）参数完全统一：
        // 靠近用 Anim 的 OutCubic 转 180°（GearSpinMs）；离开时原路转回来。
        readonly Anim sensTurn = Anim.At(0f), capTurn = Anim.At(0f);
        // 滚轮到顶后齿轮还能多转一点，停手后按同一角度反向转回去；
        // 记录最后一次滚轮时刻用来判断“停手”
        float sensOverspin, capOverspin;
        long sensWheelAt = -1, capWheelAt = -1;
        // 滑条拖到端点后继续拖的额外空转：角度只跟“越过端点多远”有关，
        // 离开端点/松手就回正，和滚轮那套 260ms 判断互不干扰
        float sensDragSpin, capDragSpin;
        float sensDragAngle, capDragAngle;
        int pressFlash0;                     // 按下时的滤镜浓度，拖动按 0.6%/px 相对累加
        float pressSens0;                    // 按下时的滚轮灵敏度
        const float OverspinStep = 5.9f;
        const int OverspinIdleMs = 260;
        readonly Anim gearSpin = Anim.At(0f);
        // 滚轮搓齿轮：decoBase 是累计基准角（取模 360），decoWheel 是还没并进去的当下偏移
        float decoBase, decoWheel;
        bool gearIn;

        // 三个按钮的互动挤占：目标形状由鼠标所在的固定检测区域决定，数值逐帧追过去
        // 文字不再单独偏移，一律画在按钮正中——按钮怎么变，文字就跟着怎么挪
        bool btnReady;
        readonly float[] btnL = new float[3], btnT = new float[3], btnW = new float[3],
            btnH = new float[3];
        // 按下的“点按感”：每颗按钮一个欠阻尼弹簧，按下缩到 0.90，松手弹回并冲过 1 一点。
        // 只作用在绘制上，ButtonRect/命中区域一动不动，手指不会觉得按钮跑了。
        readonly float[] btnPress = new float[] { 1f, 1f, 1f };
        readonly float[] btnVel = new float[3];

        // 齿轮被靠近时的额外自转和放大：四个齿轮基础大小统一，靠近都放大 20%
        // pivotHot 只给左下装饰齿轮：靠近时变亮、并和另外三个齿轮一样放大 20%（见 GearAt）
        float sensHot, capHot, pivotHot;
        float sensTwist, capTwist;   // 每帧由 sensTurn/capTurn + hot 现算，不单独跟随
        // 拖动/滚轮改值时齿轮的自转（只跟数值、不跟方向），见 DrawPanel 里的用法
        float sensSpin, capSpin;

        long saveDue = -1;

        IntPtr logoHandle;
        Icon logoIcon;
        float logoMorph = -1f, logoSpin;
        int logoVersion = -1;
        long logoAt;

        CustomForm custom;
        HelpForm help;
        OtherForm other;

        // 弹窗切换 / 离开自动收起
        long popupOpenedAt;
        FloatForm autoPopup;
        bool autoSawInside;
        long autoAwayAt = -1;

        // 悬浮球：胶囊/设置窗缩成球的交接动画 + 球的窗口本身
        readonly Anim ballMorph = Anim.At(0f);
        readonly Anim enterFade = Anim.At(1f); // 从球展开时，窗口透明度从球的静息值升到 1
        BallForm ball;
        bool dismissWanted; // 面板还没收完时按了退出，收完接着收窗口
        bool expanding; // 正在从球里长回胶囊
        bool expandPanel; // 长完是否直接打开设置面板（托盘/菜单叫回）
        bool panelBall;       // 正在把设置面板缩成球
        bool panelExpand;     // 面板缩成的球又长回面板（齿轮拖着走完松手后）
        bool ballGear;        // 这次的球画齿轮（设置面板缩的球），吸附后再渐变成滤镜 logo
        float ballGearAngle;  // 面板那颗齿轮的静息角度：缩球时从这里再转一整圈
        PointF ballOrigin;    // 这次的球从哪儿缩出来的（客户区坐标）：贴边收是胶囊中心，齿轮拖是按下点
        // 收球时“缩成球、再归边”：归位比收缩收尾提前 BallDockLeadMs 起步，
        // 所以最后 0.1 秒两段是叠在一起走的（用户要求）——球一边收圆一边往屏幕边滑，
        // 形变走完时它已经滑出去一截，之后归位自己滑完（Ease.Smooth，从静止起步）。
        bool dockOnCollapse;
        Point dockFrom, dockTo;
        PointF dockHome;      // 收缩期间球在客户区里的固定圆心（窗口动、球不动的那个锚）
        long dockSlideAt = -1; // 归边滑行的起点时刻（<0 = 还没开始）
        float dockSlideMs = BallDockSlideMs; // 这一趟滑多久：按距离算，远的别一闪而过
        bool dockDone;         // 归边这一趟滑完了：可以交接给 BallForm
        Image panelShot;      // 缩球时用的面板快照：整块面板跟着缩小淡出
        PointF enterHome;     // 展开时球的圆心（窗口客户区坐标）
        bool enterCustomHome;
        // 拖球松手后的那次展开：球永远是最左边那颗半圆的圆心，胶囊只向右拉出来，
        // 不跟着“靠屏幕右半边就镜像”的规则左右横跳（见 HomePoint）。
        bool growFromLeft;
        bool growSlide;       // 这次展开要把窗口从球的位置滑到"放得下面板"的位置
        Anim growSlideAnim = Anim.At(1f);   // 滑动自己的时间轴（GrowSlideMs），和球的形变解耦
        Point growSlideFrom, growSlideTo;
        Rectangle growFit;    // 滑到位的胶囊矩形：播完直接落地
        bool slideOn;         // 面板长/缩的同时要挪窗口（贴着板边开不出整块面板时）
        Point slideFrom, slideTo; // 窗口左上角滑行的起止点
        bool slidePinBall;    // 球源那条路：窗口挪了，球要钉在松手的地方
        bool enterEdge; // 这次展开是从贴着屏幕边的球开始的：条要从那条边里"滑"出来
        bool startAtCursor; // 冷启动：从鼠标当前位置的球长出来（用户第 8 条）
        // 展开/收起时“胶囊里的滑块一路滑到左下角、长成齿轮”这条动画的起点。
        // 存成胶囊局部坐标（跟 Capsule() 同一套），两端才能在同一个客户区里直接插值。
        float gearFromX, gearFromY, gearFromR;
        PopupKind pendingPopup = PopupKind.None;
        long pendingPopupAt = -1;

        internal ControlForm(OverlayForm overlayForm, int initialOpacity, bool openNow)
        {
            overlay = overlayForm;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = true;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            Text = "屏幕变暗滤镜";
            BackColor = Skin.BodyBottom;
            DoubleBuffered = true;
            // 图标也纯代码画：和胶囊里那颗月亮同一套画笔，省掉一份重复的画法
            Skin.Logo.Install(this, 1f, 1f, 0f, 0f, 0f, 1f, null, ref logoHandle, ref logoIcon);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Opaque, true);

            Prefs.Opacity = Math.Max(0, Math.Min(Prefs.Cap, initialOpacity));
            ClientSize = new Size(CapsuleWidth, CapsuleHeight);
            Trace.Log("client=" + ClientSize.Width + "x" + ClientSize.Height +
                      " scale=" + UiScale.Factor.ToString("0.00"));

            filterAlpha = Prefs.Opacity / 100.0;
            filterTarget = filterAlpha;
            opacityFocus = opacityShow = Prefs.Opacity;
            flashFocus = flashShow = Prefs.Flash;
            wheelSensFocus = wheelSensShow = Prefs.Sens;
            flash = new ScreenFlash();
            logos.Reload();
            logos.Changed += delegate { UpdateLogo(true); Redraw(); };

            // 冷启动（双击 exe）不摆默认位置：先按鼠标当前位置摆一颗球，OnShown 里再长成条
            startAtCursor = !Probe && !openNow;
            PlaceInitialWindow();
            capsuleRect = Bounds;
            panelRect = PanelRectFor(capsuleRect);

            // 采样不再挖掉自家窗口：用户要的“只采样额外图层之下的部分”需要图层级抓屏，
            // BitBlt 做不到；退而求其次，自家窗口本身并不亮，跟着一起采也不会多压多少，
            // 好过洞边上一圈明显的亮/暗边。屏闪图层自己的压暗量在 Shade 里反解掉。
            flash.Exclude = Rectangle.Empty;
            if (!Probe) flash.Start();
            PushFilter();
            UpdateLogo(true);

            if (!Probe)
            {
                BrightnessKeys.Triggered += OnBrightnessKey;
                BrightnessKeys.Install();
                WheelHook.Handler = OnWheel;
                WheelHook.Install();
            }

            if (!Probe) StartPump();
            // 通知区图标等窗口出来再挂：它要跟 Explorer 打交道，万一 Explorer 正忙，
            // 这一步会卡住——放在窗口显示之后，至少人先看见胶囊，不是双击了没反应。
            // 构造时句柄还没建好，BeginInvoke 会抛异常；等 Shown 之后句柄一定在
            if (openNow) Shown += delegate { OpenPanel(); };
        }

        // 双击 exe 冷启动：在鼠标当前位置“生成一颗球”，再按松开悬浮球的那套动画
        // 把条从球里长出来。窗口此刻还没被系统画过一帧（OnShown 里 Hide 掉再 Show），
        // 所以看不到默认位置的胶囊闪一下。
        void StartAtCursor()
        {
            Point cursor = Cursor.Position;
            Hide();
            GrowFrom(cursor, 1f, false, false);
            Trace.Log("start: from cursor " + cursor);
        }

        // 悬浮球和托盘都要把遮罩压到自己下面
        internal IntPtr OverlayHandle
        {
            get { return overlay.IsHandleCreated ? overlay.Handle : IntPtr.Zero; }
        }

        int CapsuleWidth { get { return UiScale.Px(CapsuleDip); } }
        int CapsuleHeight { get { return UiScale.Px(HeightDip); } }
        // 悬浮球再放大 10%（用户要求）：球窗、收球贴边位置都按这个直径算。
        // 形变里画的那颗球仍按胶囊高，最后一帧交接时最多差 2px 半径。
        int BallD { get { return Math.Max(12, (int)Math.Round(CapsuleHeight * 1.1f)); } }
        int PanelWidth { get { return UiScale.Px(PanelWidDip); } }
        int PanelHeight { get { return UiScale.Px(PanelHeightDip); } }
        // 胶囊滑块半径 = max(5, 胶囊高 × 0.2)，最终取整到整像素：
        // 125% 下 42 × 0.2 = 8.4 -> 8，100% 下 34 × 0.2 = 6.8 -> 7（齿轮表 J 列同款算法）
        float CapsuleThumb { get { return Math.Max(5f, (float)Math.Round(CapsuleHeight * 0.2f)); } }
        float F { get { return UiScale.Factor; } }

        // 倒角跟着展开一起长：胶囊态是两端半圆（h/2），展开到 72% 时正好收到面板的
        // PanelCorner。以前是“只看身体多高”，身体一过 52px 半径就锁死在 26，前半段
        // 倒角一动不动、后半段才补一刀，看起来就是“非要完全展开后才重绘边缘”。
        float BodyRadius
        {
            get
            {
                float pill = CapsuleHeight * 0.5f;
                float corner = F * PanelCorner;
                float k = mode == Mode.Capsule ? 0f : Ease.Smooth(Ease.Clamp01(open.Value / 0.72f));
                return Math.Max(1f, Math.Min(pill + (corner - pill) * k, VisibleHeight * 0.5f));
            }
        }

        static RectangleF Dip(float x, float y, float w, float h)
        {
            float f = UiScale.Factor;
            return new RectangleF(x * f, y * f, w * f, h * f);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            StopPump();
            base.OnHandleDestroyed(e);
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
        }

        void PumpLoop()
        {
            while (!pumpStop)
            {
                int gap = tickGap;
                HiRes.Set(gap <= GapFast);
                Thread.Sleep(gap);
                if (pumpStop) break;
                // 上一帧还没被主线程消化就不要再塞：消息队列里堆满 WM_TICK 只会更卡
                if (Interlocked.Exchange(ref tickPending, 1) != 0) continue;
                try
                {
                    if (!IsHandleCreated) { tickPending = 0; continue; }
                    NativeMethods.PostMessage(Handle, WM_TICK, IntPtr.Zero, IntPtr.Zero);
                }
                catch { tickPending = 0; }
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            // 第一个心跳就在这里打：窗口已经出来了，这时候界面再停住就是真卡了
            Trace.Beat();
            Trace.SetPhase("shown");
            KeepAbove();
            bool cursorStart = startAtCursor;
            startAtCursor = false;
            if (cursorStart) StartAtCursor();   // 里面会 FitCapsule + 从球长出来
            else FitCapsule();
            if (!Probe) MemTrim.Now();
            if (!Probe) BeginInvoke(new Action(Warmup));
            Trace.SetPhase("idle");
            Trace.Log("shown " + Location.X + "," + Location.Y +
                      " filter=" + ((int)Math.Round(filterAlpha * 100)).ToString() + "%");
        }

        void KeepAbove()
        {
            if (!IsHandleCreated || !Visible) return;
            // overlay 是整屏的 TopMost 黑色遮罩，启动时先 Show、本窗口后 Show，
            // 所以它天然在所有自家窗口下面，**此后一帧都不要再去动它**。
            // 以前这里（以及 BallForm.KeepAbove）每个动画帧都把 overlay 插到
            // 自己正下方，等于在全屏分层窗口上反复做 z-order 重排；球一滑、面板
            // 一展开，界面就会在“有黑盖”和“没黑盖”之间来回跳——这就是切窗口
            // 时看到的“频繁穿插变暗”。同层窗口只需要把自己的窗口抬成 TOPMOST：
            // 由低到高依次抬关闭区、球、弹窗，最后抬自己，不动 overlay。
            RaiseTop(zone);
            RaiseTop(ball);
            RaisePopup(custom);
            RaisePopup(help);
            RaisePopup(other);
            NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE |
                NativeMethods.SWP_NOREDRAW);
        }

        static void RaiseTop(Form form)
        {
            if (form == null || form.IsDisposed || !form.IsHandleCreated || !form.Visible) return;
            NativeMethods.SetWindowPos(form.Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE |
                NativeMethods.SWP_NOREDRAW);
        }

        // 弹窗跟着回到 overlay 之上（必须在 KeepAbove 里做，否则下一次 KeepAbove 又会把它压下去）
        void RaisePopup(FloatForm form)
        {
            if (form == null || form.IsDisposed || !form.IsHandleCreated || !form.Visible) return;
            NativeMethods.SetWindowPos(form.Handle, Handle, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE |
                NativeMethods.SWP_NOREDRAW);
        }

        // 光标到窗口矩形的欧氏距离（窗内为 0，物理像素）
        double DistanceToWindow(Point p)
        {
            Rectangle r = Bounds;
            int dx = p.X < r.Left ? r.Left - p.X : (p.X > r.Right ? p.X - r.Right : 0);
            int dy = p.Y < r.Top ? r.Top - p.Y : (p.Y > r.Bottom ? p.Y - r.Bottom : 0);
            return Math.Sqrt((double)dx * dx + (double)dy * dy);
        }

        // ---- 尺寸 / 布局 ------------------------------------------------------

        CapsuleUi Capsule()
        {
            CapsuleUi u = new CapsuleUi();
            int w = CapsuleWidth, h = CapsuleHeight;
            float labelLeft = UiScale.Px(LabelLeftDip);
            float labelRight = UiScale.Px(LabelRightDip);
            float trackLeft = UiScale.Px(TrackLeftDip);
            float trackHeight = Math.Max(4f, (float)Math.Round(h * 0.15));
            float cy = h / 2f;
            // 滑条右端的圆头与窗口右端的半圆同心：槽中心线终点 = 窗口右圆头圆心 + 半个槽高。
            // 窗口右圆头半径就是 h/2，所以窗口一收窄，槽也跟着收到同心为止。
            float trackRight = Math.Max(trackLeft + UiScale.Px(40), w - h / 2f + trackHeight / 2f);

            u.Label = new RectangleF(labelLeft, UiScale.Px(LabelDownDip),
                Math.Max(1f, labelRight - labelLeft), h);
            u.Track = new RectangleF(trackLeft, cy - trackHeight / 2f,
                Math.Max(2f, trackRight - trackLeft), trackHeight);
            u.Ratio = Prefs.Cap <= 0 ? 0f : opacityShow / Prefs.Cap;
            u.ThumbRadius = CapsuleThumb;
            // 滑块的行程 = 轨道去掉两端半圆之后那条线的两个端点（就是两个圆头的圆心）。
            // 轨道是“一条线上下拉成矩形、两端各补半个圆”来的，半圆半径 = 轨道高 / 2；
            // 圆心走到端点上时球刚好压进圆头里，不会再出现“球跑到槽外面 / 槽比球长一截”的错位。
            u.ThumbInset = u.Track.Height * 0.5f;
            u.Travel = u.Track;
            float thumbSpan = Math.Max(1f, u.Travel.Width - u.ThumbInset * 2f);
            u.Thumb = new PointF(u.Travel.Left + u.ThumbInset + thumbSpan * u.Ratio, cy);
            // 转角：两端各 1/8 死区，中间 3/4 行程固定逆时针扫 180°。
            // 视觉路径 150°（开口朝左下 30°）-> 90°（正下）-> 0°（正右）-> -30°（右上 30°）。
            float turn = Ease.Clamp01((u.Ratio - SpinDeadFrac) / (1f - 2f * SpinDeadFrac));
            u.Spin = SpinStartDeg - SpinSweepDeg * turn;
            return u;
        }

        // 齿轮最终待的地方（胶囊局部坐标）。展开到底时窗口一次性就是面板大小、
        // 胶囊永远贴在窗口底边，所以这两套坐标只差 h - CapsuleHeight，可以直接换算。
        float GearHomeX { get { return PanelCorner * F; } }
        float GearHomeYInCapsule { get { return CapsuleHeight - (PanelCorner - GearDrop) * F; } }
        // 左下装饰齿轮的静息外接半径：直接沿用设置面板那根滑条的齿轮基础半径
        // （端头 9.2dip + 留白 3.6dip = 12.8dip，125% 下 16px）。
        // 以前是拿胶囊太阳滑块 ×1.2×1.62 推出来的，滑条一动它就跟着漂，两边对不上。
        float GearHomeR
        {
            get
            {
                return (SliderKit.PanelThicknessDip * 0.5f + SliderKit.GearPadDip) * UiScale.Factor;
            }
        }

        // 展开/收起之前记一次“滑块现在在哪、多大”
        void CaptureGearFrom()
        {
            CapsuleUi u = Capsule();
            gearFromX = u.Thumb.X;
            gearFromY = u.Thumb.Y;
            gearFromR = u.ThumbRadius * thumbScale.Value;
        }

        // 展开进度 v 下的“那颗球”：从胶囊里的滑块一路滑到面板左下角、长成齿轮。
        // v=0 正好是胶囊滑块、v=1 正好是面板齿轮，两端都不用额外对位。
        void GearAt(float v, float h, out float x, out float y, out float r)
        {
            // 起点/终点都在客户区坐标里算：胶囊那套是贴窗口底边画的，
            // 面板齿轮的圆心则是“左下倒角圆心再往下沉 GearDrop”，两者只差一个 CapsuleHeight。
            float fromY = h - CapsuleHeight + gearFromY;
            float toY = h - CapsuleHeight + GearHomeYInCapsule;
            // 终点半径要带上“贴近放大”：静息 → 加 1.6dip，和 DecoGearAt/命中半径用的
            // 同一个增量，否则看着没变大、热区却变大了。
            float toR = GearHomeR + GearHotGrowDip * F * pivotHot;
            x = Ease.Lerp(gearFromX, GearHomeX, v);
            y = Ease.Lerp(fromY, toY, v);
            r = Ease.Lerp(gearFromR, toR, v);
        }

        // 两条滑条的厚度、带厚、滑块半径全部由 SliderKit 按 dip 自己算：
        // 靠近滑条 ×1.15、再贴近齿轮 ×1.15 也都在组件里，这里只负责“喂 grow”。
        // 中轴钉死在 “顶 + 静息厚度/2” 上，厚度上下对称地长，圆心不平移。
        float trackGrow1, trackGrow2;

        PanelUi Panel()
        {
            PanelUi u = new PanelUi();
            // 两行滑条整体下移 8dip（125% 下 10px）；窗口上端已缩 16dip，
            // 下面三颗按钮相应上收并压到 28dip 高，避免和底部横杠打架。
            float down = 8f;
            // 本轮再把内容收紧：除“设置”和左下齿轮外全部上移 5px，
            // 三颗按钮再多上移 4px（合计 9px），两条滑条再多上移 9px（合计 14px）。
            // 窗口顶同时下缩 10px，所以局部坐标要按 屏幕位移 + 10px 换算。
            // 本轮再把内容收紧：窗口顶向上扩 6px，屏幕目标再上移 2px，
            // 所以局部坐标要按 屏幕位移 + 6px 换算（屏幕 -2px => 局部 +4px）。
            float slideUp = 24f / F;   // 屏幕 14px
            float btnUp = 19f / F;     // 屏幕 9px
            float up = 2f / F;         // 本轮：屏幕再上移 2px（弹窗之外的元素，用户指定）
            u.Label1 = Dip(14f, 23f + down - slideUp + up, 140f, 16f);
            u.Value1 = Dip(156f, 21f + down - slideUp + up, 78f, 20f);
            u.Kit1 = SliderKit.Make(F, 14f, 220f, 44f + down - slideUp + up,
                SliderKit.PanelThicknessDip, SliderKit.BandDip, trackGrow1);
            u.Track1 = u.Kit1.Track;
            u.Label2 = Dip(14f, 69f + down - slideUp + up, 140f, 16f);
            u.Value2 = Dip(156f, 67f + down - slideUp + up, 78f, 20f);
            u.Kit2 = SliderKit.Make(F, 14f, 220f, 90f + down - slideUp + up,
                SliderKit.PanelThicknessDip, SliderKit.BandDip, trackGrow2);
            u.Track2 = u.Kit2.Track;
            // 三颗按钮的横缝、竖缝统一 8dip：上面两颗各 106 宽（右端内缩 10px），
            // 下面一颗 220 宽（右端内缩 20px），文字仍由 Skin.Button 居中。
            u.BtnHelp = Dip(14f, 124.8f - btnUp + up, 106f, 28f);
            u.BtnOther = Dip(128f, 124.8f - btnUp + up, 106f, 28f);
            u.BtnCustom = Dip(14f, 158.8f - btnUp + 1f / F + up, 220f, 28f);
            // 窗口变高后底栏跟着下移：横 / 标题 / 齿轮仍按“距底边固定距离”钉住。
            // 本轮横杠上移 3px、标题/齿轮上移 4px（窗口自身长了 6px，所以局部要挪 9/10px）。
            u.Rule = Dip(14f, PanelHeightDip - 36.5f - 9f / F, 220f, 1f);
            // “设置”再往下沉 10.5px：它的墨迹中线正好穿过左边齿轮的圆心（用户要求中线对齐）。
            u.Title = Dip(48f, PanelHeightDip - 33f - 10f / F + 10.5f / F, 120f, 20f);
            // 滑块半径不再单独调：齿轮去齿直径 = 槽高，半径就是“当前厚度的一半”，
            // 和槽两端半圆的半径、亮段圆头的半径是同一个数（见 SliderKit）。
            u.ThumbR = u.Kit1.Radius;
            // 齿轮最大半 = 太阳滑块放大后的外接半径（算上八道三角光芒）——
            // 这颗是左下角装饰齿轮的命中半径，跟滑条行无关，别拿它去算行内齿轮。
            u.GearRadius = GearHomeR;
            // 圆心贴在左下倒角圆弧的圆心上，再整体下挪 GearDrop。
            // 这里必须和 GearAt 的终点、命中测试用同一个坐标：多出来的 10px 会让齿轮在
            // “面板↔齿轮球”形变的第一帧突然跳一下（用户看到的下移 7px）。
            u.Gear = new PointF(PanelCorner * F, PanelHeight - (PanelCorner - GearDrop) * F);
            return u;
        }

        // 可见区域在窗口里的位置：面板态下窗口一次性到位，只有底部这一块是露出来的
        RectangleF BodyRect
        {
            get
            {
                float visW = VisibleWidth, visH = VisibleHeight;
                return new RectangleF(0.5f, ClientSize.Height - visH + 0.5f,
                    Math.Max(2f, visW - 1f), Math.Max(2f, visH - 1f));
            }
        }

        float VisibleWidth
        {
            get { return mode == Mode.Capsule ? CapsuleWidth : Ease.Lerp(CapsuleWidth, PanelWidth, open.Value); }
        }

        float VisibleHeight
        {
            get { return mode == Mode.Capsule ? CapsuleHeight : Ease.Lerp(CapsuleHeight, PanelHeight, open.Value); }
        }

        static float DensRatio(int percent) { return Ease.Clamp01(percent / 100f); }
        static float ShockRatio(int percent) { return Ease.Clamp01(percent / 100f); }

        static float ThumbAt(RectangleF track, float radius, float t)
        {
            return SliderKit.ThumbAt(track, radius, t);
        }

        static bool NearTrack(RectangleF track, Point p)
        {
            return NearBand(p, track, UiScale.Px(SliderNearPx), UiScale.Px(SliderNearPx));
        }

        static bool NearBand(Point p, RectangleF track, float padX, float padY)
        {
            return p.X >= track.Left - padX && p.X <= track.Right + padX &&
                   p.Y >= track.Top - padY && p.Y <= track.Bottom + padY;
        }

        static float Distance(PointF a, Point p)
        {
            float dx = a.X - p.X, dy = a.Y - p.Y;
            return (float)Math.Sqrt(dx * dx + dy * dy);
        }

        // ---- 每帧 --------------------------------------------------------------

        void OnTick()
        {
            if (IsDisposed) return;
            ticks++;
            long tickStamp = Diagnostics ? Stopwatch.GetTimestamp() : 0;

            long now = UiClock.NowMs;
            double dt = lastTick < 0 ? TickMs : Math.Min(120.0, now - lastTick);
            if (dt <= 0.0) dt = TickMs;
            lastTick = now;

            // 只有在确实还在变的时候才跑快档：上一帧画过，或者某个动 渐变没落定
            // 只在“当前模式下真的还在动”的时候跑快档：Animation  Running 标志
            // 在切到另一种模式后不会再被 Step，不能无条件拿来当条件
            bool capsule = mode == Mode.Capsule;
            bool morphing = mode == Mode.Growing || mode == Mode.Shrinking;
            bool animating = dirtyLast || closing || moving || pressing || dragged ||
                ballMorph.Running ||
                (morphing && open.Running) ||
                (capsule && (thumbScale.Running || thumbDetail.Running)) ||
                filterAlpha != filterTarget || (windowAlpha < 0.999 && engaged) ||
                (capsule && (Math.Abs(ringLift) > 0.05f || thumbNear > 0.01f || wheelLevel > 0.004f)) ||
                (!capsule && (hotA > 0.01f || sensHot > 0.01f || capHot > 0.01f ||
                    pivotHot > 0.01f || gearSpin.Running ||
                    sensBump > 0.01f || capBump > 0.01f ||
                    // 按钮的点按弹簧还没落定时也要保持快档，回弹不能卡成 24fps
                    btnPress[0] != 1f || btnPress[1] != 1f || btnPress[2] != 1f ||
                    Math.Abs(sensTwist) > 0.05f || Math.Abs(capTwist) > 0.05f ||
                    Math.Abs(sensOverspin) > 0.1f || Math.Abs(capOverspin) > 0.1f ||
                    Math.Abs(sensDragSpin) > 0.05f || Math.Abs(capDragSpin) > 0.05f));
            tickGap = animating ? GapFast : GapIdle;

            AdvanceFilter(dt);
            UpdateFlash(dt);

            // 兜底：物理左键已经不在了，我们还以为按着（例如截屏工具吞掉了 MouseUp），
            // 立刻按“松手”收尾。Capture 丢失那条路见 CancelPress 的注释。
            // 按住时间太短的不碰：手快的一次单击，MouseUp 可能还排在队列里，
            // 这一拍先看见“键已经抬起”就会把这次单击吃掉。WM_TIMER 本来就排在
            // 输入消息后面，留 120ms 的缓冲足够让正常单击先走完。
            if ((pressing || moving) && !NativeMethods.LeftDown() &&
                UiClock.NowMs - pressAt > 120) CancelPress();

            bool dirty = StepSliders(dt);
            // 自定义 GIF：帧变了就重画（Prepare 只算当前帧号，开销很小）
            logos.Prepare();
            int stamp = logos.FrameStamp;
            if (stamp != artStamp)
            {
                artStamp = stamp;
                dirty = true;
            }
            if (!closing)
            {
                if (ticks % TopmostTicks == 0) { Trace.SetPhase("topmost"); KeepAbove(); }
                if (WindowState != FormWindowState.Minimized)
                {
                    // 收球过程中窗口自己的透明度不参与（球是另一个窗口在接管）
                    if (mode != Mode.Balling && mode != Mode.PanelBall && Visible)
                        UpdateWindowAlpha(dt);
                    Trace.SetPhase("animate");
                    dirty |= Animate(dt, now);
                    // 左下那颗齿轮按 60°/s 恒速转：面板开着就一直重画。
                    // 空闲档本来就是 ~20ms 一帧（50fps，60°/s 下每帧 1.2°），够顺滑，
                    // 不用为它把整个面板提到快档。
                    if (mode == Mode.Panel) dirty = true;
                    // 接缝状态每帧对一次（弹窗开关/换边都会改它），只有真的变了才重建区域
                    // SyncSeam();  —— 垫片只会把两块板糊成一块，用户要的是两块分开的浮卡
                    if (mode == Mode.Panel)
                    {
                        TrackPopups(dt);
                        UpdatePopupAutoClose(now);
                    }
                }
            }

            if (dirty)
            {
                Trace.SetPhase("paint");
                UpdateLogo(false);
                lastSelfPaint = UiClock.NowMs;
                Redraw();
            }
            dirtyLast = dirty;
            Trace.SetPhase("save");
            FlushSave();
            // 空闲五分钟把工作集还给系统：GDI+/截图缓冲的高水位不必一直占着。
            // 原来是 60 秒一次，Trim 完下次交互要重新缺页，反而是一次能感觉到的顿。
            if (now - lastTrim > 300000 && !moving && !dragged &&
                mode == Mode.Capsule && !PopupOpen(help) && !PopupOpen(other) &&
                !PopupOpen(custom))
            {
                lastTrim = now;
                Trace.SetPhase("trim");
                MemTrim.Now();
            }
            if (closing && filterAlpha <= 0.0005) FinishExit();
            Trace.SetPhase("idle");

            if (Diagnostics)
            {
                long used = Stopwatch.GetTimestamp() - tickStamp;
                tickCount++;
                tickSumTicks += used;
                dtSum += dt;
                if (dt > dtMax) dtMax = dt;
                if (used > tickMaxTicks) tickMaxTicks = used;
                if (now - statsAt >= 1000)
                {
                    statsAt = now;
                    double f = 1000.0 / Stopwatch.Frequency;
                    Trace.Log("frame mode=" + mode + " paint=" + paintCount +
                        " avg=" + (paintCount > 0 ? paintSumTicks * f / paintCount : 0).ToString("0.00") +
                        " max=" + (paintMaxTicks * f).ToString("0.0") +
                        " | tick=" + tickCount +
                        " avg=" + (tickCount > 0 ? tickSumTicks * f / tickCount : 0).ToString("0.00") +
                        " max=" + (tickMaxTicks * f).ToString("0.0") +
                        " | dt=" + (tickCount > 0 ? dtSum / tickCount : 0).ToString("0.0") +
                        "/" + dtMax.ToString("0.0") +
                        " | seg " + SegLine(f) + " | why " + (dirtyLast?"D":"-") + (closing?"C":"-") + (moving?"M":"-") + (pressing?"P":"-") + (dragged?"G":"-") + (open.Running?"O":"-") + (thumbScale.Running?"S":"-") + (thumbDetail.Running?"T":"-") + (filterAlpha!=filterTarget?"F":"-") + ((windowAlpha<0.999&&engaged)?"A":"-") + (hotA>0.01f?"h":"-") + ((sensHot>0.01f||capHot>0.01f)?"H":"-") + (Math.Abs(ringLift)>0.05f?"R":"-") + (Math.Abs(sensTwist)>0.05f||Math.Abs(capTwist)>0.05f?"W":"-") + (Math.Abs(sensOverspin)>0.1f||Math.Abs(capOverspin)>0.1f?"X":"-"));
                    paintCount = 0; paintSumTicks = 0; paintMaxTicks = 0;
                    tickCount = 0; tickSumTicks = 0; tickMaxTicks = 0;
                    dtSum = 0; dtMax = 0;
                    for (int i = 0; i < segCount.Length; i++) { segCount[i] = 0; segTicks[i] = 0; }
                }
            }
        }

        bool Animate(double dt, long now)
        {
            bool dirty = false;

            if (mode == Mode.Growing || mode == Mode.Shrinking)
            {
                if (open.Step(now))
                {
                    // 先挪窗口再画：位置和露出的形状是同一条曲线推的
                    SlideWindow(open.Value);
                    ApplyMorph();
                    dirty = true;
                }
                // Step() 走完最后一帧时返回 false，所以收尾判断不能挂在返回值上
                // 否则会一直卡 Growing
                if (mode == Mode.Growing && open.Value >= 0.999f)
                {
                    SlideWindow(1f);
                    ApplyMorph();
                    // 落地：位置和尺寸都摆准，别留半像素误差
                    Bounds = panelRect;
                    capsuleRect = new Rectangle(panelRect.X, panelRect.Bottom - CapsuleHeight,
                        CapsuleWidth, CapsuleHeight);
                    slideOn = false;
                    mode = Mode.Panel;
                    dirty = true;
                    // 胶囊可能被这次展开挪到了别处（贴板边开不下面板时），记住新家
                    Prefs.Where = AnchorPoint();
                    ScheduleSave();
                    // 从球/托盘直接叫“自定义/说明”时，等面板真正长完再把弹窗浮出来
                    if (pendingPopup != PopupKind.None && pendingPopupAt <= 0)
                        pendingPopupAt = now + 80;
                    if (dismissWanted)
                    {
                        // 长出来的过程中就按了关闭：长完立刻按面板形态收（贴边就成球）
                        dismissWanted = false;
                        DismissWindow();
                    }
                }
                else if (mode == Mode.Shrinking && open.Value <= 0.001f)
                {
                    FinishShrink();
                }
            }

            if (mode == Mode.Balling || mode == Mode.PanelBall)
            {
                // 条/面板 ⇄ 球：形状和内容都由 DrawBallMorph / DrawPanelBall 按
                // ballMorph 现算，这里只推进进度条和窗口区域；收完把画面原样
                // 交给 BallForm，展开则是它的逆过程
                ballMorph.Step(now);
                // 一边长一边挪：球停在开不出面板的位置时，窗口和球一起滑到最近的
                // 可展开位置。窗口动多少，enterHome 就反着补多少，屏幕上那颗球始终
                // 钉在鼠标松手的地方，滑的是"壳"。
                if (growSlide && expanding)
                {
                    // 用滑动自己的进度（不是球的形变进度）：基础时长短一半，滑得更快
                    growSlideAnim.Step(now);
                    float se = Ease.Smooth(Ease.Clamp01(growSlideAnim.Value));
                    int sx = (int)Math.Round(Ease.Lerp(growSlideFrom.X, growSlideTo.X, se));
                    int sy = (int)Math.Round(Ease.Lerp(growSlideFrom.Y, growSlideTo.Y, se));
                    if (Left != sx || Top != sy) Location = new Point(sx, sy);
                }
                // 齿轮拖着面板缩成的球：松手的位置可能根本开不出整块面板，
                // 一边长回面板一边滑到拟合位。ballMorph.Value 自己就是 OutCubic
                if (slideOn && expanding && panelExpand)
                    SlideWindow(Ease.Clamp01(1f - ballMorph.Value));
                // 归边比收缩收尾提前 BallDockLeadMs 起步：最后 0.1 秒里缩球和归位
                // 同时进行（用户要求），球一边收圆一边往屏幕边滑；形变结束后归位
                // 自己把这一段滑完，dockDone 之后才把画面交给 BallForm。
                // 窗口位置由 dockFrom→dockTo 自己的时间轴算，和 ballMorph 无关，
                // 所以两段重叠时不会互相拉扯；球锚点 dockHome 不动，屏幕上看到的
                // 球心就是这条短线，交接时球已经陷在边里。
                if (!expanding && dockOnCollapse)
                {
                    if (dockSlideAt < 0 &&
                        (ballMorph.Value >= 0.999f || ballMorph.Remaining(now) <= BallDockLeadMs))
                    {
                        dockSlideAt = now;
                        Trace.Log("ball: dock slide " + dockFrom + " -> " + dockTo);
                    }
                    float dt2 = dockSlideAt < 0 ? 0f : (float)(now - dockSlideAt) / dockSlideMs;
                    if (dt2 >= 1f) dockDone = true;
                    float ds = Ease.Smooth(Ease.Clamp01(dt2));
                    int cx = (int)Math.Round(Ease.Lerp(dockFrom.X, dockTo.X, ds));
                    int cy = (int)Math.Round(Ease.Lerp(dockFrom.Y, dockTo.Y, ds));
                    int lx = cx - (int)Math.Round(dockHome.X);
                    int ly = cy - (int)Math.Round(dockHome.Y);
                    if (Left != lx || Top != ly) Location = new Point(lx, ly);
                }
                if (expanding)
                {
                    enterFade.Step(now);
                    ApplyWindowAlpha(enterFade.Value);
                }
                UpdateShape();
                if (!ballMorph.Running && !dragBall)
                {
                    if (expanding && ballMorph.Value <= 0.001f) FinishExpand();
                    // 缩球要等“归边”那一趟也滑完，才把画面交给 BallForm
                    else if (!expanding && ballMorph.Value >= 0.999f &&
                             (!dockOnCollapse || dockDone)) FinishBall();
                }
                return true;
            }

            Zone was = hot;
            Point cursor = UiProbe.Client(this);
            float f = F;

            if (mode == Mode.Capsule)
            {
                CapsuleUi u = Capsule();
                // 调整态：拖动/点按滑条，或者滚轮改过浓度之后的 0.45s 内。
                // 计时先推进，后面的“靠近/放大/变特殊 logo”要拿它当条件：
                // 只用滚轮调浓度时（光标根本不在窗口里）也得让滑块变成那颗特殊 logo。
                if (adjustPulse > 0f)
                {
                    adjustPulse -= (float)(dt / 0.45);
                    if (adjustPulse < 0f) adjustPulse = 0f;
                }
                if (wheelPulse > 0f)
                {
                    wheelPulse -= (float)(dt / 0.45);
                    if (wheelPulse < 0f) wheelPulse = 0f;
                }
                dirty |= Ease.Follow(ref wheelLevel, wheelPulse > 0f ? 1f : 0f, dt, 120.0);
                bool adjusting = (pressing && pressZone == Zone.Track) || adjustPulse > 0f;
                // 浓度交互区 = 那条分界竖线右边的整块窗口（上下各给 14px 余量，鼠标从窗口
                // 外面贴边逼过来也算“进来了”）：一进来滑块就展开、光芒亮起、齿圈转 180°。
                // 分界竖线 = 滑条左端再往左 1.5 个“滑块靠近后的半径”（ThumbRadius × ThumbGrow，
                // 125% 下就是 8 × 1.25 = 10，线落在 57 - 15 = 42px），线左边就是数字块。
                float splitLine = u.Track.Left - SplitGrowK * u.ThumbRadius * ThumbGrow;
                bool inTrackZone = cursor.X >= splitLine &&
                                   cursor.Y >= -UiScale.Px(14) &&
                                   cursor.Y <= CapsuleHeight + UiScale.Px(14);
                bool near = inTrackZone || (pressing && pressZone == Zone.Track) || adjusting;
                // 再靠近滑块本体（距离 < 2 倍滑块半径，半径用放大后的视觉半径）：
                // 太阳外圈在 180° 的基础上再抬 180°（总共转一整圈）。
                float ringRadius = u.ThumbRadius * thumbScale.Value;
                bool nearThumb = inTrackZone && Distance(u.Thumb, cursor) <= 2f * ringRadius;

                // 鼠标一靠近，logo 就开始放大；靠近到位（也就是窗口完全展开那一下）
                // 正好放到 1.2 倍——这就是 N2 的值，别反过来。
                bool grow = near;
                if (grow != (thumbScale.To > 1.05f))
                {
                    thumbScale.Aim(grow ? ThumbGrow : 1f, now, 250);
                    Trace.Log("grow " + (grow ? "on" : "off"));
                    dirty = true;
                }
                bool detail = near;
                if (detail != (thumbDetail.To > 0.5f))
                {
                    thumbDetail.Aim(detail ? 1f : 0f, now, 160);
                    Trace.Log("detail " + (detail ? "on" : "off"));
                    dirty = true;
                }

                dirty |= thumbScale.Step(now);
                dirty |= thumbDetail.Step(now);
                dirty |= Ease.Follow(ref thumbMorph, MorphOf(u.Ratio), dt, 70.0);
                dirty |= Ease.Follow(ref thumbNear, detail ? 1f : 0f, dt, 90.0);
                // 光圈强度（adjustLevel）只跟“正在调整”走：靠得再近，没动数值也不该出黄圈。
                // 这里必须走 Ease.Follow：拖动时鼠标事件一密一疏，直接拿 adjustPulse 当强度，
                // ease 就会在 0/1 之间来回跳——看着就是黄边和太阳形状乱闪。
                dirty |= Ease.Follow(ref adjustLevel, adjusting ? 1f : 0f, dt, 120.0);
                // 光圈颜色：跟着滑块现在的色调走——自定义图取当前帧的主色调，
                // 默认月亮取 ThumbAccent（暖黄→月灰，和滑块本体同一套插值），
                // 不再固定用品牌暖色，否则滑块已经变成月亮、光圈还挂着一圈橙。
                // 只在光圈真的看得见时才追，平时不白算。
                if (adjustLevel > 0.004f)
                {
                    Color tint;
                    if (logos.CurrentArt == null)
                    {
                        tint = Skin.ThumbAccent(thumbMorph);
                    }
                    else if (logos.SecondArt != null && logos.SecondWeight > 0.004f)
                    {
                        // 两张图正在交叉淡化：光圈颜色也按同一权重混，
                        // 否则切图那一刻光圈会先“跳”成新图颜色，比滑块本体还显眼。
                        tint = Ink.Mix(logos.SecondArt.Tone, logos.CurrentArt.Tone,
                            1f - logos.SecondWeight);
                    }
                    else
                    {
                        tint = logos.CurrentArt.Tone;
                    }
                    if (tint != ringTint)
                    {
                        ringTint = FollowTint(ringTint, tint, dt, 80.0);
                        dirty = true;
                    }
                }

                // 齿圈：靠近滑条抬 180°，再靠近滑块抬到 360°；离开滑块回 180°、
                // 离开原路转回——和设置页三颗齿轮同一套语义、同一档速度。
                // ringBase 跟着滑块值走，拖动时齿圈和本体同向转
                dirty |= Ease.Follow(ref ringBase, u.Spin + 210f, dt, 90.0);
                dirty |= Ease.Follow(ref ringLift, nearThumb ? 300f : (near ? 180f : 0f), dt, 200.0);
                hot = Zone.None;
                hotA = 0f;
            }
            else if (mode == Mode.Panel)
            {
                PanelUi u = Panel();
                if (!btnReady) InitButtons();
                Zone zone = HitTest(cursor);
                // 检测区域是固定的：鼠标在里面按钮就亮、就挤，和按钮长到哪儿无关
                // 额外窗口浮在旁边时，设置面板里的元素仍然要能实时响应鼠标
                Zone focus = DetectButton(cursor);
                if (focus != Zone.None) zone = focus;
                if (zone != hot)
                {
                    hot = zone;
                    hotA = 0f;
                    dirty = true;
                }
                dirty |= Ease.Follow(ref hotA, zone == Zone.None ? 0f : 1f, dt, 70.0);

                // 三个按钮的挤占只看固定的检测区域；按钮和点击区跟着动画走
                dirty |= StepButtons(focus, dt);

                // 两条滑条只允许一条“热”：鼠标在哪条滑条的带里就选哪条；
                // 两条都不在带里（中间那道缝）时按两个齿轮谁更近选，
                // 绝不会再出现“上面齿轮放大、滚轮却调下面”的错位。
                Zone slider = SliderAt(cursor);
                bool sensNear = slider == Zone.Sens, capNear = slider == Zone.Max;
                // 贴着滑块本体的那一圈再抬 180°：从 0 到 180 再到 360，
                // 和胶囊太阳齿圈同一套“近滑条 180、近滑块 360”的语义
                bool sensThumb = sensNear &&
                    NearGear(u.Kit1, Ratio(flashShow), trackGrow1, sensHot, cursor);
                bool capThumb = capNear &&
                    NearGear(u.Kit2, SensRatio(wheelSensShow), trackGrow2, capHot, cursor);
                // 第二档“贴着滑块本体”才叫 hot：这一档才会在 180° 上再叠 120°
                dirty |= Ease.Follow(ref sensHot, sensThumb ? 1f : 0f, dt, 80.0);
                dirty |= Ease.Follow(ref capHot, capThumb ? 1f : 0f, dt, 80.0);
                // 四个齿轮同一套：靠近就顺时针转 180°（Anim 的 OutCubic，GearSpinMs）；
                // 再靠近滑块本体后，在这一圈上额外再转 120°；离开各自原路转回来。
                if (sensNear != (sensTurn.To > 0.5f))
                {
                    sensTurn.Aim(sensNear ? 1f : 0f, now, GearSpinMs);
                    dirty = true;
                }
                if (capNear != (capTurn.To > 0.5f))
                {
                    capTurn.Aim(capNear ? 1f : 0f, now, GearSpinMs);
                    dirty = true;
                }
                dirty |= sensTurn.Step(now);
                dirty |= capTurn.Step(now);
                sensTwist = GearNearDeg * sensTurn.Value + GearHotDeg * sensHot;
                capTwist = GearNearDeg * capTurn.Value + GearHotDeg * capHot;
                // 拖滑条 / 滚轮改值时，齿轮跟着数值一起转（-110° -> +140°，共 250°）。
                // 只跟数值不跟方向：往回拖就原路转回去，松手后 Follow 慢慢收住。
                dirty |= Ease.Follow(ref sensSpin,
                    DragSpinFrom + DragSpinSpan * Ratio(flashShow), dt, 60.0);
                dirty |= Ease.Follow(ref capSpin,
                    DragSpinFrom + DragSpinSpan * SensRatio(wheelSensShow), dt, 60.0);
                if (sensThumb || capThumb) dirty = true;

                // 两条滑条的“变厚”：和齿轮起转/放大用同一个“靠近”判定（SliderAt 的
                // 5px 带 + 滑块本体）。以前这里只认贴边 3px，于是齿轮已经转起来了、
                // 滑条还没长，用户看到的就是两套逻辑各走各的。
                bool band1 = sensNear;
                bool band2 = capNear;
                dirty |= Ease.Follow(ref trackGrow1, band1 ? 1f : 0f, dt, 55.0);
                dirty |= Ease.Follow(ref trackGrow2, band2 ? 1f : 0f, dt, 55.0);

                // 左下装饰齿轮：靠近时正转两圈，离开时按原路反向转回去。
                // 角度只在 0 和 720 之间往返，不做“转满归零”，否则离开时
                // 看起来就是一动不动（用户上一版正是这么发现的）。
                bool gearNear = Distance(u.Gear, cursor) <=
                    u.GearRadius + GearHotGrowDip * F * pivotHot + UiScale.Px(10);
                if (gearNear && !gearIn)
                {
                    float remain = Math.Max(0f, GearSpinDeg - gearSpin.Value);
                    gearSpin.Aim(GearSpinDeg, now,
                        GearSpinMs * Math.Max(0.12f, remain / GearSpinDeg));
                    Trace.Log("deco gear spin " + ((int)Math.Round(gearSpin.Value)) + " -> " +
                              ((int)Math.Round(GearSpinDeg)));
                    dirty = true;
                }
                else if (!gearNear && gearIn)
                {
                    float dist = Math.Abs(gearSpin.Value);
                    gearSpin.Aim(0f, now,
                        GearSpinMs * Math.Max(0.12f, dist / GearSpinDeg));
                    Trace.Log("deco gear spin back " + ((int)Math.Round(gearSpin.Value)) + " -> 0");
                    dirty = true;
                }
                gearIn = gearNear;
                dirty |= gearSpin.Step(now);
                // 滚轮搓出来的角度：齿轮没在转的时候并进基准角，视觉上不动，数值也不至于越攒越大
                if (!gearSpin.Running && decoWheel != 0f)
                {
                    decoBase = (decoBase + decoWheel) % 360f;
                    decoWheel = 0f;
                }
                dirty |= Ease.Follow(ref pivotHot, gearNear ? 1f : 0f, dt, 80.0);

                // 到顶后继续滚轮：额外空转一段，停手后反向收回；跟值自转见上游 sensSpin/capSpin。
                // 到顶后滚轮额外转的角度单独记账，停手 260ms 后再反向收回。
                if (sensWheelAt < 0 || now - sensWheelAt > OverspinIdleMs)
                    dirty |= Ease.Follow(ref sensOverspin, 0f, dt, 110.0);
                if (capWheelAt < 0 || now - capWheelAt > OverspinIdleMs)
                    dirty |= Ease.Follow(ref capOverspin, 0f, dt, 110.0);
                // 拖动越过端点：角度按“越过端点的距离”解析计算，离开端点就回正
                dirty |= Ease.Follow(ref sensDragSpin, sensDragAngle, dt, 35.0);
                dirty |= Ease.Follow(ref capDragSpin, capDragAngle, dt, 35.0);
                // 滚轮顶到上下限时数值文字闪一下，不然“滚了没反应”会被当成滚轮坏了
                dirty |= Ease.Follow(ref sensBump, 0f, dt, 150.0);
                dirty |= Ease.Follow(ref capBump, 0f, dt, 150.0);

                // 托盘菜单点的是“自定义/说明”：等设置页完全展开再把它浮出来
                if (pendingPopupAt > 0 && now >= pendingPopupAt)
                {
                    PopupKind kind = pendingPopup;
                    pendingPopup = PopupKind.None;
                    pendingPopupAt = -1;
                    if (kind != PopupKind.None) OpenPopup(kind);
                }
            }
            else
            {
                hot = Zone.None;
                hotA = 0f;
                gearIn = false;
                sensDragAngle = 0f;
                capDragAngle = 0f;
                // 面板收起时装饰齿轮可能还在转：继续把它走完，否则 Running 会一直挂着
                if (gearSpin.Running)
                {
                    dirty |= gearSpin.Step(now);
                    // 504° 不是 360 的整数倍：直接清零会看得见地跳 144°，折成基准角继续用
                    // 转完就折进基准角（视觉上完全等价），再归零。
                    if (!gearSpin.Running && Math.Abs(gearSpin.Value) >= GearSpinDeg - 0.01f)
                    {
                        decoBase = (decoBase + gearSpin.Value) % 360f;
                        gearSpin.Value = 0f;
                    }
                }
                dirty |= sensTurn.Step(now);
                dirty |= capTurn.Step(now);
                dirty |= Ease.Follow(ref sensHot, 0f, dt, 80.0);
                dirty |= Ease.Follow(ref capHot, 0f, dt, 80.0);
                dirty |= Ease.Follow(ref pivotHot, 0f, dt, 80.0);
                sensTwist = GearNearDeg * sensTurn.Value + GearHotDeg * sensHot;
                capTwist = GearNearDeg * capTurn.Value + GearHotDeg * capHot;
                dirty |= Ease.Follow(ref sensDragSpin, 0f, dt, 35.0);
                dirty |= Ease.Follow(ref capDragSpin, 0f, dt, 35.0);
                dirty |= Ease.Follow(ref sensBump, 0f, dt, 150.0);
                dirty |= Ease.Follow(ref capBump, 0f, dt, 150.0);
            }

            if (was != hot) dirty = true;
            return dirty;
        }

        static float MorphOf(float ratio)
        {
            return Ease.Clamp01((ratio - 0.2f) / (5f / 6f - 0.2f));
        }

        // ---- 收起 / 悬浮球 / 托盘 ----------------------------------------------

        // 面板右下角的“退出”和窗口右上角的关闭现在都只收窗口，不退出进程：
        // 滤镜继续工作，托盘图标常驻。真要退出只有托盘菜单里的“退出”。
        internal void DismissWindow()
        {
            if (closing) return;
            if (mode == Mode.Balling || mode == Mode.PanelBall) return;
            ClosePopups();
            ReengageFilter(); // 收窗口不能把滤镜一起淡掉
            if (WindowState != FormWindowState.Normal)
            {
                // 从最小化（Bounds 是 -32000,-32000）直接收：先把几何还原回来，
                // 否则球会被算到屏幕外，看上去像"球没了"
                WindowState = FormWindowState.Normal;
                FitCapsule();
            }
            if (mode == Mode.Panel)
            {
                // 设置窗和胶囊是同一个窗口的两种形态：直接化成球，不再淡出藏托盘。
                if (!TryStartPanelBall()) HideWindow();
                return;
            }
            if (mode == Mode.Growing || mode == Mode.Shrinking)
            {
                dismissWanted = true;   // 等长完再按当前形态收
                return;
            }
            dismissWanted = false;
            if (!TryStartBall()) HideWindow();
        }

        bool NearEdge
        {
            get
            {
                Rectangle box = (mode == Mode.Panel || mode == Mode.Growing || mode == Mode.Shrinking)
                    ? capsuleRect : WindowBox;
                if (box.Width <= 0 || box.Height <= 0) return false;
                Rectangle area = Screen.FromRectangle(box).WorkingArea;
                return box.Left - area.Left <= UiScale.Px(BallNearPx) ||
                       area.Right - box.Right <= UiScale.Px(BallNearPx);
            }
        }

        // 收球该滑到哪儿：和 BallForm 里 dockX 的算法逐字对齐（贴最近的一边、陷进去半个球），
        // 这样收缩动画的最后一帧和 BallForm 现身的第一帧是同一个球心。
        void PlanCollapseDock(Point from, PointF home)
        {
            dockOnCollapse = true;
            dockFrom = from;
            dockHome = home;
            dockSlideAt = -1;   // 归边滑行重新计时：收缩收尾前 0.1s 跟它叠着起步
            dockDone = false;
            Rectangle area = Screen.FromPoint(from).WorkingArea;
            int d = BallD;
            bool right = area.Right - from.X <= from.X - area.Left;
            int dockX = right
                ? area.Right - (int)Math.Round(d * (1f - BallForm.SinkShare))
                : area.Left - (int)Math.Round(d * BallForm.SinkShare);
            int dockY = Math.Max(area.Top + 2, Math.Min(area.Bottom - d - 2, from.Y - d / 2));
            dockTo = new Point(dockX + d / 2, dockY + d / 2);
            // 滑行时长跟距离走：就贴边收（20~30px）用最短那档，屏幕中间收回来才不会一闪而过
            float dx = dockTo.X - dockFrom.X, dy = dockTo.Y - dockFrom.Y;
            float dist = (float)Math.Sqrt(dx * dx + dy * dy);
            dockSlideMs = Math.Max(BallDockSlideMs, Math.Min(BallDockSlideMaxMs, 0.6f * dist));
            Trace.Log("ball: dock plan " + dockFrom + " -> " + dockTo + " area=" + area);
        }

        // 条 → 球：先在窗口里把形变播完（最后一帧就是球本身），播完再把画面交给
        // BallForm —— 交接那一帧两个窗口像素完全一致，看不出换过窗口
        bool TryStartBall()
        {
            if (Probe) return false;
            if (mode != Mode.Capsule || !Visible) return false;
            ClearCursorState();
            mode = Mode.Balling;
            expanding = false;
            panelBall = false;
            ballMorph.Value = 0f;
            ballMorph.Aim(1f, UiClock.NowMs, BallMs);
            PlanCollapseDock(BallCenterOnScreen(), HomePoint());
            UpdateShape();
            Redraw();
            Trace.Log("ball: shrink start");
            return true;
        }

        // 设置面板 → 球：窗口区域从整块面板一路缩到胶囊中心那个圆，内容
        // 先拍一张快照跟着缩、淡出，球从里面长出来，最后同样交给 BallForm。
        bool TryStartPanelBall()
        {
            if (Probe) return false;
            if (mode != Mode.Panel || !Visible) return false;
            ClosePopups();
            ClearCursorState();
            CapturePanelShot();
            panelBall = true;
            panelExpand = false;
            ballGear = true;
            // 冻结按下这一瞬间齿轮的角度：缩球时从这儿再转一整圈，交接帧才对得上
            ballGearAngle = 210f + decoBase + gearSpin.Value + decoWheel;
            // 球心钉在左下齿轮的圆心上：面板→球这一路，齿轮的屏幕坐标也一动不动，
            // 只跟着转（收完的胶囊窗口底边正好是面板底边，胶囊里的齿轮和面板里的
            // 齿轮在屏幕上本来就是同一点）。
            ballOrigin = Panel().Gear;
            PlanCollapseDock(PointToScreen(Point.Round(ballOrigin)), ballOrigin);
            expanding = false;
            mode = Mode.PanelBall;
            ballMorph.Value = 0f;
            ballMorph.Aim(1f, UiClock.NowMs, BallMs);
            UpdateShape();
            Redraw();
            Trace.Log("panel: shrink to ball " + Bounds);
            return true;
        }

        // ---- 拖球关闭 --------------------------------------------------------

        CloseZone zone;

        // 拖动球的时候才把底部那一段红渐变区域叫出来；松手立刻收走
        // 注意要等真的拖动了（>3px）再叫，单击不该闪一下红。
        bool zonePending;

        void OnBallDragBegan(BallForm from)
        {
            zonePending = true;
        }

        void ShowZoneUnder(BallForm from)
        {
            if (zone == null) zone = new CloseZone();
            zone.ShowAt(Cursor.Position);
            if (from != null && !from.IsDisposed && from.IsHandleCreated && zone.IsHandleCreated)
                NativeMethods.SetWindowPos(zone.Handle, from.Handle, 0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE |
                    NativeMethods.SWP_NOACTIVATE);
            Trace.Log("zone: show " + zone.Bounds);
        }

        void OnBallDragMoved(BallForm from, Point at)
        {
            if (zonePending)
            {
                zonePending = false;
                // 不能在 OnMouseDown 里同步 Show 一个新窗口：那会把球的鼠标捕获打断，
                // 之后的 WM_MOUSEMOVE 全丢，拖动就退化成"点一下"。推到消息队列里再做。
                if (IsHandleCreated && !IsDisposed)
                    BeginInvoke((MethodInvoker)delegate { ShowZoneUnder(from); });
            }
            if (zone != null) zone.Track(Cursor.Position);
        }

        void OnBallDragEnded(BallForm from)
        {
            zonePending = false;
            if (zone != null) zone.HideZone();
        }

        // 松手：落进底部那团光里就直接退出程序，否则就近贴边
        // （离边超过一巴掌距离就原地停着）
        void OnBallDropped(BallForm from, Point at)
        {
            if (zone != null && zone.Contains(at))
            {
                Trace.Log("ball: dropped in close zone " + at);
                from.CloseBall();
                Quit();
                return;
            }
            Rectangle area = Screen.FromPoint(at).WorkingArea;
            int pad = UiScale.Px(46);
            bool edge = at.X - area.Left <= pad || area.Right - at.X <= pad;
            from.Rehome(at, edge);
        }

        // 形变播完：球窗在胶囊中心（设置窗则是胶囊那一块）现身，主窗再藏起来
        void FinishBall()
        {
            // 设置面板缩出来的球长在齿轮被按住的那个点上（贴边收的球就在胶囊中心）
            Point center = panelBall ? PointToScreen(Point.Round(ballOrigin)) : BallCenterOnScreen();
            BallForm made = null;
            try
            {
                made = new BallForm(this, center, BallD,
                    logos.Current, logos.CurrentArt, Capsule().Ratio, thumbMorph, 0f, ballGear,
                    ballGearAngle + 360f, dockOnCollapse);
                made.DragBegan = OnBallDragBegan;
                made.DragMoved = OnBallDragMoved;
                made.DragEnded = OnBallDragEnded;
                made.DragDropped = OnBallDropped;
                made.Show();
                made.Update();
            }
            catch (Exception ex)
            {
                Trace.Log("ball: failed " + ex.Message);
                if (made != null) { made.CloseBall(); made = null; }
            }
            if (ball != null && !ball.IsDisposed) ball.CloseBall();
            ball = made;
            dockOnCollapse = false;

            // 先藏窗口再复原几何/透明度：顺序反了会在隐藏前半帧闪一下满亮度
            Hide();
            ballMorph.Value = 0f;
            expanding = false;
            mode = Mode.Capsule;
            open.Value = 0f;
            ballGear = false;
            panelExpand = false;
            if (panelShot != null) { panelShot.Dispose(); panelShot = null; }
            if (panelBall)
            {
                panelBall = false;
                if (capsuleRect != Rectangle.Empty)
                {
                    Bounds = new Rectangle(capsuleRect.Left, capsuleRect.Top,
                        CapsuleWidth, CapsuleHeight);
                    capsuleRect = Bounds;
                    panelRect = PanelRectFor(capsuleRect);
                }
            }
            FitCapsule();
            windowAlpha = 1.0;
            ApplyWindowAlpha(1.0);
            UpdateShape();
            engaged = true;
            MemTrim.Now();
            Trace.Log("ball: handoff " + Bounds);
        }

        // 缩不出球时的兜底：直接把窗口藏了（没有托盘，正常情况下走不到这儿）
        void HideWindow()
        {
            if (closing) return;
            if (WindowState != FormWindowState.Normal) WindowState = FormWindowState.Normal;
            Hide(); // 先藏：免得 ApplyWindowAlpha(1) 闪一帧
            if (panelShot != null) { panelShot.Dispose(); panelShot = null; }
            mode = Mode.Capsule;
            expanding = false;
            panelBall = false;
            panelExpand = false;
            ballGear = false;
            ballMorph.Value = 0f;
            open.Value = 0f;
            if (capsuleRect != Rectangle.Empty)
            {
                Bounds = new Rectangle(capsuleRect.Left, capsuleRect.Top, CapsuleWidth, CapsuleHeight);
                capsuleRect = Bounds;
                panelRect = PanelRectFor(capsuleRect);
            }
            FitCapsule();
            windowAlpha = 1.0;
            ApplyWindowAlpha(1.0);
            UpdateShape();
            engaged = true;
            MemTrim.Now();
            Trace.Log("hide: window out");
        }

        // 从球心（或托盘图标上方）把条长出来：反向播同一条形变
        // fromAlpha = 球窗此刻的不透明度：第一帧就必须一样，否则会闪一下
        void GrowFrom(Point at, float fromAlpha) { GrowFrom(at, fromAlpha, false, false); }

        void GrowFrom(Point at, float fromAlpha, bool fromEdge) { GrowFrom(at, fromAlpha, fromEdge, false); }

        // shift = 这次是从悬浮球展开的，整块窗口再往左让 GrowShiftDip。
        void GrowFrom(Point at, float fromAlpha, bool fromEdge, bool shift)
        {

            Trace.SetPhase("grow");
            FitCapsule();
            Rectangle area = Screen.FromPoint(at).WorkingArea;
            // 球的圆心要落在胶囊「左侧半圆」的圆心上（h/2, h/2），所以窗口左上角
            // 直接摆在球心往左上 h/2 的位置，再夹进工作区。夹的时候球不一定正好落在
            // 半圆心上（贴边），enterHome 会记住实际落点，第一帧仍然和球窗严丝合缝。
            bool right = at.X >= area.Left + area.Width / 2;
            int left = Math.Max(area.Left, Math.Min(area.Right - CapsuleWidth, at.X - CapsuleHeight / 2));
            int top = Math.Max(area.Top, Math.Min(area.Bottom - CapsuleHeight, at.Y - CapsuleHeight / 2));
            if (fromEdge)
            {
                left = right ? area.Right - CapsuleWidth : area.Left;
                top = Math.Max(area.Top,
                    Math.Min(area.Bottom - CapsuleHeight, at.Y - CapsuleHeight / 2));
            }
            // 松开球展开的这一次，整块窗口再往左让 5dip：球正好压着左边那半圆，
            // 窗口正中对着光标看着偏右，往左收一点才“坐”在球上。夹回工作区里，
            // 贴着左边展开时这一让会被夹住，等于没让。
            int plainLeft = left;
            if (shift) left = Math.Max(area.Left, left - UiScale.Px(GrowShiftDip));
            // 实际让出去的量（贴左边展开时会被夹成 0），存盘时要加回去，别让它写进 settings.ini
            growShift = plainLeft - left;
            growSpotX = left;
            // 球可以停在屏幕任何地方（用户要求别限制），但设置面板是从这一块往上长出来的：
            // 胶囊底边必须留得下面板的高度，否则 PanelRectFor 只能把面板往屏幕里夹，
            // 面板和胶囊就错位了——用户看到的"展开时窗口往上/下跳一截、齿轮抽一下"就是这个。
            // 所以先算一次最近的可展开位置：这次展开要挪的话，就在生长动画里把窗口和球
            // 一起平滑滑过去（OnTick 的 Balling 分支逐帧插值），第一帧仍然和球窗严丝合缝。
            Rectangle ideal = new Rectangle(left, top, CapsuleWidth, CapsuleHeight);
            Rectangle fitted = FitCapsuleForPanel(ideal, area);
            mode = Mode.Capsule;
            Bounds = ideal;
            capsuleRect = Bounds;
            panelRect = PanelRectFor(fitted);
            growFit = fitted;
            growSlide = fitted.Location != ideal.Location;
            growSlideFrom = ideal.Location;
            growSlideTo = fitted.Location;
            // 滑动这段用自己的一条时间轴起跑：快 50%（GrowSlideMs），球长回窗口仍按 ReopenMs。
            // 不滑的时候直接落在 1 位，BallHome 那边也就不用插值了。
            growSlideAnim.Jump(growSlide ? 0f : 1f);
            if (growSlide) growSlideAnim.Aim(1f, UiClock.NowMs, GrowSlideMs);
            if (growSlide) Trace.Log("grow slide " + ideal.Location + " -> " + fitted.Location);
            mode = Mode.Balling;
            expanding = true;
            panelBall = false;
            panelExpand = false;
            ballGear = false;
            enterEdge = fromEdge;
            growFromLeft = false;
            ballMorph.Value = 1f;
            // 球心相对新窗口的位置：第一帧的圆必须正好盖住还在屏上的 BallForm
            enterCustomHome = true;
            enterHome = new PointF(at.X - Bounds.Left, at.Y - Bounds.Top);
            // 贴边那颗球展开时可能还“沉”在屏幕边里：球心正好压在窗口边界上，
            // 第一帧的圆有一半落在窗口外，被区域裁掉——用户看到的“logo 短暂变半圆”。
            // 球本来就占满胶囊高，这里把球心至少推进半个球径，第一帧就是个整圆：
            // 屏幕上看到的仍是“从边上长出来”（左缘位置没变），只是不再被切一刀。
            float halfBall = CapsuleHeight / 2f;
            enterHome.X = Math.Max(halfBall, Math.Min(Bounds.Width - halfBall, enterHome.X));
            enterHome.Y = Math.Max(halfBall, Math.Min(Bounds.Height - halfBall, enterHome.Y));
            // 展开时不再从球的静息透明度（0.55）爬上来：那一爬就是用户说的
            // “窗口刷新时频繁变暗”。球在鼠标靠近时已经自己亮到 1.0 了，
            // 这里直接满不透明接住，全程没有变暗的一帧。
            enterFade.Value = 1f;
            enterFade.Aim(1f, UiClock.NowMs, 1f);
            windowAlpha = 1.0;
            ApplyWindowAlpha(1.0);
            // 先把句柄建出来、区域压成 1px 再显示：否则第一帧会拿上次的区域闪一下
            IntPtr handle = Handle;
            if (windowRegion != null) { windowRegion.Dispose(); windowRegion = null; }
            windowRegion = new Region(new Rectangle(0, 0, 1, 1));
            Region = windowRegion;
            Show();
            UpdateShape();
            Update(); // 强制立刻画出"球"这一帧，再关球，中间不留空档
            KeepAbove();                // overlay 创建后再没动过，这里只把自己抬回 TOPMOST
            ballMorph.Aim(0f, UiClock.NowMs, ReopenMs);
            Trace.Log("ball: expand at " + Bounds + " alpha=" + enterFade.Value.ToString("0.00"));
        }

        void FinishExpand()
        {
            // 滑动还没走到最后一像素就收尾时，直接落到拟合位，别留 1px 的错位
            if (growSlide)
            {
                growSlide = false;
                Bounds = growFit;
            }
            expanding = false;
            growFromLeft = false;
            // 展开后短暂锁一下，掐死球↔条的来回抖；用户嫌等得久，0.9s 对半砍成 0.45s
            ballCoolUntil = UiClock.NowMs + 450;
            enterCustomHome = false;
            ballMorph.Value = 0f;
            if (panelExpand)
            {
                // 齿轮拖着面板缩成的球，松手原地长回面板：不经过胶囊，窗口位置也不动。
                // 长回来的动画已经从 ballMorph=1 一路画到了 ballMorph=0（DrawPanelBall 里
                // 活面板跟着盒子露出），这里只把状态落地，绝不能再开一段 open 0→1——
                // 那正是用户看到的“松开齿轮球后展开两次”。
                panelExpand = false;
                panelBall = false;
                ballGear = false;
                slideOn = false;
                slidePinBall = false;
                open.Jump(1f);
                gearSpin.Jump(0f);
                decoBase = ballGearAngle - 210f - decoWheel;
                pivotHot = 0f;
                mode = Mode.Panel;
                btnReady = false;
                Bounds = panelRect;
                capsuleRect = new Rectangle(panelRect.X, panelRect.Bottom - CapsuleHeight,
                    CapsuleWidth, CapsuleHeight);
                if (panelShot != null) { panelShot.Dispose(); panelShot = null; }
                engaged = true;
                windowAlpha = 1.0;
                ApplyWindowAlpha(1.0);
                UpdateShape();
                Update();
                KeepAbove();
                Trace.Log("panel: expand done " + Bounds);
                return;
            }
            mode = Mode.Capsule;
            FitCapsule();
            engaged = true;
            windowAlpha = 1.0;
            ApplyWindowAlpha(1.0);
            UpdateShape();
            // 长回来的位置就是新家：拖球落下之后的胶囊可能不在原来的地方
            capsuleRect = Bounds;
            panelRect = PanelRectFor(capsuleRect);
            Prefs.Where = AnchorPoint();
            ScheduleSave();
            Trace.Log("ball: expand done " + Bounds);
            if (expandPanel) OpenPanel();
            if (pendingPopup != PopupKind.None)
                pendingPopupAt = UiClock.NowMs + OpenMs + 80;
        }

        // 光标靠近球（或点一下）：球先交给窗口，再原地长成胶囊亮度窗
        // settings=true 时（球右键）长完直接打开设置面板
        internal void ExpandFromBall(BallForm from, bool settings)
        {
            if (closing || mode == Mode.Balling || mode == Mode.PanelBall) return;
            // 同一个球可能连着发两次展开（悬停到位 + 鼠标抬起），第二次到这里时
            // 窗口已经在长了，直接丢掉，否则胶囊会被重新摆一次、看起来抖一下。
            if (expanding || Visible)
            {
                Trace.Log("ball: expand ignored");
                if (from != null && !from.IsDisposed) from.CloseBall();
                return;
            }
            Point at = from != null ? from.Center : BallCenterOnScreen();
            float alpha = from != null && !from.IsDisposed ? (float)from.Opacity : 1f;
            ball = null;
            pendingPopup = PopupKind.None;
            pendingPopupAt = -1;
            // 从球展开的这一窗，鼠标一离开就立刻收回（用户要 0 延迟）：
            // 球是贴着屏幕边待着的，收回要快，不然光标一挪走窗口还杵在那儿。
            strictLeave = true;
            if (settings)
            {
                // 球右键“设置”：不经过胶囊，直接球 → 面板。
                // 面板按“左下齿轮圆心 = 球心”摆位，整块面板绕这颗齿轮向上下左右展开；
                // 齿轮的屏幕坐标全程不动，只跟着角度转 —— 用户明确要求的几何关系。
                float gearX = GearHomeX;
                float gearY = PanelHeight - CapsuleHeight + GearHomeYInCapsule;
                Rectangle area = Screen.FromPoint(at).WorkingArea;
                int panelLeft = at.X - (int)Math.Round(gearX);
                int panelTop = at.Y - (int)Math.Round(gearY);
                // 球贴边（半个陷在屏幕外）时，齿轮钉在原位会让面板大半跑到屏幕外，
                // 这时候只能把面板夹回工作区：齿轮位置优先，夹不下才让步。
                panelLeft = Math.Max(area.Left, Math.Min(area.Right - PanelWidth, panelLeft));
                panelTop = Math.Max(area.Top, Math.Min(area.Bottom - PanelHeight, panelTop));
                panelRect = new Rectangle(panelLeft, panelTop, PanelWidth, PanelHeight);
                Bounds = panelRect;
                capsuleRect = new Rectangle(panelRect.X, panelRect.Bottom - CapsuleHeight,
                    CapsuleWidth, CapsuleHeight);
                dragHome = new PointF(gearX, gearY);
                ballOrigin = dragHome;
                ballGear = true;
                ballGearAngle = 210f + decoBase + gearSpin.Value + decoWheel;
                expandPanel = false;
                panelBall = true;
                panelExpand = true;
                expanding = true;
                slideOn = false;
                slidePinBall = false;
                enterFade.Value = 1f;
                windowAlpha = 1.0;
                ApplyWindowAlpha(1.0);
                open.Value = 1f;
                mode = Mode.PanelBall;
                ballMorph.Value = 1f;
                IntPtr handle = Handle;   // 先把句柄建出来，第一帧直接画球
                if (windowRegion != null) { windowRegion.Dispose(); windowRegion = null; }
                windowRegion = new Region(new Rectangle(0, 0, 1, 1));
                Region = windowRegion;
                Show();
                UpdateShape();
                Update();
                KeepAbove();
                ballMorph.Aim(0f, UiClock.NowMs, ReopenMs);
                Trace.Log("panel: gear expand " + panelRect);
                if (from != null && !from.IsDisposed) from.CloseBall();
                return;
            }
            expandPanel = false;
            GrowFrom(at, alpha, from != null && from.EdgeDocked, from != null);
            if (from != null && !from.IsDisposed) from.CloseBall();
        }

        // 托盘里的“退出”：真的退出进程（滤镜淡回去、窗口关掉）
        internal void Quit()
        {
            Trace.SetPhase("quit");
            if (ball != null && !ball.IsDisposed) { ball.CloseBall(); ball = null; }
            ExitApplication();
        }

        // 又有人双击了 exe（或点了通知区）：把已经在跑的这个窗口叫出来。
        // 球形态就原地长回胶囊；整个藏起来了从上次的位置长出来；本来就露着就只唤醒 + 置顶。
        void Recall()
        {
            if (closing) return;
            Trace.Log("recall mode=" + mode + " visible=" + Visible +
                      " ball=" + (ball != null && !ball.IsDisposed));
            if (mode == Mode.Balling || mode == Mode.PanelBall) return;   // 正在形变，别插一脚
            if (ball != null && !ball.IsDisposed)
            {
                Point at = ball.Center;
                float alpha = (float)ball.Opacity;
                bool edge = ball.EdgeDocked;
                expandPanel = false;
                pendingPopup = PopupKind.None;
                pendingPopupAt = -1;
                // 先长窗口再关球：第一帧必须和球完全重合，中间不留一帧空白
                GrowFrom(at, alpha, edge, true);
                ball.CloseBall();
                ball = null;
                return;
            }
            if (!Visible)
            {
                Point at;
                if (capsuleRect != Rectangle.Empty)
                    at = new Point(capsuleRect.Left + capsuleRect.Width / 2,
                        capsuleRect.Top + capsuleRect.Height / 2);
                else
                {
                    Rectangle area = Screen.PrimaryScreen.WorkingArea;
                    at = new Point(area.Left + area.Width / 2, area.Top + area.Height / 2);
                }
                expandPanel = false;
                pendingPopup = PopupKind.None;
                pendingPopupAt = -1;
                GrowFrom(at, 1f);
                return;
            }
            WakeWindow();
            KeepAbove();
            if (mode == Mode.Capsule)
            {
                Activate();
                Cursor = Cursors.SizeAll;
            }
        }

        void WakeWindow()
        {
            engaged = true;
            windowAlpha = 1.0;
            ApplyWindowAlpha(1.0);
        }

        void ClearCursorState()
        {
            pressing = false;
            pressMoved = false;
            moving = false;
            dragged = false;
            if (Capture) Capture = false;
        }

        // 落球点：只保证球本身还在屏幕上（用户要求球能拖到屏幕任何角落）。
        // 以前按胶囊半宽往里收 137px，球永远贴不到右边/上边——那正是用户说的
        // "拖不到屏幕右边和上面"。窗口挂出屏幕外无所谓：展开时 GrowFrom 会滑回来。
        Point ClampCenter(Point at)
        {
            Rectangle all = SystemInformation.VirtualScreen;
            int half = (int)(CapsuleHeight * 0.5f);
            int x = Math.Max(all.Left + half, Math.Min(at.X, all.Right - half));
            int y = Math.Max(all.Top + half, Math.Min(at.Y, all.Bottom - half));
            return new Point(x, y);
        }

        // ---- 形态切 ----------------------------------------------------------

        Rectangle PanelRectFor(Rectangle capsule)
        {
            int w = PanelWidth;
            int h = PanelHeight;
            Rectangle area = Screen.FromPoint(
                new Point(capsule.Left + capsule.Width / 2, capsule.Top + capsule.Height / 2)).WorkingArea;
            int x = capsule.Left;
            int y = capsule.Bottom - h;
            if (y < area.Top) y = area.Top;
            if (x + w > area.Right) x = area.Right - w;
            if (x < area.Left) x = area.Left;
            if (y + h > area.Bottom) y = area.Bottom - h;
            return new Rectangle(x, y, w, h);
        }

        // 展开后真正要露出来的那块（设置面板或亮度胶囊）是从胶囊身上长出来的：
        // 面板以胶囊底边为基线往上长、左边贴着胶囊左边，所以贴到屏幕边缘时它必然有
        // 一截被板边挡住。用户要的是"边展开边把窗口滑进来"，于是这里算出离原地最近、
        // 且展开后整块都落在工作区里的胶囊矩形——水平、垂直两个方向都修，
        // 长错了方向就把窗口往左/下挪（那是用户点名要的两个方向）。
        // 注意高度要按"这次展开的是面板还是亮度胶囊"来取：悬停展开出来的只是一条
        // 42px 高的胶囊，不该为了它把窗口往下拽 232px。
        Rectangle FitCapsuleForPanel(Rectangle capsule, Rectangle area)
        {
            return FitCapsuleOnScreen(capsule, area, expandPanel);
        }

        // 把胶囊挪到"最近的、能整块开出面板（或只开胶囊）的位置"。
        // 面板的锚点永远是胶囊的底左角（左边对齐、底边对齐、往上长），所以只要
        // 胶囊位能开下面板，面板就一定全在工作区里，锚点也不会跟胶囊错开。
        Rectangle FitCapsuleOnScreen(Rectangle capsule, Rectangle area, bool panel)
        {
            int w = panel ? PanelWidth : capsule.Width;
            int h = panel ? PanelHeight : capsule.Height;
            int dx = 0;
            int dy = 0;
            // 水平：面板左边贴胶囊左边往右长，右边先出界就往左挪，左边再出界就贴左边
            if (capsule.Left + w > area.Right) dx = area.Right - (capsule.Left + w);
            if (capsule.Left + dx < area.Left) dx = area.Left - capsule.Left;
            // 垂直：面板底边对齐胶囊底边往上长；上面出界就往下挪，下面再出界就贴底边
            if (capsule.Bottom - h < area.Top) dy = area.Top - (capsule.Bottom - h);
            if (capsule.Bottom + dy > area.Bottom) dy = area.Bottom - capsule.Bottom;
            return new Rectangle(capsule.X + dx, capsule.Y + dy, capsule.Width, capsule.Height);
        }

        // 拟合过的胶囊位对应的面板矩形：左边、底边对齐，往上往右长满
        Rectangle RectForFitted(Rectangle capsule)
        {
            return new Rectangle(capsule.Left, capsule.Bottom - PanelHeight,
                PanelWidth, PanelHeight);
        }

        // 面板长/缩的同一帧里顺带挪窗口：t 直接用 open.Value（它自己就是 OutCubic），
        // 所以"长大"和"挪走"是同一条曲线的一体动作，不会长完了再瞬移一下。
        void SlideWindow(float t)
        {
            if (!slideOn) return;
            if (WindowState != FormWindowState.Normal) return;
            int x = (int)Math.Round(Ease.Lerp(slideFrom.X, slideTo.X, t));
            int y = (int)Math.Round(Ease.Lerp(slideFrom.Y, slideTo.Y, t));
            int dx = x - Left;
            int dy = y - Top;
            if (dx == 0 && dy == 0) return;
            // 球源那条路：球是画在客户区里的，窗口挪多少就把球心反着补多少，
            // 屏幕上那颗球才会钉在松手的地方，滑过去的是外壳
            if (slidePinBall) ballOrigin = new PointF(ballOrigin.X - dx, ballOrigin.Y - dy);
            Location = new Point(x, y);
        }

        void OpenPanel()
        {
            if (mode != Mode.Capsule || closing) return;
            // 这里是“点胶囊”展开的，不是从球展开的：恢复正常的离开宽限
            strictLeave = false;
            capsuleRect = Bounds;
            // 起点要在窗口换尺寸之前取：这时 Capsule() 算出来的就是屏幕上那颗滑块
            CaptureGearFrom();
            Rectangle area = Screen.FromRectangle(capsuleRect).WorkingArea;
            // 先算"最近的能整块开出面板的胶囊位"：贴着屏幕边/半挂在屏外时，
            // 展开得同时把整块面板挪回屏内，而不是把面板硬夹到板边（那样锚点
            // 会跟胶囊错开，看起来就是展开的瞬间跳了一下）
            Rectangle fitted = FitCapsuleOnScreen(capsuleRect, area, true);
            panelRect = RectForFitted(fitted);
            mode = Mode.Growing;
            btnReady = false;
            // 窗口一次性长到最终尺寸，动画只改"露出来的那块"：逐帧 SetWindowPos
            // 会让每次重绘都重排窗口，展开就是一顿一顿的
            // 起点让可见体（永远贴窗口底边）正好压在原来那颗胶囊上，终点是面板位；
            // 只挪不缩放，所以第一帧和最后一帧都是无缝的
            slideFrom = new Point(capsuleRect.X, capsuleRect.Bottom - panelRect.Height);
            slideTo = panelRect.Location;
            slideOn = slideFrom != slideTo;
            slidePinBall = false;
            Bounds = new Rectangle(slideFrom, panelRect.Size);
            open.Aim(1f, UiClock.NowMs, OpenMs);
            UpdateShape();
            Redraw();
            Update();
            Trace.Log("panel open " + panelRect.Width + "x" + panelRect.Height +
                      " at " + panelRect.X + "," + panelRect.Y +
                      (slideOn ? " slide " + slideFrom + " -> " + slideTo : ""));
        }

        void ClosePanel()
        {
            if (mode != Mode.Panel) return;
            ClosePopups();
            // 从托盘叫出来又马上被收掉：排队里的弹窗就别再冒出来了
            pendingPopup = PopupKind.None;
            pendingPopupAt = -1;
            mode = Mode.Shrinking;
            // 收起是展开的倒放：起点（v=0 那一端）还是胶囊里那颗滑块
            CaptureGearFrom();
            // 面板收起的锚点是它自己的底左角，只要面板整块在屏内，收出来的
            // 胶囊就一定也在屏内，所以这条路上不需要再挪窗口
            capsuleRect = new Rectangle(Location.X, Bounds.Bottom - CapsuleHeight,
                CapsuleWidth, CapsuleHeight);
            slideOn = false;
            slidePinBall = false;
            open.Aim(0f, UiClock.NowMs, CloseMs);
            Trace.Log("panel close");
            Redraw();
        }

        void FinishShrink()
        {
            mode = Mode.Capsule;
            btnReady = false;
            Bounds = capsuleRect;
            // 面板收起时齿轮可能停在 720°（视觉上等于 0°）。归零后下次展开
            // 靠近还能重新转两圈；不归零的话第二次展开会“靠近但不动”。
            gearSpin.Value = 0f;
            pivotHot = 0f;
            UpdateShape();
            if (!Probe) MemTrim.Now();
            engaged = true;
            windowAlpha = 1.0;
            ApplyWindowAlpha(1.0);
            Redraw();
            // 面板是“退出/关闭”按下来的：收完接着收窗口（缩球）
            if (dismissWanted)
            {
                dismissWanted = false;
                CollapseToBall();
            }
        }

        // body 再往外 1px 的那圈轮廓，用来当窗口区域（region 边缘不能落在客户区里面）
        RectangleF OuterLoop()
        {
            RectangleF r = BodyRect;
            return new RectangleF(r.X - 1f, r.Y - 1f, r.Width + 2f, r.Height + 2f);
        }

        // 弹窗和面板之间那道缝的"底"。两块板都是圆角的，并排留缝时两个圆弧之间
        // 必然空出一道月牙形的洞，背后是亮窗口时就是用户一直在说的"展开时的亮白边"。
        // 垫片窗比缝大一圈：左边压在面板底下、右边压在弹窗底下，只把两个圆弧中间
        // 那一小块露出来——于是缝是一条实心的暗槽，两块板的圆角一个都不用削。
        SeamForm seam;

        // 只有弹窗静止贴住面板时才铺垫片。展开/收起/翻转过程中两块板是叠着的，
        // 这时候铺上去反而会露出垫片的边。
        void SyncSeam()
        {
            FloatForm f = ActivePopup();
            bool want = f != null && !f.IsDisposed && f.Visible && !f.Retracting && !f.Flipping &&
                        f.Side != 0 && f.Reveal >= 0.999f;
            Rectangle p = Bounds;
            Rectangle q = want ? f.Bounds : Rectangle.Empty;
            int gap = 0;
            if (want)
            {
                gap = f.Side > 0 ? q.Left - p.Right : p.Left - q.Right;
                if (gap < 1) want = false;
            }
            // 垫片要盖住"两个圆角之间的月牙"，所以往两边各多伸出去一块：
            // 面板那侧必须够它的实际圆角（BodyRadius+1 有 33px，比弹窗的 22px 大得多），
            // 少伸 1px 圆角上就会留一道细的透光边。
            int r = (int)Math.Ceiling(BodyRadius) + 3;
            int y = want ? Math.Max(p.Top, q.Top) : 0;
            int h = want ? Math.Min(p.Bottom, q.Bottom) - y : 0;
            if (h < 4) want = false;
            if (!want)
            {
                if (seam != null && seam.Visible)
                {
                    seam.Visible = false;
                    Trace.Log("seam off");
                }
                return;
            }
            if (seam == null) seam = new SeamForm();
            RectangleF outer = OuterLoop();
            RectangleF panelOuter = new RectangleF(
                p.X + outer.X, p.Y + outer.Y, outer.Width, outer.Height);
            int x = f.Side > 0 ? p.Right - r : q.Right - r;
            int w = gap + r * 2 + 2;
            if (!seam.Visible)
                Trace.Log("seam on " + x + "," + y + " " + w + "x" + h + " panel=" + rect(p) + " popup=" + rect(q));
            seam.Place(x, y, w, h, panelOuter, BodyRadius + 1f, q, f.RevealRadius, f.Handle);
        }

        static string rect(Rectangle r)
        {
            return r.X + "," + r.Y + " " + r.Width + "x" + r.Height;
        }

        // 动画只动可见区域：窗口本身已经是最终尺寸，这里只把区域往上长
        // 不再逐帧 Bounds / 重建两次区域。区域变大后由系统按 OnPaintBackground
        // 先铺底色、下一帧再画内容；这里同步 Update 会让每帧画两遍（实测 6ms/帧）。
        void ApplyMorph()
        {
            UpdateShape();
            Redraw();
        }

        // 系统给无边框窗口补的 5px 高度：胶囊态把高度锁死，免得显隐几次越变越高
        protected override void SetBoundsCore(int x, int y, int width, int height, BoundsSpecified specified)
        {
            if (mode == Mode.Capsule) height = CapsuleHeight;
            base.SetBoundsCore(x, y, width, height, specified);
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible) FitCapsule();
        }

        void FitCapsule()
        {
            if (mode != Mode.Capsule) return;
            int w = CapsuleWidth, h = CapsuleHeight;
            if (ClientSize.Width != w || ClientSize.Height != h) ClientSize = new Size(w, h);
        }

        void UpdateShape()
        {
            if (!IsHandleCreated) return;
            int w = ClientSize.Width, h = ClientSize.Height;
            if (w < 8 || h < 8) return;
            GraphicsPath path;
            if (mode == Mode.PanelBall) path = Ink.Round(PanelBallBox(), PanelBallRadius());
            else if (mode == Mode.Balling) path = Ink.Round(BallBox(), BallRadius());
            // 区域外扩 1px：region 是像素硬裁的，用内缩 0.5px 的 body 轮廓当区域，
            // 窗口最外那一列就整个落在区域外、一个像素都不画——背后是亮窗口时，
            // 那一列就是用户嘴里"展开时的亮白边"。外扩后由 PaintBody 的外扩铺底盖满。
            else path = Ink.Round(OuterLoop(), BodyRadius + 1f);
            using (path)
            {
                Region next = new Region(path);
                Region previous = windowRegion;
                windowRegion = next;
                // 先标脏再换区域，让区域变化触发的同步重画直接用底色铺新边缘
                lastSelfPaint = UiClock.NowMs;
                Redraw();
                Region = next;
                if (previous != null) previous.Dispose();
            }
        }

        // 条缩成球：高度不变（球的大小就是胶囊高），宽度收到跟高度一样。
        // 收球的位置以胶囊「左侧半圆」的圆心为准：那个半圆的圆心就是 (h/2, h/2)，
        // 球从这里长出来/收回去，看起来就是左边那半圆变成了球，而不是窗口中心凭空冒一颗。
        // 从球展开时反过来：第一帧的圆心必须正好压在还在屏上的球上（enterHome）
        PointF BallHome()
        {
            // 拖着胶囊走的那一段：球心就钉在按下去的那个点上，于是球永远在光标下面
            if (dragBall) return dragHome;
            if (expanding && enterCustomHome)
            {
                // 球心＝那一端半圆的圆心。第一帧要正好压在屏幕上那颗球上（enterHome），
                // 所以从 enterHome 平滑挪过去：正常贴边展开时两个点本来就重合，
                // 只有在屏幕边缘被夹过的时候才会挪这一小段，不会跳。
                PointF target = HomePoint();
                // 跟着窗口滑动用的同一根进度走，屏幕上那颗球才一直钉在松手的地方
                // （窗口滑多快、球就补多快，两边不同步就会看见球在壳上飘）
                float e = growSlide
                    ? Ease.Smooth(Ease.Clamp01(growSlideAnim.Value))
                    : Ease.Smooth(Ease.Clamp01(1f - ballMorph.Value));
                return new PointF(Ease.Lerp(enterHome.X, target.X, e),
                    Ease.Lerp(enterHome.Y, target.Y, e));
            }
            return HomePoint();
        }

        // 球在窗口里的“老家”：左半边是左端半圆圆心，右半边是右端半圆圆心。
        // 胶囊在这两端之间长出来/收回去，球永远贴着自己那一端的边，不会跑到中间。
        PointF HomePoint()
        {
            float half = CapsuleHeight / 2f;
            if (growFromLeft) return new PointF(half, half);
            if (!RightSide()) return new PointF(half, half);
            float w = Math.Max(CapsuleHeight, ClientSize.Width);
            return new PointF(w - half, half);
        }

        // 窗口靠屏幕右半边：球和胶囊都从右端半圆开始长/收（镜像）
        bool RightSide()
        {
            Rectangle box = WindowBox;
            Rectangle area = Screen.FromRectangle(box).WorkingArea;
            return box.Left + box.Width / 2 >= area.Left + area.Width / 2;
        }

        Point BallCenterOnScreen()
        {
            PointF home = BallHome();
            Rectangle box = WindowBox;
            return new Point(box.Left + (int)Math.Round(home.X),
                box.Top + (int)Math.Round(home.Y));
        }

        // 胶囊那一块的中心（屏幕坐标）：设置面板缩球时球就落在这里
        Point CapsuleCenterOnScreen()
        {
            Rectangle r = capsuleRect;
            if (r.Width <= 0 || r.Height <= 0) r = WindowBox;
            return new Point(r.Left + r.Width / 2, r.Top + r.Height / 2);
        }

        PointF CapsuleCenterLocal()
        {
            Point c = CapsuleCenterOnScreen();
            return new PointF(c.X - Left, c.Y - Top);
        }

        // 球心在窗口里的位置：贴边收起时是胶囊中心；齿轮拖着走时是当初按下的那个点。
        PointF BallOrigin
        {
            get
            {
                if (ballGear) return ballOrigin;
                return CapsuleCenterLocal();
            }
        }

        // 设置面板 → 球：矩形从整块面板一路收到胶囊中心那个圆
        RectangleF PanelBallBox()
        {
            float t = Ease.Smooth(ballMorph.Value);
            float d = CapsuleHeight;
            PointF c = BallOrigin;
            RectangleF full = new RectangleF(0f, 0f, ClientSize.Width, ClientSize.Height);
            return new RectangleF(
                Ease.Lerp(full.Left, c.X - d / 2f, t),
                Ease.Lerp(full.Top, c.Y - d / 2f, t),
                Ease.Lerp(full.Width, d, t),
                Ease.Lerp(full.Height, d, t));
        }

        float PanelBallRadius()
        {
            float t = Ease.Smooth(ballMorph.Value);
            // 起点必须是面板真实的圆角像素值（dip 要乘 F）。以前漏了 F：t=0 时给的是
            // 26px，而面板实际是 32.5px，于是形变最后一帧圆角才"忽然"变成正常大小。
            return Ease.Lerp(F * PanelCorner, CapsuleHeight / 2f, t);
        }

        // 最小化时 Bounds 是 (-32000,-32000)，几何一律以胶囊矩形兜底
        Rectangle WindowBox
        {
            get { return WindowState == FormWindowState.Normal ? Bounds : capsuleRect; }
        }

        // 展开时窗口里那颗球的方块：第一帧必须正好压在屏幕上那颗球上，之后一边变宽
        // 一边滑进窗口，最后正好是整块胶囊。
        // 贴边收起的球有半个在屏幕外，所以起点允许是负坐标（由窗口 Region 裁掉）：
        // 以前固定从 (0,0) 长起，会把陷进去的那半个球“补”回来，看起来就是球先
        // 突然胖一圈，再从中缝里飞出一截滑块——用户要的“从中间拉开”正是这里。
        RectangleF EnterRect()
        {
            float e = Ease.Clamp01(1f - ballMorph.Value);
            float d = CapsuleHeight;
            float tw = Math.Max(1f, ClientSize.Width), th = Math.Max(1f, ClientSize.Height);
            PointF home = BallHome();
            return new RectangleF(
                Ease.Lerp(home.X - d / 2f, 0f, e),
                Ease.Lerp(home.Y - d / 2f, 0f, e),
                Ease.Lerp(d, tw, e),
                Ease.Lerp(d, th, e));
        }

        RectangleF BallBox()
        {
            if (expanding) return EnterRect();
            float t = Ease.Smooth(ballMorph.Value);
            float d = CapsuleHeight;
            float w = Ease.Lerp(CapsuleWidth, d, t);
            PointF home = BallHome();
            // 收球时左端钉住、右端一路收回左半圆：整条胶囊是「卷进左边那个圆」的，
            // 所以球最后落在 home 上时，盒子左边缘刚好是 0，不会被窗口裁掉一半。
            float left = Ease.Lerp(0f, home.X - d / 2f, t);
            float top = Ease.Lerp(0f, home.Y - d / 2f, t);
            return new RectangleF(left, top, w, d);
        }

        float BallRadius()
        {
            RectangleF box = BallBox();
            return Math.Min(box.Width, box.Height) / 2f;
        }

        // ---- 滤镜 ------------------------------------------------------------

        void AdvanceFilter(double dt)
        {
            if (filterAlpha == filterTarget) return;

            double step = filterSpeed * dt;
            if (step <= 0.0) filterAlpha = filterTarget;
            else if (filterAlpha < filterTarget) filterAlpha = Math.Min(filterTarget, filterAlpha + step);
            else filterAlpha = Math.Max(filterTarget, filterAlpha - step);

            if (filterTarget <= 0.0005 && filterAlpha < 0.0005) filterAlpha = 0.0;
            PushFilter();
        }

        // 用户浓度 × 屏闪追加浓度，乘法叠加。用户拉 0 时整条链必须归零，
        // 所以额外那部分按 filterAlpha/5% 渐入，滑条一关就不会残留一层黑。
        // 屏闪采样要避开的区域：自己的胶囊/面板、三个弹窗、悬浮球、关闭区，全部并起来
        Rectangle ExcludeForFlash()
        {
            if (WindowState == FormWindowState.Minimized) return Rectangle.Empty;
            Rectangle r = Visible ? Bounds : Rectangle.Empty;
            r = Union(r, custom);
            r = Union(r, help);
            r = Union(r, other);
            if (ball != null && ball.IsHandleCreated && ball.Visible && ball.Opacity > 0.05)
            {
                // 拖球时球在动，排除框跟着每帧挪；采样到出图之间还有 30~40ms 的延迟，
                // 拖得快时球底下会扫过残留的压暗格子，看上去就是“球在频繁变暗”。
                // 拖拽期间把排除框按球半径再放大一圈，给它留出提前量。
                Rectangle bb = ball.Bounds;
                if (dragBall || ball.Dragging)
                {
                    int pad = Math.Max(bb.Width, bb.Height) / 2 + UiScale.Px(14f);
                    bb.Inflate(pad, pad);
                    r = Rectangle.Union(r, bb);
                }
                r = Rectangle.Union(r, ball.Bounds);
            }
            if (zone != null && zone.IsHandleCreated && zone.Visible)
                r = Rectangle.Union(r, zone.Bounds);
            return r;
        }

        static Rectangle Union(Rectangle r, FloatForm form)
        {
            if (form == null || form.IsDisposed || !form.Visible || form.Reveal < 0.02f) return r;
            return r.IsEmpty ? form.Bounds : Rectangle.Union(r, form.Bounds);
        }

        void PushFilter()
        {
            // 整屏遮罩只跟用户设定的浓度走。自适应屏闪判出的那点额外压暗全部交给
            // ScreenFlash 自己的图层按格子去画，绝不折进这一层：
            // 以前这里写的是 total = 1-(1-filterAlpha)*(1-flashExtra)，于是屏幕上
            // 只要判出一点闪烁，**整个屏幕**的遮罩就一起加浓，静下来再慢慢退回——
            // 用户看到的就是“屏幕频繁变暗、又慢慢亮回来”。更糟的是采样要挖掉自家
            // 窗口（Exclude），开/关面板、弹窗生长时那个矩形每帧都在变，检测跟着抖，
            // 整屏遮罩就跟着一暗一暗地抽。
            overlayAlpha = filterAlpha;
            overlay.SetAlpha(filterAlpha);
        }

        // 自适应滤镜跟着浓度滑块走：滑块百分比就是浓度，0 关闭。
        // 这一层自己采样、自己落屏，整屏遮罩只跟用户浓度走，绝不把追加量折进去。
        void UpdateFlash(double dt)
        {
            if (flash == null) return;
            // 不再把自家窗口挖出采样/输出：以前那块洞会让面板周围留一圈没被自适应压暗的
            // 亮边，窗口一动边也跟着动，看着像“面板边上有一圈光”。屏闪图层自身的压暗量
            // 在 Shade 采样时已经按 (1 - α) 反解回原始亮度，所以采到自家窗口也不会越压越黑。
            flash.Exclude = Rectangle.Empty;
            flash.Configure(Prefs.Flash / 100.0, overlayAlpha, flash.Exclude, Prefs.DensityValue);

            if (Diagnostics && (++diagTicks % 60) == 0)
            {
                Trace.Log("probe " + ScreenFlash.LastStats +
                          " frames=" + ScreenFlash.Frames);
                Trace.Log("state mode=" + mode + " near=" + thumbNear.ToString("0.00") +
                          " scale=" + thumbScale.Value.ToString("0.00") +
                          " cursor=" + PointToClient(Cursor.Position) + " bounds=" + Bounds +
                          " visible=" + Visible + " alpha=" + overlayAlpha.ToString("0.00"));
            }

            if (FlashLog && (++flashLogTicks % 5) == 0)
                Trace.Log("fx conc=" + (Prefs.Flash / 100.0).ToString("0.000") +
                          " density=" + Prefs.DensityValue.ToString("0.0") +
                          " total=" + overlayAlpha.ToString("0.000") +
                          " " + ScreenFlash.LastStats);
            if (Math.Abs(filterAlpha - overlayAlpha) < 0.0005) return;
            PushFilter();
        }

        // 让滤镜在 ms 毫秒内线性跑 target ~1）
        void SetFilterTarget(double target, int ms)
        {
            filterTarget = Math.Max(0.0, Math.Min(1.0, target));
            double distance = Math.Abs(filterTarget - filterAlpha);
            if (ms <= 0 || distance < 0.0005)
            {
                filterSpeed = 0.0;
                filterAlpha = filterTarget;
                PushFilter();
                return;
            }
            filterSpeed = distance / ms;
        }

        void ReengageFilter()
        {
            if (closing) return;
            bool wasYielded = filterYielded;
            filterYielded = false;
            SetFilterTarget(Prefs.Opacity / 100.0, 0);
            if (wasYielded) Trace.Log("filter restored " + Prefs.Opacity + "%");
        }

        // “其他设置”里改不透明度上限：当前浓度要是已经越界就跟着压回去，
        // 面板上那条滑条的焦点/显示值也一起夹住，不然滑条会停在界外。
        internal void OnOpacityCapChanged()
        {
            if (Prefs.Opacity > Prefs.Cap) Prefs.Opacity = Prefs.Cap;
            opacityFocus = Math.Max(0f, Math.Min(Prefs.Cap, opacityFocus));
            opacityShow = Math.Max(0f, Math.Min(Prefs.Cap, opacityShow));
            ReengageFilter();
            ScheduleSave();
            Redraw();
        }

        void OnBrightnessKey()
        {
            if (closing || filterYielded || filterAlpha <= 0.0005) return;
            filterYielded = true;
            SetFilterTarget(0.0, FilterYieldMs);
            Trace.Log("brightness key -> filter yield " + FilterYieldMs + "ms");
        }

        // ---- 窗口透明 --------------------------------------------------------

        // 光标离开窗口就收，不再先淡到透明：0.3 秒后直接化成悬浮球（设置窗也一样），
        // 只有把“悬浮球”关掉时才退回任务栏。distance 还是按窗口外沿算，
        // 鼠标在边上扫来扫去不会反复触发，因为离开计时会被重置。
        void UpdateWindowAlpha(double dt)
        {
            if (mode == Mode.PanelBall)
            {
                ApplyWindowAlpha(1.0);
                return;
            }

            double distance = moving || dragged || NoHide ? 0.0 : DistanceToWindow(UiProbe.Screen(this));
            // 展开/收起的过程不淡；设置面板和额外窗口开着时也不淡（不然设置没法调）
            if (mode == Mode.Growing || mode == Mode.Shrinking) distance = 0.0;
            else if (mode == Mode.Panel && (custom != null || help != null || other != null)) distance = 0.0;
            // 额外窗口刚关：光标多半还停在弹窗那边，离设置面板有一两百像素。
            // 这里给 PopupGraceMs 的宽限，让人走回来；光标一回到面板上就立刻取消。
            else if (mode == Mode.Panel && popupClosedAt >= 0 &&
                     UiClock.NowMs - popupClosedAt < PopupGraceMs) distance = 0.0;

            if (distance <= LeavePx)
            {
                awayAt = -1;
                popupClosedAt = -1;
                engaged = true;
                windowAlpha = 1.0;
            }
            else if (engaged)
            {
                long now = UiClock.NowMs;
                // 刚展开的那一下先别收：给用户一点时间把鼠标挪进来。
                // 从球展开的那种窗例外——用户要的是“鼠标一离开就立刻收回”，
                // 它有 engaged 兜底（展开第一帧光标就在窗上），不会自己收掉。
                if (!strictLeave && ballCoolUntil >= 0 && now < ballCoolUntil)
                {
                    awayAt = -1;
                    windowAlpha = 1.0;
                }
                else if (awayAt < 0)
                {
                    awayAt = now;
                }
                else if (now - awayAt >= (strictLeave ? 0 : AwayGraceMs))
                {
                    awayAt = -1;
                    CollapseToBall();
                    return;
                }
            }
            else
            {
                awayAt = -1;
                windowAlpha = 1.0;
            }

            ApplyWindowAlpha(windowAlpha);
        }

        // 光标离开后自己收起来：贴边就化成球没入侧边，不贴边也化成球留在原地，
        // 不再走“淡到全透明再藏起来”那条路。
        void CollapseToBall()
        {
            if (closing || !Visible) return;
            if (mode == Mode.Balling || mode == Mode.PanelBall) return;
            popupClosedAt = -1;
            // 收完这一程，“从球展开”的严格模式就结束了：下次点胶囊展开要按老规矩宽限
            strictLeave = false;
            if (mode == Mode.Growing || mode == Mode.Shrinking)
            {
                dismissWanted = true;
                return;
            }
            if (mode == Mode.Panel)
            {
                if (!TryStartPanelBall()) HideWindow();
                return;
            }
            if (mode != Mode.Capsule) return;
            if (!TryStartBall()) HideWindow();
        }

        void ApplyWindowAlpha(double value)
        {
            value = Math.Max(0.0, Math.Min(1.0, value));
            if (Math.Abs(windowAlpha - value) < 0.004) return;
            bool shown = value > 0.001;
            if (shown != (windowAlpha > 0.001)) Trace.Log(shown ? "window shown 100%" : "window hidden 0%");
            // 淡入淡出是一帧一改 alpha 的：留个痕，方便对着日志看“变暗”到底是不是自己在淡。
            if (opacityLog < 300)
            {
                opacityLog++;
                Trace.Log("opacity " + windowAlpha.ToString("0.00") + " -> " + value.ToString("0.00") +
                          " engaged=" + engaged + " away=" + (awayAt < 0 ? -1 : UiClock.NowMs - awayAt));
            }
            windowAlpha = value;
            // 分层窗的透明度是提交时乘进每个像素的 alpha 的：改完得重新提交一帧。
            // 不能改 Opacity——那会让系统调 SetLayeredWindowAttributes，把已经
            // 提交好的图层整个冲掉。
            if (layerOn)
            {
                Redraw();
                return;
            }
            Opacity = value;
        }

        void ResetWindowAlpha()
        {
            engaged = false;
            awayAt = -1;
            popupClosedAt = -1;
            ApplyWindowAlpha(1.0);
        }

        // ----  ---------------------------------------------------------------

        int OpacityValue
        {
            get { return Prefs.Opacity; }
            set
            {
                int next = Math.Max(0, Math.Min(Prefs.Cap, value));
                opacityFocus = opacityShow = next;
                if (next == Prefs.Opacity) { Redraw(); return; }
                Prefs.Opacity = next;
                KeepAbove();
                ReengageFilter();
                ScheduleSave();
                Redraw();
            }
        }

        // 滚轮/拖动只改这两个 focus 的浮点值，显示值每帧追过去。
        // 这样滚一格是平滑滑过去，而不是拇指瞬间跳 4%/8%。
        bool StepSliders(double dt)
        {
            bool dirty = false;
            dirty |= Ease.Follow(ref opacityShow, opacityFocus, dt, 60.0);
            // 显示值只要还在动就要重画；不能等百分比整数变化，否则滚轮会一格一格跳
            dirty |= Math.Abs(opacityShow - opacityFocus) > 0.01f;
            int op = (int)Math.Round(opacityShow);
            if (op < 0) op = 0;
            if (op > Prefs.Cap) op = Prefs.Cap;
            if (op != Prefs.Opacity)
            {
                Prefs.Opacity = op;
                KeepAbove();
                ReengageFilter();
                ScheduleSave();
                dirty = true;
            }

            dirty |= Ease.Follow(ref flashShow, flashFocus, dt, 60.0);
            dirty |= Math.Abs(flashShow - flashFocus) > 0.01f;
            int flashPercent = (int)Math.Round(flashShow);
            if (flashPercent < 0) flashPercent = 0;
            if (flashPercent > 100) flashPercent = 100;
            if (flashPercent != Prefs.Flash)
            {
                Prefs.Flash = flashPercent;
                ReengageFilter();
                ScheduleSave();
                dirty = true;
            }

            dirty |= Ease.Follow(ref wheelSensShow, wheelSensFocus, dt, 60.0);
            dirty |= Math.Abs(wheelSensShow - wheelSensFocus) > 0.001f;
            // 灵敏度只保留一位小数：滚轮本来就是 0.1 一档，存连续值只会让 ini 一直重写
            float sens = (float)Math.Round(wheelSensShow * 10f) / 10f;
            sens = Math.Max(MinSens, Math.Min(MaxSens, sens));
            if (Math.Abs(sens - Prefs.Sens) > 0.001f)
            {
                Prefs.Sens = sens;
                ScheduleSave();
                dirty = true;
            }
            return dirty;
        }

        // 面板拖动是即时的：focus 和显示值一起落到指针位置。
        void SetFlash(float value)
        {
            float next = Math.Max(0f, Math.Min(100f, value));
            flashFocus = flashShow = next;
            int percent = (int)Math.Round(next);
            if (percent == Prefs.Flash) { Redraw(); return; }
            Prefs.Flash = percent;
            ReengageFilter();
            ScheduleSave();
            Redraw();
        }

        void SetWheelSens(float value)
        {
            float next = Math.Max(MinSens, Math.Min(MaxSens, value));
            wheelSensFocus = wheelSensShow = next;
            float sens = (float)Math.Round(next * 10f) / 10f;
            if (Math.Abs(sens - Prefs.Sens) < 0.001f) { Redraw(); return; }
            Prefs.Sens = sens;
            ScheduleSave();
            Redraw();
        }

        int WheelStep
        {
            // 基础步长 8%/格：sens=1.0 时滚一格浓度变 8%，0.5~2 的倍率给出 4%~16%
            get { return Math.Max(1, (int)Math.Round(8f * Prefs.Sens)); }
        }

        // 滚轮方向：默认和亮度调节一致（向上滚 = 数值变小），
        // “其他设置”里的“滚轮调节反转”再整体取反一次。
        internal static int WheelSign(int delta)
        {
            int sign = delta < 0 ? 1 : -1;
            return Prefs.WheelReverse ? -sign : sign;
        }

        // 第 1 条滑条是 0~100%；第 2 条是 0.5~2.0 的灵敏度，画之前都换成 0~1 的比例
        static float Ratio(float percent) { return Ease.Clamp01(percent / 100f); }
        static float SensRatio(float sens) { return Ease.Clamp01((sens - MinSens) / (MaxSens - MinSens)); }

        void StepOpacity(int delta)
        {
            int step = WheelStep;
            // 旧版手感：向上滚变亮（降低遮罩不透明度），向下滚变暗；只推焦点
            float next = opacityFocus + WheelSign(delta) * step;
            opacityFocus = Math.Max(0f, Math.Min(Prefs.Cap, next));
            ResetWindowAlpha();
            Trace.Log("wheel opacity " + ((int)Math.Round(opacityFocus)) + "% step " + step);
        }

        // ---- 绘制 --------------------------------------------------------------

        // 整窗都在 OnPaint 里画，交给系统擦背景只会多一帧白光
        // 但区域变形的窗口必须有人先铺底色：系统默认白刷一闪就 边缘闪白"
        // 这里只做一次纯色填充（0.05ms），比整窗重画便宜得多
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            e.Graphics.Clear(Skin.BodyBottom);
        }

        // ---- 逐像素 alpha 呈现（UpdateLayeredWindow）----------------------------
        // "展开窗口时整窗一帧一帧发暗"的真凶：SetWindowRgn 一长大，窗口表面上新露
        // 出来的那条带子还没人画过，DWM 只能先拿空的去合成一帧（面板底色是深灰，
        // 看着就是发暗），等下一次 WM_PAINT 才补上。
        // 改法跟 Rust 版「光标工坊」一样：整窗画进一张 32 位 DIB，再一次性提交。
        // 形状来自 alpha 通道；区域长大时露出来的是"这一帧已经存在的透明像素"，
        // 没有先露后画，那一帧暗带就不存在了。
        bool layerOn;         // WS_EX_LAYERED 已挂上、DIB 在用
        bool directPaint;     // DrawToBitmap：面板快照必须还能走老路
        bool layerPainting;   // 当前这次 PaintBody 画进的是 DIB
        IntPtr layerDc, layerDib, layerBits, layerOld;
        Bitmap layerImage;
        Graphics layerGfx;
        int layerW, layerH;
        byte[] alphaBuf;

        const int GWL_EXSTYLE = -20;
        const int WS_EX_LAYERED = 0x00080000;
        const int ULW_ALPHA = 2;

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct BlendFunction
        {
            public byte op, flags, alpha, format;
        }

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dst, ref Point dstPos,
            ref Size size, IntPtr src, ref Point srcPos, int key,
            ref BlendFunction blend, int flags);
        [DllImport("user32.dll")]
        static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("user32.dll")]
        static extern int SetWindowLong(IntPtr hwnd, int index, int value);
        protected override void OnPaint(PaintEventArgs e)
        {
            if (directPaint) { PaintBody(e.Graphics); return; }
            if (RenderLayer()) return;
            PaintBody(e.Graphics);
        }

        // 分层窗只能自己驱动整帧：提交过一次 ULW 之后，WinForms 就不再为这个窗口派发
        // OnPaint（WM_PAINT 照样进 WndProc，但 OnPaint 一次都不来），面板于是停在
        // 上一层留下的旧画面上。所以每一帧都走这里：画进 DIB，再一次性提交。
        bool RenderLayer()
        {
            if (directPaint || layerPainting) return false;
            if (!LayerBegin()) return false;
            layerPainting = true;
            try
            {
                layerGfx.Clear(Color.Transparent);
                PaintBody(layerGfx);
            }
            finally { layerPainting = false; }
            return LayerCommit();
        }

        // 该重画了：能提交分层帧就直接提交，否则退回窗口 DC 的常规重绘
        void Redraw()
        {
            if (!RenderLayer()) Invalidate();
        }


        bool LayerBegin()
        {
            if (!IsHandleCreated) return false;
            Size s = ClientSize;
            if (s.Width < 8 || s.Height < 8) return false;
            if (layerOn && layerW == s.Width && layerH == s.Height) return true;
            if (!layerOn)
            {
                int ex = GetWindowLong(Handle, GWL_EXSTYLE);
                if ((ex & WS_EX_LAYERED) == 0) SetWindowLong(Handle, GWL_EXSTYLE, ex | WS_EX_LAYERED);
            }
            LayerFree();
            IntPtr screen = Gdi.GetDC(IntPtr.Zero);
            layerDc = Gdi.CreateCompatibleDC(screen);
            Gdi.ReleaseDC(IntPtr.Zero, screen);
            if (layerDc != IntPtr.Zero)
            {
                layerDib = Gdi.CreateDib(layerDc, s.Width, s.Height, out layerBits);
                if (layerDib != IntPtr.Zero)
                {
                    layerOld = Gdi.SelectObject(layerDc, layerDib);
                    // 预乘 alpha 的位图：GDI+ 直接往 DIB 上画就是 ULW 要的格式
                    layerImage = new Bitmap(s.Width, s.Height, s.Width * 4,
                        PixelFormat.Format32bppPArgb, layerBits);
                    layerGfx = Graphics.FromImage(layerImage);
                    layerW = s.Width;
                    layerH = s.Height;
                    layerOn = true;
                    return true;
                }
            }
            // 起不来就老老实实退回老路，别留一个画不出东西的分层空壳
            LayerFree();
            layerOn = false;
            SetWindowLong(Handle, GWL_EXSTYLE,
                GetWindowLong(Handle, GWL_EXSTYLE) & ~WS_EX_LAYERED);
            return false;
        }

        bool LayerCommit()
        {
            if (layerBits == IntPtr.Zero) return false;
            // ULW 只认带 WS_EX_LAYERED 的窗口，缺了这一位直接 ERROR_INVALID_PARAMETER。
            // WinForms 自己会按 Opacity 那一套重设扩展样式，位子随时可能被它清掉，
            // 所以每次提交前都补一次。
            int ex = GetWindowLong(Handle, GWL_EXSTYLE);
            if ((ex & WS_EX_LAYERED) == 0)
            {
                SetWindowLong(Handle, GWL_EXSTYLE, ex | WS_EX_LAYERED);
                Trace.Log("layer exstyle re-added ex=0x" + ex.ToString("X"));
            }
            Gdi.GdiFlush();   // GDI+ 攒批，提交前必须推下去
            if (windowAlpha < 0.999) ScaleAlpha(windowAlpha);
            Point dst = new Point(Left, Top), src = Point.Empty;
            Size size = new Size(layerW, layerH);
            BlendFunction blend = new BlendFunction();
            // AC_SRC_ALPHA 下 SourceConstantAlpha 只能是 255（给别的值 ULW 直接
            // ERROR_INVALID_PARAMETER），窗口整体淡入淡出改成自己缩每个像素的 alpha。
            blend.alpha = 255;
            blend.format = 1;           // AC_SRC_ALPHA：alpha 逐像素
            bool ok = UpdateLayeredWindow(Handle, IntPtr.Zero, ref dst, ref size,
                layerDc, ref src, 0, ref blend, ULW_ALPHA);
            return ok;
        }

        // 窗口整体透明度：ULW 的常量 alpha 用不了，只能把整帧的 alpha 乘上去。
        // 低透明度只会发生在胶囊淡出那几帧，尺寸很小，这点拷贝可以忽略。
        void ScaleAlpha(double value)
        {
            int n = layerW * layerH * 4;
            if (n <= 0) return;
            if (alphaBuf == null || alphaBuf.Length != n) alphaBuf = new byte[n];
            byte k = (byte)Math.Max(0.0, Math.Min(255.0, Math.Round(value * 255.0)));
            if (k >= 255) return;
            Marshal.Copy(layerBits, alphaBuf, 0, n);
            for (int i = 0; i < n; i++) alphaBuf[i] = (byte)((alphaBuf[i] * k + 127) / 255);
            Marshal.Copy(alphaBuf, 0, layerBits, n);
        }

        void LayerFree()
        {
            if (layerGfx != null) { layerGfx.Dispose(); layerGfx = null; }
            if (layerImage != null) { layerImage.Dispose(); layerImage = null; }
            if (layerOld != IntPtr.Zero)
            {
                Gdi.SelectObject(layerDc, layerOld);
                layerOld = IntPtr.Zero;
            }
            if (layerDib != IntPtr.Zero) { Gdi.DeleteObject(layerDib); layerDib = IntPtr.Zero; }
            if (layerDc != IntPtr.Zero) { Gdi.DeleteDC(layerDc); layerDc = IntPtr.Zero; }
            layerBits = IntPtr.Zero;
            layerW = layerH = 0;
        }

        // 底板渐变范围。以前永远等于“当前可见板子”的矩形：板子长大的时候，同一个屏幕
        // 像素在渐变里的相对位置一路上移，同一处背景色就跟着一路变暗（实测 (47,50,60)
        // → (38,41,50)）—— 用户看到的“展开后窗口背景色突然变换”。
        // 现在把范围在“当前矩形”和“整个客户区”（= 面板最终形状）之间按进度插值：
        // full=0 时还是板子自己的压缩渐变（胶囊/球阶段外观完全不变），full=1 时渐变钉死
        // 在最终面板上，之后任何一个像素的颜色都不会再变，底板只是把这块固定渐变剪出来。
        RectangleF PlateRect(RectangleF cur, float full)
        {
            float k = Ease.Clamp01(full);
            if (k <= 0.0005f) return cur;
            float w = Math.Max(2f, ClientSize.Width), h = Math.Max(2f, ClientSize.Height);
            return new RectangleF(
                Ease.Lerp(cur.X, 0f, k), Ease.Lerp(cur.Y, 0f, k),
                Math.Max(2f, Ease.Lerp(cur.Width, w, k)),
                Math.Max(2f, Ease.Lerp(cur.Height, h, k)));
        }

        // 纯绘制：把界面画到给定 Graphics 上（窗口 DC 和分层 DIB 共用这一份代码）
        void PaintBody(Graphics g)
        {
            long stamp = Diagnostics ? Stopwatch.GetTimestamp() : 0;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            // 画进分层 DIB 时底色必须是透明：DIB 不受窗口 region 裁剪，
            // 区域长大后新露出的那条带在这一帧就已经是"空"而不是"深灰"了。
            g.Clear(layerPainting ? Color.Transparent : Skin.BodyBottom);
            logos.Prepare();
            long segMark = Seg(0, 0);

            float v = open.Value;
            float w = ClientSize.Width, h = ClientSize.Height;
            if (w < 8 || h < 8) return;

            if (mode == Mode.Balling)
            {
                DrawBallMorph(g, ballMorph.Value, BallHome());
                if (Diagnostics)
                {
                    long ballUsed = Stopwatch.GetTimestamp() - stamp;
                    paintCount++;
                    paintSumTicks += ballUsed;
                    if (ballUsed > paintMaxTicks) paintMaxTicks = ballUsed;
                }
                return;
            }

            if (mode == Mode.PanelBall)
            {
                DrawPanelBall(g, ballMorph.Value);
                if (Diagnostics)
                {
                    long ballUsed = Stopwatch.GetTimestamp() - stamp;
                    paintCount++;
                    paintSumTicks += ballUsed;
                    if (ballUsed > paintMaxTicks) paintMaxTicks = ballUsed;
                }
                return;
            }

            RectangleF bodyRect = BodyRect;
            // 铺底比 body 外扩 1px：窗口最外那一列必须被 body 实打实盖住。原来 body 轮廓
            // 内缩 0.5px、抗锯齿只盖住半个像素，背后是亮窗口时那半个像素就透出一条亮线
            // ——用户从第一版就在说的"展开时亮白边"。外扩后抗锯齿落在窗口外被裁掉，
            // 边缘是实心的。
            RectangleF backRect = new RectangleF(bodyRect.X - 1f, bodyRect.Y - 1f,
                bodyRect.Width + 2f, bodyRect.Height + 2f);
            // 展开是“胶囊换装成面板”的一条连续动画：胶囊里的滑块在原地淡出、齿轮从
            // 同一个位置淡入，然后一路滑到左下角、放大成形。两段共用一个起点，所以
            // 看上去就是同一颗球先变成齿轮、再滑走，不会出现两颗叠在一起。
            float fade = Ease.Smooth(Math.Min(1f, v / 0.30f));     // 胶囊退场 / 齿轮登场
            float travel = Ease.Smooth(Math.Min(1f, v / 0.90f));   // 滑到左下角的行程
            using (GraphicsPath back = Ink.Round(backRect, BodyRadius + 1f))
            using (GraphicsPath body = Ink.Round(bodyRect, BodyRadius))
            {
                Ink.Fill(g, back, new LinearGradientBrush(
                    PlateRect(bodyRect, Ease.Smooth(Ease.Clamp01(v / 0.55f))),
                    Skin.BodyTop, Skin.BodyBottom, 90f));
                Ink.Edge(g, body, Color.FromArgb(58, 255, 255, 255), 1f);
                segMark = Seg(1, segMark);

                GraphicsState state = g.Save();
                g.SetClip(body, CombineMode.Replace);

                // 胶囊那一排永远贴着窗口底边（面板就是从它身上长出来的）
                float capAlpha = 1f - fade;
                if (capAlpha > 0.01f)
                {
                    GraphicsState inner = g.Save();
                    g.TranslateTransform(0f, h - CapsuleHeight);
                    DrawCapsule(g, capAlpha, fade);
                    g.Restore(inner);
                }
                segMark = Seg(2, segMark);

                // 面板内容按“最终排版”原地画，只由上面 body 的裁剪区域一点点露出来：
                // 元素不跟着窗口缩放（缩放会把 13px 的文字拉成 6px 再拉大，糊且抽）。
                float panelAlpha = Ease.Smooth(Ease.Clamp01((v - 0.5f) / 0.4f));
                if (panelAlpha > 0.01f) DrawPanel(g, panelAlpha);
                g.Restore(state);
            }
            segMark = Seg(3, segMark);

            // 齿轮：展开时从胶囊滑块的位置滑过来、一路放大成形；展开到底就钉在左下角。
            // 面板 ⇄ 球 形变时这里不画：那颗齿轮正被 DrawPanelBall 画着往球心走（或从球心
            // 回来），两边各画一颗就会出现“原地一颗 + 飞着的一颗”，看着就是齿轮抽一下。
            float gearAlpha = fade;
            if (gearAlpha > 0.01f && mode != Mode.PanelBall)
            {
                // 位置只由展开进度决定：展开到底就是左下倒角圆心再往下沉 GearDrop；
                // 悬停只让它变亮（warm/hot 两个参数），不挪窝、不变形。
                float gx, gy, gr;
                GearAt(travel, h, out gx, out gy, out gr);
                float warm = 0.15f + 0.15f * pivotHot;
                long deco = Diagnostics ? Stopwatch.GetTimestamp() : 0;
                Skin.Gear(g, gx, gy, gr,
                    210f * v + decoBase + gearSpin.Value + decoWheel + UiClock.GearBase(UiClock.NowMs),
                    gearAlpha, warm, pivotHot);
                Seg(8, deco);
            }

            if (Diagnostics)
            {
                long used = Stopwatch.GetTimestamp() - stamp;
                paintCount++;
                paintSumTicks += used;
                if (used > paintMaxTicks) paintMaxTicks = used;
            }
        }

        // ----  ---------------------------------------------------------------

        // 滑块转一圈的比例（0 → 1）：球面淡入和自转同时收尾，最后一帧正好 360°≡0
        static float SpinShare(float t)
        {
            return Ease.Smooth(Ease.Clamp01(t / 0.85f));
        }

        // 胶囊缩成悬浮球的形变：高度不动，宽度收到和高度一样，圆角一直是短边的一半，
        // 收完就是正圆；内容先淡出，滑块滑到圆心、长大成球里的 logo 并自转一圈，
        // 球面从 30% 开始淡进来 —— 最后一帧和 BallForm.OnPaint 调的是同一个 Draw。
        void DrawBallMorph(Graphics g, float p, PointF focus)
        {
            float t = Ease.Smooth(p);
            CapsuleUi u = Capsule();
            RectangleF box = BallBox();
            float radius = Math.Min(box.Width, box.Height) / 2f;
            using (GraphicsPath shape = Ink.Round(box, radius))
            {
                using (LinearGradientBrush brush = new LinearGradientBrush(
                    new RectangleF(0f, box.Top, Math.Max(2f, box.Width), Math.Max(2f, box.Height)),
                    Skin.BodyTop, Skin.BodyBottom, 90f))
                    Ink.Fill(g, shape, brush);
                Ink.Edge(g, shape, Color.FromArgb(58, 255, 255, 255), 1f);

                GraphicsState state = g.Save();
                g.SetClip(shape, CombineMode.Replace);
                // 球面下半边那层压暗：展开的头 1/3 跟着球一起淡掉，否则胶囊张开后
                // 整条下半边都蒙着一层黑纱，看着像没上完色。
                float shadeA = expanding ? 1f - Ease.Smooth(Ease.Clamp01(t / 0.34f)) : 0f;
                if (shadeA > 0.01f)
                {
                    float r = Math.Min(box.Width, box.Height) / 2f;
                    RectangleF dim = new RectangleF(box.Left, box.Top + r * 0.05f,
                        Math.Max(2f, box.Width), Math.Max(2f, box.Height * 0.95f));
                    using (GraphicsPath dark = Ink.Round(dim, r))
                    using (LinearGradientBrush fade = new LinearGradientBrush(dim,
                        Color.FromArgb(0, 0, 0, 0), Color.FromArgb((int)(104 * shadeA), 0, 0, 0), 90f))
                        Ink.Fill(g, dark, fade);
                }
                DrawCapsuleBall(g, u, t, focus);
                g.Restore(state);
            }
            // 展开时那颗球就是 DrawCapsuleBall 里的 logo（同一个位置、同一个色调），
            // 只有收球方向才需要在上面再叠一颗完整的球；detail 一律 0，球永远是圆的
            if (!expanding)
                BallForm.DrawFaded(g, box, Ease.Smooth(Ease.Clamp01((t - 0.30f) / 0.70f)),
                    logos.Current, u.Ratio, thumbMorph, 0f,
                    logos.CurrentArt != null ? 0f : 360f * SpinShare(t));
        }

        // 设置面板缩成球：整块面板的快照跟着盒子一起缩小、淡出；
        // 从球长回面板时反过来——把“活的面板”按当前盒子裁出来，一点点露出来。
        // 以前两个方向都用快照，长回来那半程只剩深色底，看着就是窗口先黑一下。
        void DrawPanelBall(Graphics g, float p)
        {
            float t = Ease.Smooth(p);
            RectangleF box = PanelBallBox();
            float radius = PanelBallRadius();
            using (GraphicsPath shape = Ink.Round(box, radius))
            {
                using (LinearGradientBrush brush = new LinearGradientBrush(
                    PlateRect(box, Ease.Smooth(Ease.Clamp01((1f - p) / 0.55f))),
                    Skin.BodyTop, Skin.BodyBottom, 90f))
                    Ink.Fill(g, shape, brush);
                Ink.Edge(g, shape, Color.FromArgb(58, 255, 255, 255), 1f);

                GraphicsState clip = g.Save();
                g.SetClip(shape, CombineMode.Replace);
                if (expanding)
                {
                    // 长回来：活的面板跟着盒子露出来，画的就是最终画面，落地时不用再切一次。
                    // 内容自己跟着盒子淡进来（p=0.80 开始、p=0.35 满），否则一按下去文字就
                    // 满不透明地贴在还很小的板上，看着就是“啪”地闪一下。
                    float contentA = Ease.Smooth(Ease.Clamp01((0.80f - p) / 0.45f));
                    if (contentA > 0.01f) DrawPanel(g, contentA);
                }
                else if (panelShot != null)
                {
                    // 缩球：面板快照前 70% 一直保持，最后 30% 才淡掉，齿轮已经占满画面
                    float shotAlpha = 1f - Ease.Smooth(Ease.Clamp01((t - 0.70f) / 0.30f));
                    if (shotAlpha > 0.01f)
                    {
                        int w = Math.Max(1, (int)Math.Round(box.Width));
                        int h = Math.Max(1, (int)Math.Round(box.Height));
                        using (ImageAttributes attributes = new ImageAttributes())
                        {
                            ColorMatrix matrix = new ColorMatrix();
                            matrix.Matrix33 = shotAlpha;
                            attributes.SetColorMatrix(matrix);
                            g.DrawImage(panelShot,
                                new Rectangle((int)Math.Round(box.Left), (int)Math.Round(box.Top), w, h),
                                0, 0, panelShot.Width, panelShot.Height,
                                GraphicsUnit.Pixel, attributes);
                        }
                    }
                }
                g.Restore(clip);

                GraphicsState gearClip = g.Save();
                g.SetClip(shape, CombineMode.Replace);
                if (ballGear)
                {
                    // 设置面板缩出来的是那颗齿轮：它从面板左下角一路滑到球心，
                    // 同时自己转一整圈；长回来就整条反向走一遍。
                    float k = Ease.Smooth(t);
                    PanelUi pu = Panel();
                    // 终点必须是「球心」这个固定点，不能用 box 的中心：box 自己是会长的，
                    // 中心在形变途中一路从球心漂到窗口中心，两头都在动，滑到中途就会被
                    // 那颗越跑越快的中心拽出去一个鼓包，看着就是齿轮先往右上方抽一下。
                    // BallOrigin 在球态是冻结的（拖出来的球 / 胶囊中心），正好就是 box 中心
                    // 在 t=1 时的取值，所以改成它以后两个端点都不动，路径是直的。
                    PointF hub = BallOrigin;
                    float cx = Ease.Lerp(pu.Gear.X, hub.X, k);
                    float cy = Ease.Lerp(pu.Gear.Y, hub.Y, k);
                    float r = Ease.Lerp(pu.GearRadius, BallForm.LogoRadius(CapsuleHeight), k);

                    Skin.Gear(g, cx, cy, r,
                        ballGearAngle + 360f * k + UiClock.GearBase(UiClock.NowMs), 1f, 0f, 0f);
                }
                else
                {
                    BallForm.DrawFaded(g, box, Ease.Smooth(Ease.Clamp01((t - 0.30f) / 0.70f)),
                        logos.Current, Capsule().Ratio, thumbMorph, thumbDetail.Value,
                        360f * SpinShare(t));
                }
                g.Restore(gearClip);
            }
        }

        // 形变中的胶囊内容。
        // 展开：第一帧就是那颗球——logo 在球心、半径和球上一模一样，轨道和数字几乎
        // 看不见；之后 logo 一边向右滑一边缩成滑块，轨道和数字在它身后淡进来。
        // 收球：整条反着走，最后交回 BallForm。
        void DrawCapsuleBall(Graphics g, CapsuleUi u, float t, PointF focus)
        {
            float fade, alpha, k, cx, cy, r;
            float thumbR = u.ThumbRadius * thumbScale.Value;
            float logoR = BallForm.LogoRadius(CapsuleHeight);
            if (expanding)
            {
                // t：1 = 球，0 = 胶囊。轨道/数字从球张开三分之一后才开始露，
                // 太早出现就成了“球还没开、滑块已经全在那儿”的闪现。
                fade = 1f - Ease.Smooth(Ease.Clamp01((t - 0.15f) / 0.55f));
                alpha = 1f;
                k = Ease.Smooth(Ease.Clamp01(t / 0.72f));
                cx = Ease.Lerp(u.Thumb.X, focus.X, k);
                cy = Ease.Lerp(u.Thumb.Y, focus.Y, k);
                r = Ease.Lerp(thumbR, logoR, k);
            }
            else
            {
                fade = 1f - Ease.Smooth(Ease.Clamp01(t / 0.55f));
                alpha = 1f - Ease.Smooth(Ease.Clamp01((t - 0.35f) / 0.5f));
                k = Ease.Smooth(Ease.Clamp01(t / 0.62f));
                cx = Ease.Lerp(u.Thumb.X, focus.X, k);
                cy = Ease.Lerp(u.Thumb.Y, focus.Y, k);
                r = Ease.Lerp(thumbR, logoR, k);
            }
            float spinShare = SpinShare(t);

            if (fade > 0.01f)
            {
                Skin.Label(g, ((int)Math.Round(opacityShow)).ToString(CultureInfo.InvariantCulture),
                    Skin.F(9.5f, FontStyle.Bold), Skin.TextColor, u.Label,
                    StringAlignment.Center, fade);
                using (GraphicsPath hole = new GraphicsPath())
                {
                    // 轨道给图让出的缺口要跟图一起长：图片放大到 2 倍时，
                    // 缺口还按 r+1 挖就会在两侧压出一道直线边。
                    SliderArt artHere = logos.CurrentArt;
                    float mask = artHere != null
                        ? Math.Max(r + UiScale.Px(1f), r * ArtGrow * Prefs.ArtScale + UiScale.Px(1f))
                        : r + UiScale.Px(1f);
                    hole.AddEllipse(cx - mask, cy - mask, mask * 2f, mask * 2f);
                    GraphicsState state = g.Save();
                    g.SetClip(hole, CombineMode.Exclude);
                    Skin.Track(g, u.Track, 0f, u.Ratio, fade);
                    g.Restore(state);
                }
            }
            if (alpha <= 0.01f) return;

            SliderArt art = logos.CurrentArt;
            if (art != null)
            {
                float box = r * 2f * ArtGrow;
                DrawArt(g, cx, cy, box, alpha, 0f);
            }
            else
            {
                // 展开时 logo 从球面（spin=0）开始，到滑块时才是 u.Spin；
                // 收球方向仍然自转一整圈，和 BallForm 的收尾帧对上。
                Skin.Thumb(g, cx, cy, r, u.Ratio, thumbMorph, 0f,
                    u.Spin * (expanding ? 1f - k : 1f) + (expanding ? 0f : 360f * spinShare),
                    0f, 1f, alpha);
            }
        }

        // 首帧预热：GDI+ 第一次画文字/渐变/齿轮要现场建缓存，用户第一次点开面板那一
        // 会掉 25fps。启动后先在离屏位图上把用到的画法各走一遍，之后展开就是满帧
        bool warmed;

        void Warmup()
        {
            if (warmed) return;
            warmed = true;
            try
            {
                int w = Math.Max(64, PanelWidth), h = Math.Max(64, PanelHeight);
                using (Bitmap bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                    using (LinearGradientBrush body = new LinearGradientBrush(
                        new RectangleF(0f, 0f, w, h), Skin.BodyTop, Skin.BodyBottom, 90f))
                        g.FillRectangle(body, 0, 0, w, h);
                    Skin.Label(g, "预热", Skin.F(10f, FontStyle.Bold), Skin.TextColor,
                        new RectangleF(2f, 2f, 40f, 20f), StringAlignment.Near, 1f);
                    Skin.Label(g, "预热", Skin.F(10f, FontStyle.Regular), Skin.TextColor,
                        new RectangleF(2f, 24f, 40f, 20f), StringAlignment.Near, 1f);
                    Skin.Label(g, "预热", Skin.F(8f, FontStyle.Regular), Skin.Soft,
                        new RectangleF(2f, 46f, 40f, 16f), StringAlignment.Near, 1f);
                    Skin.Track(g, new RectangleF(2f, 66f, 60f, 6f), 0.2f, 0.6f, 1f);
                    Skin.Slider(g, new RectangleF(2f, 76f, 60f, 12f), 5f, 0.5f, 1f);
                    Skin.Button(g, new RectangleF(2f, 92f, 60f, 24f), "预热", 0f, 1f);
                    Skin.Thumb(g, 40f, 140f, 9f, 0.5f, 1f, 1f, 0f, 0f, 1f, 1f);
                    Skin.Gear(g, 40f, 170f, 12f, 0f, 1f, 0.15f, 0f);
                }
            }
            catch { }
        }

        // 光圈颜色的渐变：换帧时主色调会跳，按 tau 追过去就顺了。
        // 和 Ease.Follow 同一套指数趋近，只是作用在 RGB 三个通道上。
        static Color FollowTint(Color from, Color to, double dt, double tau)
        {
            float k = 1f - (float)Math.Exp(-dt / tau);
            return Color.FromArgb(
                (int)Math.Round(from.R + (to.R - from.R) * k),
                (int)Math.Round(from.G + (to.G - from.G) * k),
                (int)Math.Round(from.B + (to.B - from.B) * k));
        }

        // 自定义图：跨图 0.35s 渐变（SecondArt）+ 动图帧内 90ms 叠化（art.Blend），
        // 两处胶囊绘制共用。新图的权重乘 (1-旧图权重)，旧的铺在下面，才是真正的
        // 交叉淡化——原来新图不透明地盖上去，旧图只在透明处露出来，看着像硬切。
        void DrawArt(Graphics g, float cx, float cy, float box, float alpha, float spin)
        {
            SliderArt art = logos.CurrentArt;
            if (art == null) return;
            float old = logos.SecondArt != null ? logos.SecondWeight : 0f;
            if (old < 0f) old = 0f;
            else if (old > 1f) old = 1f;
            Image next;
            float w = art.Blend(out next);
            if (logos.SecondArt != null && old > 0.002f)
                Skin.ArtPicture(g, logos.SecondArt.Frame, cx, cy, box, alpha * old, spin,
                    Prefs.ArtScale, Prefs.ArtOutline);
            float fresh = alpha * (1f - old);
            // 帧间交叉淡化：当前帧整幅铺底，下一帧按权重压在上面。
            // 两张都乘 alpha 再叠会让中间几帧整体发暗。
            Skin.ArtPicture(g, art.Frame, cx, cy, box, fresh, spin,
                Prefs.ArtScale, Prefs.ArtOutline);
            if (w > 0.002f && next != null)
                Skin.ArtPicture(g, next, cx, cy, box, fresh * w, spin,
                    Prefs.ArtScale, Prefs.ArtOutline);
        }

        // thumbFade < 0：正常胶囊，滑块就是滑块。
        // thumbFade >= 0：展开进度，滑块原地淡出，同一位置那颗齿轮淡入接手
        // （齿轮的滑行/放大由 PaintBody 里的 GearAt 画）。
        void DrawCapsule(Graphics g, float alpha, float thumbFade = -1f)
        {
            CapsuleUi u = Capsule();
            Skin.Label(g, ((int)Math.Round(opacityShow)).ToString(CultureInfo.InvariantCulture),
                Skin.F(9.5f, FontStyle.Bold), Skin.TextColor, u.Label, StringAlignment.Center, alpha);

            float cx = u.Thumb.X, cy = u.Thumb.Y;
            // 调整态（拖动或滚轮）不是 0/1 的硬开关，而是 0..1 的连续量：
            // 0.45 秒内平滑推进、松手后平滑退回。它只负责三件事——
            //   太阳光芒加亮到满、外形收成素面圆、外套一圈暖色光环。
            // 转角不参与“转正”，本体始终按 u.Spin 转，见下面的 spin。
            float adjust = adjustLevel;
            if (adjust < 0f) adjust = 0f;
            else if (adjust > 1f) adjust = 1f;
            float ease = adjust * adjust * (3f - 2f * adjust);     // S 形，进出都不生硬
            // 滚轮那一路单独算：滚轮调节时光圈只亮一半、中间的圆收 10%，
            // 和“按住滑条拖”整圈亮起的样子区分开（滚轮是隔着桌面调的，不该抢成主体）。
            float wheel = wheelLevel;
            if (wheel < 0f) wheel = 0f;
            else if (wheel > 1f) wheel = 1f;
            // 本体转角就是 u.Spin，不再折到 ±90°“转正”：180° 折一次会在 90° 附近
            // 跳半圈，看起来正好是“转反了 / 根本没转”。
            float spin = u.Spin;
            float r = u.ThumbRadius * thumbScale.Value;   // 基础大小锚死，只有“靠近 +20%”能动它
            // 滚轮调节时中间这颗圆收 10%：和外面的光圈之间露出一道缝，看着像“里面的球在滚”
            float disc = r * (1f - 0.10f * wheel);
            // 展开时滑块原地淡出（位置/大小都不动，动的是接手的那颗齿轮）
            float thumbAlpha = thumbFade > 0f ? alpha * (1f - thumbFade) : alpha;
            // 画出来的槽就是 u.Track 本身：滑块圆心只走到槽两端的圆头里，
            // 槽再为了“画得好看”加宽或收窄，就一定和滑块行程对不上（以前就是这么错开的）。
            RectangleF band = u.Track;
            using (GraphicsPath logoMask = new GraphicsPath())
            {
                SliderArt artHere = logos.CurrentArt;
                float mask = artHere != null
                    ? Math.Max(disc + UiScale.Px(1f), disc * ArtGrow * Prefs.ArtScale + UiScale.Px(1f))
                    : disc + UiScale.Px(1f);
                logoMask.AddEllipse(cx - mask, cy - mask, mask * 2f, mask * 2f);
                GraphicsState trackState = g.Save();
                g.SetClip(logoMask, CombineMode.Exclude);
                Skin.Track(g, band, 0f, u.Ratio, alpha);
                g.Restore(trackState);
            }

            SliderArt art = logos.CurrentArt;
            if (art != null)
            {
                // 自定义图本身就是滑块：不再套圆盘、不再裁剪，按滑块直径的 1.2 倍画。
                // 图已经裁掉了透明留白，画多大就占多大，视觉上正好比默认滑块大一圈。
                float box = disc * 2f * ArtGrow;
                DrawArt(g, cx, cy, box, thumbAlpha, 0f);
            }
            else
            {
                // 拖动/滚轮期间形状不收圆：月牙一直看得见，转角才看得见。
                // 暖色光环和提亮仍按 ease 走，形状只跟 thumbMorph / thumbDetail 走。
                // 这三样都是连续量，拖到头也不会一跳。
                Skin.Thumb(g, cx, cy, disc, u.Ratio,
                    thumbMorph, thumbDetail.Value,
                    spin, ringBase + ringLift,
                    Math.Max(thumbNear, ease), thumbAlpha);
            }
            // 调整态的光圈只给默认滑块用：自定义图自己就是滑块，再套一圈暖光
            // 既压住图又抢颜色，用户明确要求这时候关掉。
            if (ease > 0.004f && art == null && thumbAlpha > 0.01f)
            {
                // 贴着图标外缘长出来，按 ease 淡入淡出，颜色取 ThumbAccent（见 ringTint）。
                // 直径比最早那版小 2px：半径整体再收 1px；亮度也压下来，
                // 原来 46/205 的柔光+亮边在深色底上太抢，现在只留一层薄光。
                // 滚轮那一路只留一半亮度（wheel），光圈和缩小的本体才分得出主次。
                float lit = ease * (1f - 0.5f * wheel);
                float ring = r + UiScale.Px(0.2f) + UiScale.Px(3.0f) * ease;
                using (GraphicsPath halo = new GraphicsPath())
                {
                    halo.AddEllipse(cx - ring, cy - ring, ring * 2f, ring * 2f);
                    // 先铺一层宽而淡的柔光，再压一道亮边：小尺寸下也看得出“一圈光”
                    using (Pen soft = new Pen(Color.FromArgb((int)(24 * lit * thumbAlpha), ringTint),
                        UiScale.Px(4.6f)))
                        g.DrawPath(soft, halo);
                    using (Pen line = new Pen(Color.FromArgb((int)(132 * lit * thumbAlpha), ringTint),
                        UiScale.Px(1.5f)))
                        g.DrawPath(line, halo);
                }
            }
        }

        // 两根滑条的齿轮共用一个色调：静息冷银灰，靠近时一起往暖黄偏（0.12 → 0.32）。
        // 以前两条各写各的基数（0.1 / 0.25），并排摆着就是一个发白一个发米黄，
        // 加上左边的还稍微靠上，看起来就像“两颗不是同一套里的齿轮”。
        static float GearWarm(float turn)
        {
            return 0.12f + 0.2f * turn;
        }

        void DrawPanel(Graphics g, float alpha)
        {
            PanelUi u = Panel();
            long mark = Diagnostics ? Stopwatch.GetTimestamp() : 0;
            // 两根滑条不再跟自定义图的主色跑：滑条是块金属件，颜色固定。

            // 第一行：自适应滤镜
            Skin.LabelButton(g, "自适应滤镜", 9f, Skin.Soft, u.Label1,
                StringAlignment.Near, alpha);
            Color sensColor = Ink.Mix(Skin.TextColor, Skin.Warm, Math.Min(1f, sensBump) * 0.9f);
            Skin.Label(g, ((int)Math.Round(flashShow)) + "%", Skin.F(12f, FontStyle.Bold), sensColor, u.Value1,
                StringAlignment.Far, alpha);
            mark = Seg(4, mark);

            // 滑块齿轮：靠近滑条就转 180° 并放大 15%（跟 sensTurn 走）；
            // 再贴近滑块本体（sensHot）齿轮再放大 15% —— 两档都在 SliderKit.Gear 里叠，
            // 角度和半径必须一起走，否则“转得更狠、个头没变”，看着像没反应。
            float t1 = Ratio(flashShow);
            u.Kit1.Draw(g, t1, alpha, Color.Empty);
            mark = Seg(5, mark);
            Skin.Gear(g, u.Kit1.X(t1), u.Kit1.Y, u.Kit1.Gear(trackGrow1, sensHot),
                sensTwist + sensSpin + sensOverspin + sensDragSpin, alpha,
                GearWarm(sensTurn.Value), Math.Max(sensTurn.Value, sensHot));
            mark = Seg(6, mark);

            // 第二行：滚轮灵敏度（从“其他设置”搬到面板上）
            Skin.LabelButton(g, "滚轮灵敏度", 9f, Skin.Soft, u.Label2,
                StringAlignment.Near, alpha);
            Color capColor = Ink.Mix(Skin.TextColor, Skin.Warm, Math.Min(1f, capBump) * 0.9f);
            Skin.Label(g, wheelSensShow.ToString("0.0") + "×", Skin.F(12f, FontStyle.Bold), capColor, u.Value2,
                StringAlignment.Far, alpha);
            mark = Seg(4, mark);

            float t2 = SensRatio(wheelSensShow);
            u.Kit2.Draw(g, t2, alpha, Color.Empty);
            mark = Seg(5, mark);
            Skin.Gear(g, u.Kit2.X(t2), u.Kit2.Y, u.Kit2.Gear(trackGrow2, capHot),
                capTwist + capSpin + capOverspin + capDragSpin, alpha,
                GearWarm(capTurn.Value), Math.Max(capTurn.Value, capHot));
            mark = Seg(6, mark);

            // 文字一律画在按钮正中：按钮怎么长、怎么挪，文字就跟到哪儿
            for (int i = 0; i < 3; i++)
            {
                // 点按感：整块（底板+文字）绕按钮中心缩一下再弹回来。
                // 不能只缩矩形——那样字不跟着变，按下去几乎看不出来。
                float press = btnPress[i];
                RectangleF br = ButtonRect(i);
                if (Math.Abs(press - 1f) > 0.0008f)
                {
                    GraphicsState state = g.Save();
                    float cx = br.X + br.Width / 2f, cy = br.Y + br.Height / 2f;
                    g.TranslateTransform(cx, cy);
                    g.ScaleTransform(press, press);
                    g.TranslateTransform(-cx, -cy);
                    Skin.Button(g, br, ButtonText[i], hot == ButtonZone(i) ? hotA : 0f, alpha);
                    g.Restore(state);
                }
                else
                {
                    Skin.Button(g, br, ButtonText[i], hot == ButtonZone(i) ? hotA : 0f, alpha);
                }
            }

            // 底栏：齿轮和标题，标题中线与齿轮圆心对齐
            Ink.Rect(g, u.Rule, Color.FromArgb((int)(34 * alpha), 255, 255, 255));
            Skin.LabelButton(g, "设置", 10f, Skin.Soft, u.Title,
                StringAlignment.Near, alpha);
            Seg(7, mark);
        }

        static Zone ButtonZone(int i)
        {
            return i == 0 ? Zone.BtnHelp : (i == 1 ? Zone.BtnOther : Zone.BtnCustom);
        }

        // ---- 三个按钮的实时互 ------------------------------------------------

        void InitButtons()
        {
            PanelUi u = Panel();
            for (int i = 0; i < 3; i++)
            {
                RectangleF s = LayoutButton(u, i);
                btnL[i] = s.X; btnT[i] = s.Y; btnW[i] = s.Width; btnH[i] = s.Height;
            }
            btnReady = true;
        }

        static RectangleF LayoutButton(PanelUi u, int i)
        {
            return i == 0 ? u.BtnHelp : (i == 1 ? u.BtnOther : u.BtnCustom);
        }

        RectangleF ButtonRect(int i)
        {
            if (!btnReady) return LayoutButton(Panel(), i);
            return new RectangleF(btnL[i], btnT[i], btnW[i], btnH[i]);
        }

        // 检测区域永远是最初的按钮矩形：进去才动，出来就还原
        Zone DetectButton(Point p)
        {
            PanelUi u = Panel();
            if (u.BtnHelp.Contains(p)) return Zone.BtnHelp;
            if (u.BtnOther.Contains(p)) return Zone.BtnOther;
            if (u.BtnCustom.Contains(p)) return Zone.BtnCustom;
            return Zone.None;
        }

        static void GrowInPlace(BtnShape s, float w, float h, float factor)
        {
            s.X -= w * factor / 2f;
            s.Y -= h * factor / 2f;
            s.W += w * factor;
            s.H += h * factor;
        }

        // 目标形状由焦点一次算完，四个分量各自指数追随，切换焦点时自然过渡
        // 文字不单独挪：它永远画在按钮正中，按钮怎么变它就跟着怎么走
        bool StepButtons(Zone focus, double dt)
        {
            PanelUi u = Panel();
            BtnShape a = BtnShape.From(u.BtnHelp);    // 左上：使用说
            BtnShape b = BtnShape.From(u.BtnOther);   // 右上：其他设
            BtnShape c = BtnShape.From(u.BtnCustom);  // 下面整条：自定义滑块
            float w = a.W, h = a.H;        // 上面两颗一样大
            float ow = c.W, oh = c.H;
            float shift = 3f * F;          // 触发放大时整个按钮再 3dip
            // 上面两颗变大时，下面那颗让步得更多：上缘再往下让 10% 高，
            // 同时整块再沉 1.5dip — 只压高度的话，中间那道缝还是太挤
            float yieldY = oh * 0.10f + 1.5f * F;
            float yieldH = oh * 0.10f;

            if (focus == Zone.BtnHelp)
            {
                GrowInPlace(a, w, h, 0.10f);           // 原地 10%
                a.X += shift; a.Y += shift;            // 整体往右下 3dip
                b.X += w * 0.075f;                     // 左缘右缩 7.5% 宽（留出 3dip 位移的空
                b.W -= w * 0.075f;
                b.Y += h * 0.05f;                      // 下缘向下 5% 
                b.H += h * 0.05f;
                c.Y += yieldY;
                c.H -= yieldH;
            }
            else if (focus == Zone.BtnOther)
            {
                GrowInPlace(b, w, h, 0.10f);
                b.X -= shift; b.Y += shift;            // 整体往左下 3dip
                a.W -= w * 0.075f;                     // 右缘左缩 7.5% 宽（留出 3dip 位移的空
                a.Y += h * 0.05f;
                a.H += h * 0.05f;
                c.Y += yieldY;
                c.H -= yieldH;
            }
            else if (focus == Zone.BtnCustom)
            {
                // 最下面那颗（自定义滑块）：横向 4%、纵向拉 8%，比原来那点幅度更明显
                c.X -= ow * 0.02f;
                c.W += ow * 0.04f;
                c.Y -= oh * 0.04f;
                c.H += oh * 0.08f;
                a.H -= h * 0.05f;                      // 上面两颗从下缘往上收
                b.H -= h * 0.05f;
            }

            BtnShape[] all = new BtnShape[] { a, b, c };
            bool dirty = false;
            for (int i = 0; i < 3; i++)
            {
                BtnShape s = all[i];
                dirty |= Ease.Follow(ref btnL[i], s.X, dt, 55.0);
                dirty |= Ease.Follow(ref btnT[i], s.Y, dt, 55.0);
                dirty |= Ease.Follow(ref btnW[i], s.W, dt, 55.0);
                dirty |= Ease.Follow(ref btnH[i], s.H, dt, 55.0);
            }

            // 点按感：按下去弹簧压到 0.90，松手用更软的弹簧弹回来、过冲一点再稳住。
            // 半隐式欧拉，但按固定 8ms 子步积分：一帧要是掉到 100ms，就把它拆成十几
            // 小步，而不是拿这一大步去乘刚度——那会把 0.90 一步弹到 1.5 再抖回来，
            // 用户看到的就是按钮“异常放大缩小”。点按钮的同时同步建弹窗最容易掉帧，
            // 这条路径必须和帧率无关。
            const float SubSec = 0.008f;
            float frameSec = (float)Math.Min(120.0, Math.Max(0.0, dt)) / 1000f;
            int subSteps = Math.Max(1, (int)Math.Ceiling(frameSec / SubSec));
            float sec = frameSec / subSteps;
            for (int i = 0; i < 3; i++)
            {
                // 按住状态整帧不变，先在子步外定下来
                bool down = pressing && !pressMoved && pressZone == ButtonZone(i);
                float target = down ? 0.90f : 1f;
                // 按下要“咔哒”一下（硬），松开要“弹”回来（软、带过冲）
                float stiff = down ? 1500f : 620f;
                float damp = down ? 62f : 21f;
                for (int s = 0; s < subSteps; s++)
                {
                    float acc = (target - btnPress[i]) * stiff - btnVel[i] * damp;
                    btnVel[i] += acc * sec;
                    btnPress[i] += btnVel[i] * sec;
                }
                if (Math.Abs(btnPress[i] - 1f) < 0.0015f && Math.Abs(btnVel[i]) < 0.02f)
                {
                    btnPress[i] = 1f;
                    btnVel[i] = 0f;
                }
                else dirty = true;
            }
            return dirty;
        }

        // 鼠标离齿轮多近算“贴近齿轮本体”：按放大后的齿轮外接圆算，再加 5px 余量。
        // 闸值跟着视觉大小走，不会出现“看着已经贴上了却没反应”。
        static bool NearGear(SliderKit kit, float t, float grow, float hot, Point p)
        {
            PointF c = new PointF(kit.X(t), kit.Y);
            return Distance(c, p) <= kit.Gear(grow, hot) + UiScale.Px(5f);
        }

        // 当前鼠标“锁”在哪条滑条上：先看两条滑条的感应带，带不重叠时直接定；
        // 落在中间那道窄缝里，就比较两个齿轮圆心的距离，选更近的那颗。
        // 放大、滚轮、点击、拖动都只认这一个结果，保证不会各选各的。
        Zone SliderAt(Point p)
        {
            PanelUi u = Panel();
            float t1 = Ratio(flashShow);
            float t2 = SensRatio(wheelSensShow);
            bool in1 = NearTrack(u.Track1, p);
            bool in2 = NearTrack(u.Track2, p);
            if (in1 != in2) return in1 ? Zone.Sens : Zone.Max;

            PointF c1 = new PointF(ThumbAt(u.Track1, u.ThumbR, t1),
                u.Track1.Top + u.Track1.Height / 2f);
            PointF c2 = new PointF(ThumbAt(u.Track2, u.ThumbR, t2),
                u.Track2.Top + u.Track2.Height / 2f);
            float reach = u.ThumbR * 1.3f + UiScale.Px(8);
            float d1 = Distance(c1, p), d2 = Distance(c2, p);
            bool near1 = d1 <= reach, near2 = d2 <= reach;
            if (near1 || near2) return d1 <= d2 ? Zone.Sens : Zone.Max;
            if (in1 && in2)
                return Math.Abs(p.Y - c1.Y) <= Math.Abs(p.Y - c2.Y) ? Zone.Sens : Zone.Max;
            return Zone.None;
        }

        // ---- 命中 --------------------------------------------------------------

        Zone HitTest(Point p)
        {
            // 点落在窗口外就别当命中：形变途中 / 合成消息都可能送来界外的点
            if (!ClientRectangle.Contains(p)) return Zone.None;
            if (mode == Mode.Panel)
            {
                PanelUi u = Panel();
                if (ButtonRect(0).Contains(p)) return Zone.BtnHelp;
                if (ButtonRect(1).Contains(p)) return Zone.BtnOther;
                if (ButtonRect(2).Contains(p)) return Zone.BtnCustom;
                // 左下齿轮不单独占一块点击区：它和“设置”一样归底栏，
                // 点按收起、长按拖动窗口，靠近时只做两圈装饰自转
                // 两条滑条先由 SliderAt 选一条，选中后放大/滚轮/点击都只认它
                Zone slider = SliderAt(p);
                if (slider != Zone.None) return slider;
                // 横杠以下整块都算底栏：右键落在这里就是“收起设置”
                if (p.Y >= u.Rule.Top) return Zone.Bar;
                return Zone.None;
            }
            if (mode == Mode.Capsule)
            {
                // 用户定的一条竖线：滑条左端再往左 1.5 个滑块靠近后的半径（落在 42px），纵跨整个窗口。
                // 线左边按住是搬窗（数字块就在这半边），右边按住是调浓度。
                float line = Capsule().Track.Left - SplitGrowK * CapsuleThumb * ThumbGrow;
                return p.X < line ? Zone.Body : Zone.Track;
            }
            return Zone.None;
        }

        // ---- 鼠标 --------------------------------------------------------------

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            tickGap = GapFast;   // 一有输入立刻提到快档，等动画落定再降回
            if (closing) return;
            // 展开途中（球 -> 胶囊 -> 面板）也要能抓：这两段动画各几百毫秒，
            // 用户看到窗口长到一半想按住它拖回去是很自然的动作。只认左下角那一小块
            // （那颗齿轮最后就停在那儿），别的地方按下去仍按“动画中不响应”处理。
            grabCorner = (mode == Mode.Growing || mode == Mode.Balling) && !Probe &&
                         e.Button == MouseButtons.Left &&
                         e.X <= UiScale.Px(64) && e.Y >= ClientSize.Height - UiScale.Px(64);
            if (!grabCorner && (mode == Mode.Growing || mode == Mode.Shrinking ||
                                mode == Mode.Balling || mode == Mode.PanelBall)) return;
            // 胶囊态右键只收窗口（滤镜留着）；设置面板里右键仍交给底栏/按钮（收设置、切页面）
            if (e.Button != MouseButtons.Left && e.Button != MouseButtons.Right) return;
            if (mode == Mode.Capsule && e.Button == MouseButtons.Right)
            {
                Trace.Log("right click dismiss");
                DismissWindow();
                return;
            }

            pressing = true;
            pressMoved = false;
            pressAt = UiClock.NowMs;
            pressFrom = e.Location;
            pressZone = HitTest(e.Location);
            gearDrag = grabCorner;
            if (grabCorner) Trace.Log("press grow corner: drag back to slider");
            // 左下角那颗装饰齿轮：按下去往上一拖，整块面板就缩成球跟着走。
            //（点一下还是收设置，长按拖动才会变形态，和胶囊的规矩一致）
            if (mode == Mode.Panel && pressZone == Zone.Bar)
            {
                PanelUi u = Panel();
                float dx = e.X - u.Gear.X, dy = e.Y - u.Gear.Y;
                float hit = u.GearRadius + UiScale.Px(6);
                gearDrag = dx * dx + dy * dy <= hit * hit;
                if (gearDrag) Trace.Log("press gear: drag to ball");
            }
            Trace.Log("press zone=" + pressZone + " at " + e.Location);
            dragged = true;
            Capture = true;
            sensDragAngle = 0f;
            capDragAngle = 0f;

            // 设置面板的滑条：按下就吸到当前位置，之后长按拖动继续跟手
            if (mode == Mode.Panel && pressZone == Zone.Sens)
            {
                SetFromTrack(Panel().Track1, e.X, true);
                pressFlash0 = Prefs.Flash;      // 之后按 0.6%/px 相对拖动
            }
            else if (mode == Mode.Panel && pressZone == Zone.Max)
            {
                SetFromTrack(Panel().Track2, e.X, false);
                pressSens0 = Prefs.Sens;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            tickGap = GapFast;

            if (moving)
            {
                Point p = Cursor.Position;
                // 夹在工作区里，不是整个虚拟屏：以前能拖到任务栏底下，贴顶的弹窗
                // 被任务栏"挤"住不动，看起来就是不换位（见 PopupTarget 的 VMode）
                Rectangle area = Screen.FromPoint(p).WorkingArea;
                int x, y;
                if (dragBall)
                {
                    // 球心必须压住光标：窗口位置 = 光标 - 球心在窗内的坐标。
                    // 球本身不设限（用户要求能拖到屏幕任何角落），只保证球还在虚拟屏里，
                    // 窗口挂出去多少无所谓——展开时 GrowFrom 会把它滑回最近的可展开位置。
                    Rectangle all = SystemInformation.VirtualScreen;
                    int half = (int)(CapsuleHeight * 0.5f);
                    int cx = Math.Max(all.Left + half, Math.Min(p.X, all.Right - half));
                    int cy = Math.Max(all.Top + half, Math.Min(p.Y, all.Bottom - half));
                    x = cx - (int)Math.Round(dragHome.X);
                    y = cy - (int)Math.Round(dragHome.Y);
                }
                else
                {
                    x = locFrom.X + (p.X - moveFrom.X);
                    y = locFrom.Y + (p.Y - moveFrom.Y);
                    x = Math.Max(area.Left, Math.Min(x, area.Right - Width));
                    y = Math.Max(area.Top, Math.Min(y, area.Bottom - Height));
                }
                if (Location.X != x || Location.Y != y) Location = new Point(x, y);
                if (dragBall && zone != null && !zone.IsDisposed && zone.Visible)
                    zone.Track(p);
                // 展开时不再出现四向滑动标：光标只在手指和箭头之间切换
                Cursor = mode == Mode.Panel ? Cursors.Default : Cursors.SizeAll;
                // 弹窗必须完全跟住：拖动时不等下一帧，立刻按新位置摆一次
                if (mode == Mode.Panel) TrackPopups(0);
                return;
            }

            if (pressing)
            {
                // 超过 3dip 才算“长按拖动”；抖动几像素不影响点击
                if (!pressMoved &&
                    Math.Abs(e.X - pressFrom.X) + Math.Abs(e.Y - pressFrom.Y) > UiScale.Px(3))
                    pressMoved = true;
                if (!pressMoved) return;

                // 展开途中按住左下角拖：立刻退回滑块（球 -> 胶囊那段则直接化回球），
                // 之后走和平时一样的搬窗逻辑，松手就是一条正常的胶囊。
                if (gearDrag && (mode == Mode.Growing || mode == Mode.Balling))
                {
                    if (mode == Mode.Growing) RevertGrowToCapsule(Cursor.Position);
                    else ContinueBallDrag();
                    moving = true;
                    growShift = 0;   // 用户接手位置了，展开时那 5dip 让位不再算数
                    moveFrom = Cursor.Position;
                    locFrom = Location;
                    Cursor = Cursors.SizeAll;
                    return;
                }

                if (pressZone == Zone.Track && mode == Mode.Capsule) { SetOpacityFromX(e.X); adjustPulse = 1f; return; }
                if (pressZone == Zone.Sens)
                {
                    PanelUi u = Panel();
                    // 两条滑条统一按 0.6%/px：滤镜浓度是 0~100% 直接加，
                    // 滚轮灵敏度按“量程的 0.6%”加，拖同样距离两种滑块走同样比例。
                    float v = pressFlash0 + (e.X - pressFrom.X) * 0.6f;
                    SetFlash(v > 100f ? 100f : (v < 0f ? 0f : v));
                    sensDragAngle = DragOverspinAngle(u.Track1, u.ThumbR, e.X);
                    return;
                }
                if (pressZone == Zone.Max)
                {
                    PanelUi u = Panel();
                    float range = MaxSens - MinSens;
                    float v = pressSens0 + (e.X - pressFrom.X) * 0.006f * range;
                    SetWheelSens(v > MaxSens ? MaxSens : (v < MinSens ? MinSens : v));
                    capDragAngle = DragOverspinAngle(u.Track2, u.ThumbR, e.X);
                    return;
                }

                // 面板态只在横杠以下那条底栏上搬窗：滑条、滑条之间的留白和
                // 按钮区一律不搬（那些地方本来就没东西可拖，蹭到就把面板带走很烦）。
                // 胶囊态没这条横杠，还是除滑条以外整块都能拖。
                bool canMove = mode == Mode.Panel ? pressZone == Zone.Bar
                                                  : pressZone == Zone.Body;
                if (canMove)
                {
                    moving = true;
                    growShift = 0;   // 用户接手位置了，展开时那 5dip 让位不再算数
                    moveFrom = Cursor.Position;
                    locFrom = Location;
                    // 胶囊一拖就先化成一颗球（球心钉在按下那一点，跟着手指走）；
                    // 面板保持面板（里面有滑条和按钮，形态不能变），
                    // 但按住左下齿轮拖是例外：整块面板也缩成球。
                    if (gearDrag && mode == Mode.Panel && !Probe)
                        StartPanelDragBall();
                    else if (mode == Mode.Capsule && !Probe)
                        StartDragBall();
                    Cursor = mode == Mode.Panel ? Cursors.Default : Cursors.SizeAll;
                    return;
                }
                return;   // 按钮上拖出去：既不搬窗也不触
            }

            if (mode == Mode.Panel)
            {
                Zone zone = HitTest(e.Location);
                Cursor = zone == Zone.Sens || zone == Zone.Max ||
                         zone == Zone.BtnHelp || zone == Zone.BtnOther || zone == Zone.BtnCustom
                    ? Cursors.Hand
                    : (zone == Zone.Bar ? Cursors.SizeAll : Cursors.Default);
            }
            else if (mode == Mode.Capsule)
                Cursor = HitTest(e.Location) == Zone.Track ? Cursors.Hand : Cursors.SizeAll;
        }

        // 鼠标捕获被别的窗口抢走：截屏工具（Win+Shift+S）、任务视图、Alt+Tab 这类
        // 全屏级 UI 会把捕获拿走，松手那一帧的 MouseUp 我们根本收不到，于是
        // pressing / moving 永远挂着——之后鼠标一回到窗口里，窗口就直接“跳”到光标上。
        // 这里把“按着”当成被取消，按平时的松手路径收尾（球该落在哪儿就落在哪儿）。
        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (Capture) return;                  // 自己主动释放的不算
            if (pressing || moving || dragBall) CancelPress();
        }

        void CancelPress()
        {
            bool wasMoving = moving;
            bool wasBall = dragBall;
            bool wasPanelBall = panelBall;
            pressing = false;
            pressMoved = false;
            gearDrag = false;
            sensDragAngle = 0f;
            capDragAngle = 0f;
            if (Capture) Capture = false;
            Cursor = Cursors.Default;
            if (wasMoving)
            {
                moving = false;
                dragged = true;
                if (wasBall)
                {
                    if (wasPanelBall) DropPanelDragBall();
                    else DropDragBall();
                }
                else EndMove();
            }
            Invalidate();
            Trace.Log("press: cancelled (capture lost) moving=" + wasMoving);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            tickGap = GapFast;
            if (e.Button != MouseButtons.Left && e.Button != MouseButtons.Right) return;

            if (moving)
            {
                moving = false;
                pressing = false;
                pressMoved = false;
                Capture = false;
                dragged = true;
                if (dragBall)
                {
                    if (panelBall) DropPanelDragBall();
                    else DropDragBall();
                }
                else EndMove();
                gearDrag = false;
                return;
            }
            if (!pressing) return;

            Zone zone = pressZone;
            bool moved = pressMoved;
            pressing = false;
            pressMoved = false;
            Capture = false;
            dragged = false;
            gearDrag = false;
            sensDragAngle = 0f;
            capDragAngle = 0f;
            if (moved) return;   // 拖动过就不算点击

            if (mode == Mode.Capsule)
            {
                // 点哪儿都展开设置：以前点左半边是“收起”，可收起是这颗胶囊自己的事，
                // 点它一下反而消失太反直觉。要收起请拖到屏幕下方的关闭区（或右键）。
                OpenPanel();
                return;
            }
            if (mode != Mode.Panel) return;

            if (zone == Zone.Bar) { ClosePanel(); return; }
            if (zone == Zone.BtnHelp) { ToggleHelp(); return; }
            if (zone == Zone.BtnOther) { ToggleOther(); return; }
            if (zone == Zone.BtnCustom) { ToggleCustom(); return; }
        }

        // ---- 拖着胶囊走：先化成球 --------------------------------------------

        // 展开途中按住左下角拖：面板立刻退回滑块（胶囊），窗口摆到“球心正压光标”的位置。
        // 松手走 EndMove 存位置——和平时拖胶囊一模一样，只是省掉了剩下那半段动画。
        void RevertGrowToCapsule(Point at)
        {
            int w = CapsuleWidth, h = CapsuleHeight;
            int half = (int)(h * 0.5f);
            Rectangle area = Screen.FromPoint(at).WorkingArea;
            int x = Math.Max(area.Left, Math.Min(at.X - half, area.Right - w));
            int y = Math.Max(area.Top, Math.Min(at.Y - half, area.Bottom - h));
            // 胶囊态没人再推进 open，所以直接写 0：下一帧画出来就是完整的滑块，
            // 不会残留半展开的淡入度。倒角/尺寸都跟着 VisibleWidth/Height 立刻回来。
            open.Value = 0f;
            mode = Mode.Capsule;
            expanding = false;
            panelExpand = false;
            slideOn = false;
            slidePinBall = false;
            ballGear = false;
            enterFade.Value = 0f;
            windowAlpha = 1.0;
            ApplyWindowAlpha(1.0);
            // 没有球的阶段：ballMorph 停在“胶囊”这一端，别让球形的残留画进来
            ballMorph.Value = 1f;
            ballMorph.Aim(0f, UiClock.NowMs, 1f);
            ClosePopups();
            HideZone();
            capsuleRect = new Rectangle(x, y, w, h);
            ClientSize = new Size(w, h);
            Location = new Point(x, y);
            Prefs.Where = AnchorPoint();
            ScheduleSave();
            UpdateShape();
            Trace.Log("grow: revert to capsule " + Bounds);
        }

        // 球 -> 胶囊那段动画里按住左下角：直接跳到“已经是一颗球”，交给 dragBall 搬窗
        void ContinueBallDrag()
        {
            Point here = PointToClient(Cursor.Position);
            float r = CapsuleHeight * 0.5f;
            dragHome = new PointF(Math.Min(Math.Max(here.X, r), ClientSize.Width - r),
                                  Math.Min(Math.Max(here.Y, r), ClientSize.Height - r));
            ballMorph.Value = 1f;
            ballMorph.Aim(1f, UiClock.NowMs, 1f);
            dragBall = true;
            panelBall = false;
            panelExpand = false;
            ballGear = false;
            ballOrigin = dragHome;
            expanding = false;
            windowAlpha = 1.0;
            ApplyWindowAlpha(1.0);
            UpdateShape();
            ShowZone();
            Trace.Log("grow: ball drag " + dragHome);
        }

        // 按下去开始搬窗：胶囊先缩成一颗球，球心钉在按下的那个点上，
        // 于是整个拖动过程中光标始终压在球心（不会出现"球飘在手指前面"）。
        void StartDragBall()
        {
            Point here = PointToClient(Cursor.Position);
            // 球心必须落在窗口矩形里，否则球会被自己的 Region 裁掉一半：
            // 窗口还是胶囊大小（275x42），球直径 42，所以竖直方向只能居中，
            // 水平方向可以在 [半径, 宽-半径] 之间跟着手指走。
            float r = CapsuleHeight * 0.5f;
            float hx = Math.Min(Math.Max(here.X, r), ClientSize.Width - r);
            float hy = Math.Min(Math.Max(here.Y, r), ClientSize.Height - r);
            dragHome = new PointF(hx, hy);
            dragBall = true;
            panelBall = false;
            panelExpand = false;
            ballGear = false;
            ballOrigin = dragHome;
            expanding = false;
            // 按下时胶囊可能还是半透明的（正在收球），球必须立刻不透明
            windowAlpha = 1.0;
            ApplyWindowAlpha(1.0);
            mode = Mode.Balling;
            ballMorph.Value = 0f;
            ballMorph.Aim(1f, UiClock.NowMs, BallMs);
            UpdateShape();
            ShowZone();
            Trace.Log("drag: capsule -> ball " + dragHome);
        }

        // 按住设置面板左下角的齿轮拖：整块面板缩成球（球上画那颗齿轮），松手原地长回面板。
        // 和胶囊那条路共用 dragBall 的搬窗逻辑，区别只在于 ballOrigin 是按下点、长回来时是面板中心。
        void StartPanelDragBall()
        {
            Point at = Cursor.Position;
            Point here = PointToClient(at);
            float r = CapsuleHeight * 0.5f;
            float hx = Math.Min(Math.Max(here.X, r), ClientSize.Width - r);
            float hy = Math.Min(Math.Max(here.Y, r), ClientSize.Height - r);
            dragHome = new PointF(hx, hy);
            ballOrigin = dragHome;
            // 先把窗口挪到“球心正压在光标上”：收缩动画是以球心为中心往回收的，
            // 窗口不跟着挪的话，整块面板会朝着齿轮**原来的屏幕位置**缩，
            // 缩到一半窗口才被拖动逻辑拽走——看起来就是往里缩一下再跳。
            // 这里窗口只挪了“按下点 -> 当前光标”这几个像素（球心没动），
            // 所以从第一帧起收缩中心就锁在光标上。
            int wx = at.X - (int)Math.Round(dragHome.X);
            int wy = at.Y - (int)Math.Round(dragHome.Y);
            Rectangle area = Screen.FromPoint(at).WorkingArea;
            wx = Math.Max(area.Left, Math.Min(wx, area.Right - Width));
            wy = Math.Max(area.Top, Math.Min(wy, area.Bottom - Height));
            if (Location.X != wx || Location.Y != wy) Location = new Point(wx, wy);
            // 面板要缩成球了，三个额外窗口没有按钮可以缩回去，直接按原路收掉
            ClosePopups();
            CapturePanelShot();
            dragBall = true;
            panelBall = true;
            ballGear = true;
            ballGearAngle = 210f + decoBase + gearSpin.Value + decoWheel;
            expanding = false;
            slideOn = false;
            slidePinBall = false;
            windowAlpha = 1.0;
            ApplyWindowAlpha(1.0);
            mode = Mode.PanelBall;
            ballMorph.Value = 0f;
            ballMorph.Aim(1f, UiClock.NowMs, BallMs);
            UpdateShape();
            ShowZone();
            Trace.Log("drag: panel -> ball " + dragHome);
        }

        // 松手：还压着关闭区就收进托盘，否则面板从球里原地长回原大小。
        void DropPanelDragBall()
        {
            dragBall = false;
            Point at = Cursor.Position;
            if (zone != null && !zone.IsDisposed && zone.Visible && zone.Contains(at))
            {
                DropInCloseZone();
                return;
            }
            HideZone();
            // 面板的底边就是胶囊的底边：窗口没缩放，只是把内容从球长回整块面板。
            // 但松手的地方可能贴着板边甚至半挂在屏外（拖球不限制活动范围），
            // 那就先算出最近的能开下整块面板的位置，长回去的同时滑过去。
            Rectangle area = Screen.FromPoint(at).WorkingArea;
            Rectangle rough = new Rectangle(Bounds.X, Bounds.Bottom - CapsuleHeight,
                CapsuleWidth, CapsuleHeight);
            Rectangle fitted = FitCapsuleOnScreen(rough, area, true);
            panelRect = RectForFitted(fitted);
            capsuleRect = fitted;
            slideFrom = Location;
            slideTo = panelRect.Location;
            slideOn = slideFrom != slideTo;
            slidePinBall = slideOn;
            Prefs.Where = AnchorPoint();
            ScheduleSave();
            expanding = true;
            panelExpand = true;
            enterFade.Value = 1f;
            windowAlpha = 1.0;
            ApplyWindowAlpha(1.0);
            moving = false;
            dragged = false;
            ballMorph.Aim(0f, UiClock.NowMs, ReopenMs);
            UpdateShape();
            Trace.Log("drag: ball -> panel " + Bounds +
                      (slideOn ? " slide -> " + panelRect.Location : ""));
        }

        // 拖到关闭区松手：直接退出程序（没有托盘，藏起来就等于消失）
        void DropInCloseZone()
        {
            HideZone();
            dragBall = false;
            moving = false;
            dragged = false;
            panelBall = false;
            panelExpand = false;
            ballGear = false;
            Trace.Log("drag: dropped in close zone -> exit");
            Quit();
        }

        void ShowZone()
        {
            if (zone == null || zone.IsDisposed)
            {
                zone = new CloseZone();
                zone.ShowAt(Cursor.Position);
                if (zone.IsHandleCreated)
                    NativeMethods.SetWindowPos(zone.Handle, Handle, 0, 0, 0, 0,
                        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
                Trace.Log("drag: zone shown");
            }
            else
            {
                zone.ShowAt(Cursor.Position);
                if (!zone.Visible) zone.Show();
            }
        }

        void HideZone()
        {
            if (zone != null && !zone.IsDisposed) zone.HideZone();
        }

        // 设置面板整块快照：缩球、长回来都靠它，缩放过程中画面不重排。
        void CapturePanelShot()
        {
            if (panelShot != null) panelShot.Dispose();
            try
            {
                Bitmap shot = new Bitmap(Math.Max(1, Width), Math.Max(1, Height));
                // 快照要的是"一次真的重画"，不能走分层提交
                directPaint = true;
                try { DrawToBitmap(shot, new Rectangle(0, 0, Width, Height)); }
                finally { directPaint = false; }
                panelShot = shot;
            }
            catch (Exception ex)
            {
                panelShot = null;
                Trace.Log("panel: snapshot failed " + ex.Message);
            }
        }

        // 松手：窗口先挪到"胶囊中心 = 光标"的位置（球在屏幕上不动，所以这一挪看不出来），
        // 然后把球原路长回胶囊。贴到屏幕边被夹住时，球会跟着弹到夹住后的位置。
        void DropDragBall()
        {
            dragBall = false;
            Point at = Cursor.Position;
            if (zone != null && !zone.IsDisposed && zone.Visible && zone.Contains(at))
            {
                DropInCloseZone();
                return;
            }
            HideZone();
            // 松手的位置就是球的落点。胶囊从这颗球向右「拉」出来：左侧半圆钉在球上不动，
            // 右侧半圆往右走。右边放不下整块窗口时才整块往左挪——挪的过程放在生长动画里
            // 滑过去（growSlide），看起来就是“一边展开一边滑进来”，不是瞬移。
            Rectangle work = Screen.FromPoint(at).WorkingArea;
            float half = CapsuleHeight * 0.5f;
            Rectangle cur = Bounds;
            int fitLeft = work.Right - Width;
            int left = (int)Math.Round(at.X - half);
            if (left > fitLeft) left = fitLeft;
            if (left < work.Left) left = work.Left;
            int top = (int)Math.Round(at.Y - half);
            if (top > work.Bottom - Height) top = work.Bottom - Height;
            if (top < work.Top) top = work.Top;
            Rectangle final = new Rectangle(left, top, Width, Height);
            // 球在第一帧里必须还在光标下：窗口此刻还在 cur，先按 cur 记下球心
            dragHome = new PointF(
                Math.Max(half, Math.Min(at.X - cur.Left, cur.Width - half)),
                Math.Max(half, Math.Min(at.Y - cur.Top, cur.Height - half)));
            growFit = final;
            growSlide = final.Location != cur.Location;
            growSlideFrom = cur.Location;
            growSlideTo = final.Location;
            growSlideAnim.Jump(growSlide ? 0f : 1f);
            if (growSlide) growSlideAnim.Aim(1f, UiClock.NowMs, GrowSlideMs);
            if (growSlide) Trace.Log("drag slide " + cur.Location + " -> " + final.Location);
            // 球从左边那半圆长出来（不跟着“靠屏幕右半边就镜像”的规则左右横跳）
            growFromLeft = true;
            expanding = true;
            enterCustomHome = true;
            enterHome = dragHome;
            enterEdge = false;
            enterFade.Value = 1f;
            windowAlpha = 1.0;
            ApplyWindowAlpha(1.0);
            // 和 EndMove 一样要清掉：否则 UpdateWindowAlpha 一直把距离当 0，鼠标挪开也不收球
            moving = false;
            dragged = false;
            // 不把 ballMorph 硬拉到 1：手快的话球还没缩完，从当前进度往回长才不跳
            ballMorph.Aim(0f, UiClock.NowMs, ReopenMs);
            UpdateShape();
            Trace.Log("drag: ball -> capsule " + final);
        }

        void EndMove()
        {
            if (mode == Mode.Capsule)
            {
                capsuleRect = Bounds;
                panelRect = PanelRectFor(capsuleRect);
            }
            else if (mode == Mode.Panel)
            {
                // 面板被拖走以后，胶囊得跟着面板的底边落在新位置
                // 否则一收起设置，窗口会跳回拖动前的老地方
                panelRect = Bounds;
                capsuleRect = new Rectangle(Location.X, Bounds.Bottom - CapsuleHeight,
                    CapsuleWidth, CapsuleHeight);
            }
            Prefs.Where = AnchorPoint();
            ScheduleSave();
            // 拖动结束后必须把这两个标志清掉，否则 UpdateWindowAlpha 会一直把距离当成 0
            // 鼠标挪开也不会再渐隐。弹窗的位置由每 TrackPopups 追，不在这里瞬移
            moving = false;
            dragged = false;
            Trace.Log("moved " + Location.X + "," + Location.Y);
        }

        // 记住的永远是胶囊的位置：面板态（或形变中）存的是同一块底边的左上角
        Point AnchorPoint()
        {
            // 从球展开时让出去的 growShift 只是“看着”的偏移：窗口还停在让位后那一格时
            // 把它加回去，这样 settings.ini 里记的仍是原来的 x。面板态 / 已经被拖走的不加
            // （面板自己会为了留在屏内横向夹一次，那个才是它真正的家）。
            int x = Location.X;
            if (mode == Mode.Capsule && growShift != 0 && Location.X == growSpotX) x += growShift;
            if (mode == Mode.Capsule) return new Point(x, Location.Y);
            return new Point(x, Bounds.Bottom - CapsuleHeight);
        }

        void SetOpacityFromX(int x)
        {
            CapsuleUi u = Capsule();
            // 和 Capsule() 里同一条行程：圆心在两个圆头圆心之间走，拖到端点正好 0 / Cap。
            float span = Math.Max(1f, u.Travel.Width - u.ThumbInset * 2f);
            float raw = (x - (u.Travel.Left + u.ThumbInset)) * Prefs.Cap / span;
            raw = Math.Max(0f, Math.Min(Prefs.Cap, raw));
            opacityFocus = opacityShow = raw;
            int next = (int)Math.Round(raw);
            if (next != Prefs.Opacity)
            {
                Prefs.Opacity = next;
                ReengageFilter();
                ScheduleSave();
            }
            Redraw();
        }

        // 滑块按住拖动：以轨道两端圆心 0/100%；拖出轨道时数值夹在端点，
        // 额外空转由 DragOverspinAngle 按“越过端点多远”单独算
        void SetFromTrack(RectangleF track, int x, bool first)
        {
            float radius = Panel().ThumbR;
            float raw = (x - track.Left - radius) / Math.Max(1f, track.Width - radius * 2f);
            float t = Ease.Clamp01(raw);
            if (first) SetFlash(100f * t);
            else SetWheelSens(MinSens + (MaxSens - MinSens) * t);
        }

        // 越过滑块端点后继续拖：同一速度系数 150/(150+角度) 积分出来的角度。
        // 返回带符号角度：右端为正、左端为负；未越过端点返回 0。
        float DragOverspinAngle(RectangleF track, float radius, int x)
        {
            float left = track.Left + radius, right = track.Right - radius;
            float over = x > right ? x - right : (x < left ? left - x : 0f);
            if (over <= 0f) return 0f;
            // 拖动滚转比原来快 30%：同一段越界距离换来的角度 ×1.3
            float angle = GearMotion.DragAngle(over * 1.3f / F);
            return x > right ? angle : -angle;
        }

        // 滚轮：胶囊态光标在窗口 10px 内就能调；设置态整条滑条带都认
        // 不用先把光标精准怼到 6px 的细条上（以前那样看起来就像“必须先点一下”）
        bool OnWheel(int x, int y, int delta)
        {
            if (closing || !Visible || WindowState == FormWindowState.Minimized) return false;
            tickGap = GapFast;
            Point p = new Point(x, y);

            // “其他设置”是独立窗口，全局滚轮钩子收不到它的焦点；按屏幕坐标转给它
            if (other != null && !other.IsDisposed && !other.Retracting &&
                other.Visible && other.Bounds.Contains(p))
                return other.HandleWheel(delta);

            // “自定义滑块”同理：它不抢焦点，滚轮到不了它，这里按屏幕坐标转进去
            if (custom != null && !custom.IsDisposed && !custom.Retracting &&
                custom.Visible && custom.Bounds.Contains(p))
                return custom.HandleWheel(delta, p);

            if (mode == Mode.Panel)
            {
                if (!Bounds.Contains(p)) return false;
                Point local = PointToClient(p);
                // 左下角那颗装饰齿轮：光标压在它身上时滚轮直接拿来搓它，
                // 不碰任何滤镜数值
                if (DecoGearAt(local))
                {
                    SpinDecoGear(delta);
                    return true;
                }
                // 只操作当前被锁定的那条滑条：鼠标不在任何一条的感应带里，
                // 或者落在按钮区，滚轮就交还给别处，不再按 Y 坐标硬分上下半区。
                Zone slider = SliderAt(local);
                if (slider == Zone.None) return false;
                // 一格 10%：0~100% 的浓度正好十格走满，滚起来和“十档”对得上
                int step = WheelSign(delta) * 10;
                if (slider == Zone.Sens)
                {
                    float before = flashFocus;
                    flashFocus = Math.Max(0f, Math.Min(100f, before + step));
                    if (Math.Abs(flashFocus - before) < 0.001f)
                    {
                        sensBump = 1f;   // 到顶/到底：数值文字闪一下，齿轮按线性减速空
                        // 空转方向必须和数值往哪边走一致，不能拿原始的 delta 当方向：
                        // 开了滚轮反转时 delta 的符号和数值方向是反的，直接传 delta
                        // 会让齿轮在到顶那一下倒着转（转到顶就“反方向”）。
                        sensOverspin = GearMotion.Nudge(sensOverspin, WheelSign(delta), OverspinStep);
                        sensWheelAt = UiClock.NowMs;
                    }
                }
                else
                {
                    // 灵敏度一格正好 0.1×，和显示的一位小数对齐
                    float before = wheelSensFocus;
                    wheelSensFocus = Math.Max(MinSens,
                        Math.Min(MaxSens, before + (step > 0 ? 0.1f : -0.1f)));
                    if (Math.Abs(wheelSensFocus - before) < 0.0005f)
                    {
                        capBump = 1f;    // 到顶/到底：数值文字闪一下，齿轮按线性减速空
                        capOverspin = GearMotion.Nudge(capOverspin, WheelSign(delta), OverspinStep);
                        capWheelAt = UiClock.NowMs;
                    }
                }
                Trace.Log("wheel panel " + (slider == Zone.Sens ? "flash" : "sens") +
                          " y=" + (int)local.Y + " flash=" + ((int)Math.Round(flashFocus)) +
                          " sens=" + wheelSensFocus.ToString("0.0"));
                return true;
            }
            if (mode != Mode.Capsule) return false;
            if (PopupAt(p)) return false;
            if (DistanceToWindow(p) > UiScale.Px(WheelNearPx)) return false;
            StepOpacity(delta);
            adjustPulse = 1f;
            wheelPulse = 1f;   // 单独记一笔：这次是滚轮改的（DrawCapsule 里据此收圆、压暗光圈）
            return true;
        }

        bool PopupAt(Point p)
        {
            return (custom != null && !custom.IsDisposed && custom.Bounds.Contains(p)) ||
                   (help != null && !help.IsDisposed && help.Bounds.Contains(p)) ||
                   (other != null && !other.IsDisposed && other.Bounds.Contains(p));
        }

        // 左下装饰齿轮的可碰区：比画出来的略大一圈，滚轮搓起来不费劲
        bool DecoGearAt(Point local)
        {
            PanelUi u = Panel();
            float reach = u.GearRadius + GearHotGrowDip * F * pivotHot + UiScale.Px(4);
            float dx = local.X - u.Gear.X, dy = local.Y - u.Gear.Y;
            return dx * dx + dy * dy <= reach * reach;
        }

        // 滚轮搓齿轮：每格 45°，取模后一直停在搓到的角度
        void SpinDecoGear(int delta)
        {
            decoWheel = (decoWheel + (delta > 0 ? 45f : -45f)) % 360f;
            Trace.Log("deco gear wheel " + ((int)Math.Round(decoWheel)));
            Redraw();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape)
            {
                if (mode == Mode.Panel) ClosePanel();
                else if (mode == Mode.Capsule) DismissWindow();
            }
            else if (mode == Mode.Capsule && (e.KeyCode == Keys.Left || e.KeyCode == Keys.Down)) OpacityValue--;
            else if (mode == Mode.Capsule && (e.KeyCode == Keys.Right || e.KeyCode == Keys.Up)) OpacityValue++;
            else if (mode == Mode.Capsule && e.KeyCode == Keys.Home) OpacityValue = 0;
            else if (mode == Mode.Capsule && e.KeyCode == Keys.End) OpacityValue = Prefs.Cap;
        }

        // ---- 图标 --------------------------------------------------------------

        void UpdateLogo(bool force)
        {
            long now = UiClock.NowMs;
            if (!force && now - logoAt < LogoThrottleMs) return;
            // 动图不跟着逐帧换托盘/任务栏图标：那会把通知区图标刷出残影，也没人看得清
            if (!force && logos.CurrentArt != null && logos.CurrentArt.Animated &&
                logoVersion == logos.Version) return;
            CapsuleUi u = Capsule();
            if (!force && Math.Abs(thumbMorph - logoMorph) < 0.0005f &&
                Math.Abs(u.Spin - logoSpin) < 0.05f && logoVersion == logos.Version) return;
            logoAt = now;
            logoMorph = thumbMorph;
            logoSpin = u.Spin;
            logoVersion = logos.Version;
            Skin.Logo.Install(this, u.Ratio, thumbMorph, 1f, u.Spin, u.Spin * 2f, 1f,
                logos.Current, ref logoHandle, ref logoIcon);
        }

        // ---- 位置 / 退 -------------------------------------------------------

        void ScheduleSave() { saveDue = UiClock.NowMs + SaveDebounceMs; }

        void FlushSave()
        {
            if (saveDue < 0 || UiClock.NowMs < saveDue) return;
            saveDue = -1;
            Prefs.Save();
        }

        void PlaceInitialWindow()
        {
            if (startAtCursor)
            {
                // 第 8 条：双击 exe 时从鼠标当前位置“生成球”再展开，
                // 所以窗口先按一颗球摆在光标上（OnShown 里会藏掉再长出来）
                Point cursor = Cursor.Position;
                Rectangle carea = Screen.FromPoint(cursor).WorkingArea;
                Trace.Log("position cursor " + cursor.X + "," + cursor.Y);
                Location = new Point(
                    Math.Max(carea.Left, Math.Min(cursor.X - CapsuleHeight / 2, carea.Right - CapsuleWidth)),
                    Math.Max(carea.Top, Math.Min(cursor.Y - CapsuleHeight / 2, carea.Bottom - CapsuleHeight)));
                return;
            }

            Point? saved = Prefs.Where;
            if (saved.HasValue)
            {
                Trace.Log("position restored " + saved.Value.X + "," + saved.Value.Y);
                Location = ClampToArea(saved.Value);
                return;
            }

            // 屏幕水平正中，垂直落在工作区 3/4 高度：中下方、不挡视线
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            Point location = new Point(
                area.Left + area.Width / 2 - Width / 2,
                area.Top + (int)Math.Round(area.Height * 0.75) - Height / 2);
            Trace.Log("position default " + location.X + "," + location.Y);
            Location = ClampToArea(location);
        }

        Point ClampToArea(Point location)
        {
            Screen screen = Screen.FromPoint(new Point(location.X + Width / 2, location.Y + Height / 2));
            Rectangle area = screen.WorkingArea;
            return new Point(
                Math.Max(area.Left, Math.Min(location.X, area.Right - Width)),
                Math.Max(area.Top, Math.Min(location.Y, area.Bottom - Height)));
        }

        public void ExitApplication()
        {
            if (closing) return;
            closing = true;
            ClosePopups();
            Trace.Log("exit: filter fade " + ExitFadeMs + "ms");
            SetFilterTarget(0.0, ExitFadeMs);
            if (filterAlpha <= 0.0005) FinishExit();
        }

        void FinishExit()
        {
            if (IsDisposed) return;
            Trace.Log("exit: closed");
            StopPump();
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // 只有“退出”（和关机）才真的关窗口；Alt+F4 / X 都只是收窗口
            if (!closing && e.CloseReason != CloseReason.WindowsShutDown)
            {
                e.Cancel = true;
                Trace.Log("close requested: reason " + e.CloseReason);
                DismissWindow();
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            Prefs.Where = AnchorPoint();
            Prefs.Save();
            if (ball != null) { ball.CloseBall(); ball = null; }
            if (logoHandle != IntPtr.Zero) NativeMethods.DestroyIcon(logoHandle);
            logoHandle = IntPtr.Zero;
            if (logoIcon != null) { logoIcon.Dispose(); logoIcon = null; }
            BrightnessKeys.Uninstall();
            WheelHook.Handler = null;
            WheelHook.Uninstall();
            logos.Dispose();
            if (flash != null) flash.Dispose();
            if (!overlay.IsDisposed) overlay.Close();
            base.OnFormClosed(e);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (mode == Mode.Capsule) ResetWindowAlpha_silent();
            UpdateShape();
            if (WindowState != FormWindowState.Minimized && IsHandleCreated) KeepAbove();
        }

        void ResetWindowAlpha_silent()
        {
            if (mode != Mode.Capsule) return;
            engaged = false;
            awayAt = -1;
            if (windowAlpha < 1.0) windowAlpha = 1.0;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_TICK)
            {
                Interlocked.Exchange(ref tickPending, 0);
                Trace.Beat();
                OnTick();
                return;
            }
            if (Instance.ActivateMessage != 0 && m.Msg == Instance.ActivateMessage)
            {
                // 又有人双击了 exe：回一个事件，把已经在跑的亮度窗叫出来。
                Trace.SetPhase("activate");
                Instance.Acknowledge();
                try { BeginInvoke(new Action(Recall)); }
                catch (InvalidOperationException) { }
                return;
            }
            if (m.Msg == 0x0006 || m.Msg == 0x001C || m.Msg == 0x0086 || m.Msg == 0x0018)
            {
                // 切窗口的必经消息：和 paint ext 一起看，就能分清到底是“被激活”
                // 还是“被遮挡又露出来”引起的重画。0x0006 激活体、0x001C 激活应用、
                // 0x0086 非客户区激活、0x0018 显示/隐藏。
                Trace.Log("wnd msg=0x" + m.Msg.ToString("X4") + " w=" + m.WParam +
                          " mode=" + mode + " alpha=" + Opacity.ToString("0.00"));
                // 切窗口这一下正是层级最容易被打乱的时候：整屏遮罩和本窗口同为
                // TOPMOST，系统可能把遮罩摆到我们上面一帧，看起来就是“窗口突然变暗”。
                // 收到激活/显示消息就立刻把本窗口（和球、弹窗）抬回 TOPMOST，
                // 不等那 25 秒一次的兜底，暗一下的窗口就短到看不见。
                if (!closing && Visible && IsHandleCreated) KeepAbove();
            }
            if (m.Msg == 0x0014)   // WM_ERASEBKGND：用底色真刷一遍，别只 1 留下白底
            {
                using (Graphics g = Graphics.FromHdc(m.WParam)) g.Clear(Skin.BodyBottom);
                m.Result = (IntPtr)1;
                return;
            }
            if (m.Msg == 0x007E)   // WM_DISPLAYCHANGE
            {
                overlay.FitToVirtualScreen();
                Location = ClampToArea(Location);
            }
            else if (m.Msg == 0x0232)   // WM_EXITSIZEMOVE
            {
                Point clamped = ClampToArea(Location);
                if (clamped != Location) Location = clamped;
                EndMove();
            }
            else if (m.Msg == 0x020A)   // WM_MOUSEWHEEL：全局钩子偶尔抢不到，这里兜底
            {
                long wp = m.WParam.ToInt64();
                long lp = m.LParam.ToInt64();
                int delta = (short)((wp >> 16) & 0xFFFF);
                int sx = (short)(lp & 0xFFFF);
                int sy = (short)((lp >> 16) & 0xFFFF);
                if (delta != 0 && OnWheel(sx, sy, delta))
                {
                    m.Result = IntPtr.Zero;
                    return;
                }
            }
            else if (m.Msg == 0x0005 && (int)m.WParam == 1)   // WM_SIZE / SIZE_MINIMIZED
            {
                // Win+D、任务栏缩略图右键“最小化”、Aero Peek 之类会把我们最小化到
                // -25600,-25600：任务栏一旦被盖住就再也点不回来。这里立刻还原成胶囊，
                // 再按“收起”处理——贴边变球，否则藏进托盘。
                if (!closing)
                {
                    try { BeginInvoke(new Action(MinimizeRescue)); }
                    catch (InvalidOperationException) { } // 句柄正在销毁
                }
            }
            base.WndProc(ref m);
        }

        void MinimizeRescue()
        {
            if (closing || IsDisposed || !Visible) return;
            if (mode == Mode.Balling) return;
            Trace.Log("minimized by shell -> rescue");
            try { WindowState = FormWindowState.Normal; } catch { }
            if (mode == Mode.Capsule)
            {
                try { FitCapsule(); } catch { }
            }
            CollapseToBall();
        }
    }
}
