// 入口与基础设施：Program / 单实例、Prefs(ini)、缓动与时钟、DPI、Win32 + GDI 封装、
// 滚轮钩子，以及真正盖在屏幕上的 OverlayForm。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace ScreenDimmer
{
    // 诊断日志：默认写在设置文件旁边（Prefs.Folder，通常是 %APPDATA%\ScreenDimmer，
    // 那里写不了就跟着设置一起退到 exe 同级目录或 %TEMP%），超过 1MB 下次启动换新文件。
    // 出问题直接看最后几行就知道卡在哪一步。SCREEN_DIMMER_TRACE 可以指定别的路径，
    // 设成 off 就完全不写盘。日志只在事件上打点，不按帧刷。
    static class Trace
    {
        const long Limit = 1024L * 1024L;

        static readonly object gate = new object();
        static string path;
        static bool resolved;
        static bool disabled;
        static volatile string phase = "boot";
        static long beats;
        static long beatMs = -1;
        static int fails;

        internal static string FilePath { get { return Resolve(); } }
        internal static string Phase { get { return phase; } }
        internal static void SetPhase(string value) { phase = value; }

        // 命令行 --trace <path>：环境变量在某些启动方式下传不进来，留一条更硬的路。
        internal static void ForcePath(string custom)
        {
            if (string.IsNullOrEmpty(custom)) return;
            lock (gate)
            {
                try
                {
                    string parent = Path.GetDirectoryName(custom);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                }
                catch { }
                path = custom;
                resolved = true;
                disabled = false;
                fails = 0;
            }
        }

        // 界面线程每消化一次 WM_TICK 就戳一下：看门狗靠这个数判断界面还活着没有。
        internal static void Beat()
        {
            Interlocked.Increment(ref beats);
            Interlocked.Exchange(ref beatMs, UiClock.NowMs);
        }

        internal static long Beats { get { return Interlocked.Read(ref beats); } }
        internal static long BeatMs { get { return Interlocked.Read(ref beatMs); } }

        static string Resolve()
        {
            if (resolved) return path;
            lock (gate)
            {
                if (resolved) return path;
                resolved = true;
                string custom = Environment.GetEnvironmentVariable("SCREEN_DIMMER_TRACE");
                if (custom != null &&
                    (custom.Equals("off", StringComparison.OrdinalIgnoreCase) || custom == "0"))
                {
                    disabled = true;
                    return null;
                }
                path = custom;
                try
                {
                    if (string.IsNullOrEmpty(path))
                    {
                        // 跟着设置文件走：那个目录已经用试写探过，一定是能写的。
                        path = Path.Combine(Prefs.Folder, "trace.log");
                    }
                    else
                    {
                        string parent = Path.GetDirectoryName(path);
                        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    }
                    FileInfo info = new FileInfo(path);
                    if (info.Exists && info.Length > Limit)
                    {
                        string old = path + ".old";
                        try { File.Delete(old); } catch { }
                        try { File.Move(path, old); } catch { }
                    }
                }
                catch { disabled = true; return null; }
                return path;
            }
        }

        internal static void Log(string message)
        {
            string target = Resolve();
            if (disabled || string.IsNullOrEmpty(target)) return;
            string line = DateTime.Now.ToString("HH:mm:ss.fff ") + message + "\r\n";
            lock (gate)
            {
                // 同一份 trace 可能同时被两个实例写（双击第二次也会落到同一个文件），
                // 撞上共享冲突就退一步重来，不能因为一次抢不到就把整轮日志永久关掉。
                for (int i = 0; i < 6; i++)
                {
                    try
                    {
                        File.AppendAllText(target, line);
                        return;
                    }
                    catch (IOException)
                    {
                        Thread.Sleep(3 + i * 2);
                    }
                    catch (UnauthorizedAccessException)
                    {
                        Thread.Sleep(3 + i * 2);
                    }
                    catch (Exception)
                    {
                        disabled = true;
                        return;
                    }
                }
                if (++fails > 200) disabled = true;
            }
        }
    }

    // 界面线程看门狗。滚轮和亮度键两个全局钩子都挂在界面线程上：界面一卡，
    // 整台机器的鼠标键盘都得排队等我们返回，看起来就是“整个桌面死了”。
    // 这里用心跳判断界面是不是停了，停了先记现场（卡在哪一步、多久），
    // 卡满 6 秒就把钩子摘掉，让系统先活过来——宁可失去滚轮，也别把人锁死。
    static class Watchdog
    {
        static volatile bool stopped;

        internal static void Start()
        {
            Thread thread = new Thread(Loop);
            thread.IsBackground = true;
            thread.Name = "watchdog";
            thread.Priority = ThreadPriority.BelowNormal;
            thread.Start();
        }

        internal static void Stop() { stopped = true; }

        static void Loop()
        {
            long seen = -1;
            long quiet = UiClock.NowMs;
            long stalledAt = 0;
            bool released = false;
            while (!stopped)
            {
                Thread.Sleep(250);
                long beat = Trace.BeatMs;
                // 界面还没跑起来（或者已经退出了）时谈不上卡住，别误报。
                if (beat < 0)
                {
                    quiet = UiClock.NowMs;
                    seen = Trace.Beats;
                    continue;
                }
                long beats = Trace.Beats;
                long now = UiClock.NowMs;
                if (beats != seen)
                {
                    if (stalledAt > 0)
                        Trace.Log("watch: ui back after " + (now - stalledAt) + "ms phase=" + Trace.Phase);
                    stalledAt = 0;
                    seen = beats;
                    quiet = now;
                    continue;
                }
                long idle = now - quiet;
                if (stalledAt == 0 && idle >= 2500)
                {
                    // 从最后一次心跳算起，才是真正的卡了多久
                    stalledAt = quiet;
                    Trace.Log("watch: ui stalled " + idle + "ms phase=" + Trace.Phase);
                }
                if (!released && stalledAt > 0 && now - stalledAt >= 6000)
                {
                    released = true;
                    try { BrightnessKeys.Uninstall(); } catch { }
                    try { WheelHook.Uninstall(); } catch { }
                    Trace.Log("watch: released input hooks after " + (now - stalledAt) +
                              "ms phase=" + Trace.Phase + " (restart to re-arm)");
                }
            }
        }
    }

    // 单调毫秒时钟，不受系统时间调整影响。
    static class UiClock
    {
        static readonly Stopwatch watch = Stopwatch.StartNew();
        internal static long NowMs { get { return watch.ElapsedMilliseconds; } }

        // 齿轮的基础自转：恒定 60°/s，顺时针（GDI+ 的正角就是顺时针）。
        // 用绝对时钟算而不是自己累加：面板、胶囊、悬浮球、收缩/展开各段过渡共用
        // 同一条时间轴，状态切换时不用把角度传过去，鼠标靠近/离开/收成球也不会
        // 让这条基础速度变快变慢，它只和各自的额外转动叠加。
        internal const float GearDegPerSec = 60f;
        internal static float GearBase(long now)
        {
            long ms = ((now % 6000L) + 6000L) % 6000L;  // 60°/s 的周期正好 6 秒一圈
            return ms * (GearDegPerSec / 1000f);
        }
    }

    // 自动化探针：桌面被锁/沙箱里 SetCursorPos 无效时，用环境变量伪造光标，
    // 只影响悬停动画的取样点，真实鼠标路径不变。
    static class UiProbe
    {
        static readonly bool hasPoint;
        static readonly Point point;

        static UiProbe()
        {
            string s = Environment.GetEnvironmentVariable("SCREEN_DIMMER_CURSOR");
            if (string.IsNullOrEmpty(s)) return;
            string[] parts = s.Split(',');
            int x, y;
            if (parts.Length == 2 && int.TryParse(parts[0], out x) && int.TryParse(parts[1], out y))
            {
                point = new Point(x, y);
                hasPoint = true;
            }
        }

        internal static Point Client(Form form)
        {
            return form.PointToClient(hasPoint ? point : Cursor.Position);
        }

        // 屏幕坐标版：探针给的坐标本来就是屏幕坐标，直接还回去。
        internal static Point Screen(Form form)
        {
            return hasPoint ? point : Cursor.Position;
        }
    }

    // 缓动：所有动画都走这里，省得每个状态再记一遍起点、终点和时间戳。
    static class Ease
    {
        internal static float Clamp01(float t) { return t < 0f ? 0f : (t > 1f ? 1f : t); }

        internal static float Smooth(float t)
        {
            t = Clamp01(t);
            return t * t * (3f - 2f * t);
        }

        // 1-(1-t)^3：每帧每个动画都要算一次，Math.Pow 太贵了，
        // 三次连乘结果在 float 精度内完全一样，肉眼更看不出来。
        internal static float OutCubic(float t)
        {
            float u = 1f - Clamp01(t);
            return 1f - u * u * u;
        }

        // 指数趋近，和帧率无关；差到 0.002 以内直接吸附。
        internal static bool Follow(ref float value, float target, double dt, double tau)
        {
            float gap = target - value;
            if (Math.Abs(gap) <= 0.002f)
            {
                if (value == target) return false;
                value = target;
                return true;
            }
            value += gap * (1f - (float)Math.Exp(-dt / tau));
            return true;
        }

        internal static float Lerp(float from, float to, float t) { return from + (to - from) * t; }
    }

    // 齿轮转到头后的空转：继续同向转时速度系数 = max(1 - 已超出角度/180, 0)，
    // 越转越慢，到 180° 彻底停住（这是用户表里写死的系数，四个齿轮共用）。
    // 反向回来时仍全速，免得卡在极限角度上回不了正。
    // 拖动不用逐事件累加，而是把同一速度系数积分成解析式 DragAngle(越过端点的距离)，
    // 这样同样的拖动距离无论拆成多少帧，最终角度都一致。
    static class GearMotion
    {
        internal const float OverspinMax = 180f;
        // 拖动越过端点 1dip 对应的“满速角度增量”，和滚轮 step 的手感独立
        internal const float DragDegPerDip = 1f;

        // max(1 - 靠近边缘后的额外旋转角度/180, 0)
        internal static float Rate(float extra)
        {
            float gone = extra < 0f ? -extra : extra;
            float rate = 1f - gone / OverspinMax;
            return rate < 0f ? 0f : rate;
        }

        internal static float Nudge(float angle, int delta, float step)
        {
            if (delta == 0) return angle;
            float dir = delta > 0 ? 1f : -1f;
            float have = angle * dir;          // 同向已经空转掉的角度
            if (have >= OverspinMax) return angle;
            float rate = have <= 0f ? 1f : Rate(have);
            angle += dir * step * rate;
            return Math.Max(-OverspinMax, Math.Min(OverspinMax, angle));
        }

        // 拖动越过端点 overDip 时的空转角度（始终为正，方向由调用方给符号）
        internal static float DragAngle(float overDip)
        {
            if (overDip <= 0f) return 0f;
            // 对 da/dd = k·max(1 - a/180, 0) 积分：a = 180·(1 - e^(-k·d/180))
            float max = OverspinMax;
            float angle = max * (1f - (float)Math.Exp(-DragDegPerDip * overDip / max));
            return Math.Min(max, angle);
        }
    }

    // 空闲时把工作集还给系统：任务管理器里看到的内存会明显回落，页面按需再调回。
    // 这个调用是同步的，机器忙/磁盘慢的时候能卡上几秒，所以丢到后台线程去做，
    // 界面线程只负责说要修剪。同一时间最多排一次。
    static class MemTrim
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern IntPtr GetCurrentProcess();
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);

        static int queued;

        internal static void Now()
        {
            if (Interlocked.Exchange(ref queued, 1) == 1) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1)); }
                catch { }
                Interlocked.Exchange(ref queued, 0);
            });
        }
    }

    // 一段定时缓动：从当前值走到目标值，到点吸附。
    sealed class Anim
    {
        internal float Value, From, To;
        internal long Start;
        // 曲线：默认 OutCubic（起步最快、尾巴很长）；Soft=true 走 smoothstep，
        // 两头都慢、中间快 —— 设置窗口这类"整块长大"的动作要的是后者。
        internal bool Soft;
        float dur;
        bool running;

        internal static Anim At(float value)
        {
            return At(value, false);
        }

        internal static Anim At(float value, bool soft)
        {
            return new Anim { Value = value, From = value, To = value, Soft = soft };
        }

        internal void Aim(float target, long now, float ms)
        {
            From = Value;
            To = target;
            Start = now;
            dur = Math.Max(1f, ms);
            running = true;
        }

        internal bool Step(long now)
        {
            if (!running) return false;
            float t = (now - Start) / dur;
            if (t >= 1f)
            {
                Value = To;
                running = false;
            }
            else Value = From + (To - From) * (Soft ? Ease.Smooth(t) : Ease.OutCubic(t));
            return true;
        }

        internal bool Running { get { return running; } }

        // 这条曲线还有多少毫秒走完（没在跑就是 0）：给“下一段提前一点搭上来”用
        internal float Remaining(long now)
        {
            if (!running) return 0f;
            float left = dur - (now - Start);
            return left < 0f ? 0f : left;
        }

        // 直接落到目标值：形变已经把画面画到位了，收尾时别再开一段动画
        internal void Jump(float value)
        {
            Value = From = To = value;
            running = false;
        }
    }

    // Windows 默认的定时器精度是 15.6ms，16ms 的 Timer 会被系统取整成
    // 15.6/31.2 交替触发——这就是展开动画只有 40fps、还一顿一顿的根因。
    // 动画期间把系统定时器精度提到 1ms，16ms 的 tick 才能稳定落在 60fps；
    // 回到胶囊静止就退回去，免得一直挂着 1ms 定时器耗电。
    static class HiRes
    {
        [System.Runtime.InteropServices.DllImport("winmm.dll")]
        static extern uint timeBeginPeriod(uint ms);
        [System.Runtime.InteropServices.DllImport("winmm.dll")]
        static extern uint timeEndPeriod(uint ms);

        static bool on;
        static bool wantMain, wantExtra;

        // 主窗口和悬浮球各要一份精度，谁都不能直接把另一个人的 1ms 关掉
        static void Apply()
        {
            bool want = wantMain || wantExtra;
            if (want == on) return;
            on = want;
            try
            {
                if (want) timeBeginPeriod(1);
                else timeEndPeriod(1);
            }
            catch { }
        }

        internal static void Set(bool want)
        {
            if (want == wantMain) return;
            wantMain = want;
            Apply();
        }

        internal static void SetExtra(bool want)
        {
            if (want == wantExtra) return;
            wantExtra = want;
            Apply();
        }
    }

    // 96 DPI 设计尺寸 → 物理像素。
    static class UiScale
    {
        static float factor;

        internal static float Factor
        {
            get
            {
                if (factor > 0f) return factor;
                try { using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) factor = g.DpiX / 96f; }
                catch { }
                if (factor <= 0f || float.IsNaN(factor) || float.IsInfinity(factor)) factor = 1f;
                factor = Math.Max(0.75f, Math.Min(3f, factor));
                return factor;
            }
            set { factor = value; }
        }

        internal static int Px(double value) { return (int)Math.Round(value * Factor); }
    }

    // 画图小工具：把 using(...) 那层样板收掉，画代码里只剩形状和颜色。
    static class Ink
    {
        internal static GraphicsPath Round(RectangleF r, float radius)
        {
            float d = Math.Min(Math.Max(1f, radius * 2f), Math.Min(r.Width, r.Height));
            GraphicsPath path = new GraphicsPath();
            if (d <= 2f)
            {
                path.AddRectangle(r);
                return path;
            }
            path.AddArc(r.Left, r.Top, d, d, 180f, 90f);
            path.AddArc(r.Right - d, r.Top, d, d, 270f, 90f);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0f, 90f);
            path.AddArc(r.Left, r.Bottom - d, d, d, 90f, 90f);
            path.CloseFigure();
            return path;
        }

        // 逐角版本：flatLeft / flatRight 那一侧的两个角收成直角（留 1.2px 的极小倒角，
        // GDI+ 不接受半径 0 的弧）。两块板并排时，两侧的圆弧中间会空出一道月牙形的洞，
        // 背后是亮窗口就露成"白边"；接缝那一侧收成直角后，两块板中间只剩一条笔直的缝。
        // 目前没有调用点：接缝改用 SeamForm 垫在缝底下，两块板的圆角全部保留。
        internal static GraphicsPath Round(RectangleF r, float radius, bool flatLeft, bool flatRight)
        {
            if (!flatLeft && !flatRight) return Round(r, radius);
            float d = Math.Min(Math.Max(2f, radius * 2f), Math.Min(r.Width, r.Height));
            float l = flatLeft ? 1.2f : d;
            float t = flatRight ? 1.2f : d;
            GraphicsPath path = new GraphicsPath();
            path.AddArc(r.Left, r.Top, l, l, 180f, 90f);
            path.AddArc(r.Right - t, r.Top, t, t, 270f, 90f);
            path.AddArc(r.Right - t, r.Bottom - t, t, t, 0f, 90f);
            path.AddArc(r.Left, r.Bottom - l, l, l, 90f, 90f);
            path.CloseFigure();
            return path;
        }

        // 窗口轮廓：胶囊时正好是两端半圆（h=2r），长成面板时同一半径把四角倒圆。
        // inset 只在左侧留出形变余量，平时传 0。
        internal static GraphicsPath Body(float w, float h, float radius, float inset)
        {
            float pad = 0.5f;
            float width = Math.Max(2f, w - pad * 2f - inset);
            float height = Math.Max(2f, h - pad * 2f);
            return Round(new RectangleF(pad + inset, pad, width, height),
                Math.Min(radius, Math.Min(width, height) / 2f));
        }

        internal static void Fill(Graphics g, GraphicsPath path, Brush brush)
        {
            using (brush) g.FillPath(brush, path);
        }

        internal static void Fill(Graphics g, GraphicsPath path, Color color)
        {
            using (SolidBrush brush = new SolidBrush(color)) g.FillPath(brush, path);
        }

        internal static void Edge(Graphics g, GraphicsPath path, Color color, float width)
        {
            using (Pen pen = new Pen(color, width)) g.DrawPath(pen, path);
        }

        internal static void Rect(Graphics g, RectangleF r, Color color)
        {
            using (SolidBrush brush = new SolidBrush(color)) g.FillRectangle(brush, r);
        }

        internal static Color Mix(Color from, Color to, float t)
        {
            if (t <= 0f) return from;
            if (t >= 1f) return to;
            return Color.FromArgb(
                (int)Math.Round(from.A + (to.A - from.A) * t),
                (int)Math.Round(from.R + (to.R - from.R) * t),
                (int)Math.Round(from.G + (to.G - from.G) * t),
                (int)Math.Round(from.B + (to.B - from.B) * t));
        }

        internal static Color Alpha(Color c, float a)
        {
            int v = (int)Math.Round(c.A * Ease.Clamp01(a));
            return Color.FromArgb(v, c.R, c.G, c.B);
        }

        // 单行文字，垂直居中；shadow 给深色底上的一层 1px 暗影。
        internal static void Text(Graphics g, string text, Font font, Color color,
            RectangleF rect, StringAlignment align, bool shadow)
        {
            if (string.IsNullOrEmpty(text)) return;
            using (StringFormat format = new StringFormat(StringFormatFlags.NoWrap))
            {
                format.Alignment = align;
                format.LineAlignment = StringAlignment.Center;
                format.Trimming = StringTrimming.EllipsisCharacter;
                if (shadow)
                    using (SolidBrush brush = new SolidBrush(Color.FromArgb(color.A * 45 / 100, 0, 0, 0)))
                        g.DrawString(text, font, brush, new RectangleF(rect.X, rect.Y + 1f, rect.Width, rect.Height), format);
                using (SolidBrush brush = new SolidBrush(color))
                    g.DrawString(text, font, brush, rect, format);
            }
        }
    }

    // 极简 ini：一行一个 key=value。位置和偏好都住在一个文件里。
    sealed class Ini
    {
        readonly Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        internal static Ini Read(string path)
        {
            Ini ini = new Ini();
            try
            {
                foreach (string line in File.ReadAllLines(path))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    ini.map[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                }
            }
            catch { }
            return ini;
        }

        internal bool Has(string key) { return map.ContainsKey(key); }

        internal int Int(string key, int fallback)
        {
            string text;
            int value;
            if (map.TryGetValue(key, out text) &&
                int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return value;
            return fallback;
        }

        internal float Float(string key, float fallback)
        {
            string text;
            float value;
            if (map.TryGetValue(key, out text) &&
                float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return value;
            return fallback;
        }

        internal bool Bool(string key, bool fallback)
        {
            string text;
            if (!map.TryGetValue(key, out text)) return fallback;
            text = text.Trim().ToLowerInvariant();
            return text == "1" || text == "true" || text == "yes" || text == "on";
        }

        internal void Set(string key, int value) { map[key] = value.ToString(CultureInfo.InvariantCulture); }
        internal void Set(string key, float value) { map[key] = value.ToString("0.###", CultureInfo.InvariantCulture); }
        internal void Set(string key, bool value) { map[key] = value ? "1" : "0"; }

        internal void Write(string path)
        {
            StringBuilder text = new StringBuilder();
            foreach (KeyValuePair<string, string> pair in map)
                text.Append(pair.Key).Append('=').Append(pair.Value).Append("\r\n");
            File.WriteAllText(path, text.ToString());
        }
    }

    // 所有可调项。数字都用"用户语义"：不透明度是百分数，浓度也是百分数。
    static class Prefs
    {
        internal const int MinOpacityCap = 50;
        internal const int MaxOpacityCap = 85;

        internal static int OpacityCap = MaxOpacityCap;   // 滤镜不透明度上限，50~85
        internal static int Opacity = 30;
        internal static float Sens = 1f;           // 滚轮倍率：基础 8%/格 × 0.5~2（初始 1.0）
        internal static int Flash = 35;            // 自适应屏闪强度，0 = 关
        // 自适应滤镜的采样密集度 ×10：10~30。格边长 = 40px ÷ 密集度（1.0 → 40px、
        // 2.0 → 20px、3.0 → 13px），采样频率 = 10 + 密集度 × 5 Hz（15 / 20 / 25Hz）。
        internal static int DensityTenths = 10;

        internal static float DensityValue { get { return DensityTenths / 10f; } }
        internal static int Cap { get { return OpacityCap; } }
        internal static bool AutoStart;
        internal static bool WheelReverse;         // 滚轮调节反转：所有滑块方向整体取反
        // 自定义滑块的两个外观项：图片再放大/缩小 0.5~2 倍；描一圈 40% 不透明度的 2px 黑边。
        internal static float ArtScale = 1f;
        internal static bool ArtOutline;
        // 悬浮球是常驻形态：没有开关，窗口一收就一定化成贴边的球。
        internal static Point? Where;

        // 自适应屏闪的强度曲线：0 关；20%~50% 正好是旧版"全开"；50% 以上继续加浓，
        // 100% = 基准的 8 倍（局部上限 0.80）；额外压暗那一层内部再压到 4 倍以内。
        internal static float FlashStrength(int percent)
        {
            if (percent <= 0) return 0f;
            if (percent < 20) return percent / 20f;
            if (percent <= 50) return 1f;
            return 1f + (percent - 50) / 50f * 7f;
        }

        internal static int Percent(int value)
        {
            return value < 0 ? 0 : (value > 100 ? 100 : value);
        }

        static string[] Folders()
        {
            string app = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string exe = "";
            try { exe = Path.GetDirectoryName(Application.ExecutablePath); } catch { }
            return new string[]
            {
                app.Length == 0 ? null : Path.Combine(app, "ScreenDimmer"),
                string.IsNullOrEmpty(exe) ? null : Path.Combine(exe, "ScreenDimmer")
            };
        }

        static string picked;
        // 设置是从哪个目录读进来的：保存必须写回同一个地方，否则“改了设置重开又变回去”。
        static string loadedFrom;

        // 只"存在"不够：被沙箱/只读目录挡住时 CreateDirectory 不报错，写入才失败，
        // 所以真正试写一个探针文件，能写才认。
        internal static string Folder
        {
            get
            {
                if (picked != null) return picked;
                // 先认读进来的那个目录：%APPDATA% 里可能有旧档，但真正能写的可能是
                // exe 旁边的 ScreenDimmer；不写回读的地方，设置就会“看起来没保存”。
                if (loadedFrom != null && TryPick(loadedFrom)) return picked;
                foreach (string folder in Folders())
                {
                    if (folder == null) continue;
                    if (TryPick(folder)) return picked;
                }
                picked = Path.GetTempPath();
                return picked;
            }
        }

        internal static string LoadedFrom { get { return loadedFrom; } }

        static bool TryPick(string folder)        {
            try
            {
                Directory.CreateDirectory(folder);
                string probe = Path.Combine(folder, ".probe");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                picked = folder;
                return true;
            }
            catch { return false; }
        }

        internal static string LogoFolder { get { return Path.Combine(Folder, "logos"); } }

        internal static int Clamp(int value) { return value < 0 ? 0 : (value > Cap ? Cap : value); }

        internal static void Load()
        {
            // 两个目录都可能有档（%APPDATA% 和 exe 旁边的 ScreenDimmer）：谁新用谁。
            // 以前固定读第一个，结果写入落到另一个目录时就成了“改了设置重开又变回去”。
            string bestFile = null, bestFolder = null;
            DateTime bestStamp = DateTime.MinValue;
            foreach (string folder in Folders())
            {
                if (folder == null) continue;
                string file = Path.Combine(folder, "settings.ini");
                if (!File.Exists(file)) continue;
                DateTime stamp;
                try { stamp = File.GetLastWriteTimeUtc(file); }
                catch { stamp = DateTime.MinValue; }
                if (bestFile == null || stamp > bestStamp)
                {
                    bestFile = file;
                    bestFolder = folder;
                    bestStamp = stamp;
                }
            }
            if (bestFile != null)
            {
                loadedFrom = bestFolder;   // 保存时写回同一个目录
                picked = null;             // 启动日志可能已先探过别的目录，这里作废重选
                Ini ini = Ini.Read(bestFile);
                OpacityCap = Math.Max(MinOpacityCap,
                    Math.Min(MaxOpacityCap, ini.Int("opacitycap", MaxOpacityCap)));
                Opacity = Clamp(ini.Int("opacity", Opacity));
                // 旧版把"自适应滤镜"和"抗亮度冲击"拆成两个滑条，合并后取两者较大的一个；
                // 更老的版本只有 local/shock 开关，那就翻译成 0% / 35%。
                int oldLocal = ini.Has("localdensity")
                    ? Percent(ini.Int("localdensity", 35))
                    : (ini.Bool("local", true) ? 35 : 0);
                int oldShock = ini.Has("shockstrength")
                    ? Percent(ini.Int("shockstrength", 35))
                    : (ini.Bool("shock", true) ? 35 : 0);
                Flash = ini.Has("flash")
                    ? Percent(ini.Int("flash", Flash))
                    : Math.Max(oldLocal, oldShock);
                AutoStart = ini.Bool("autostart", AutoStart);
                WheelReverse = ini.Bool("wheelreverse", WheelReverse);
                Sens = Math.Max(0.5f, Math.Min(2f, ini.Float("sens", Sens)));
                DensityTenths = Math.Max(10, Math.Min(30,
                    (int)Math.Round(ini.Float("density", 1f) * 10f)));
                // 滚轮基础步长从 16%/格 降到 8%/格（sens=1.0 时一格正好 8%）。
                // 老版本的默认值是 1.1，跟着旧步长一起偏快；这里一次性把它拽回 1.0，
                // 存过 sensbase 之后就是用户自己的选择，不再动。
                if (!ini.Has("sensbase"))
                {
                    if (Math.Abs(Sens - 1.1f) < 0.001f) Sens = 1f;
                    ini.Set("sensbase", 1);
                }
                ArtScale = Math.Max(0.5f, Math.Min(2f, ini.Float("artscale", ArtScale)));
                ArtOutline = ini.Bool("artoutline", ArtOutline);
                int x = ini.Int("x", int.MinValue), y = ini.Int("y", int.MinValue);
                if (x != int.MinValue && y != int.MinValue) Where = new Point(x, y);
                return;
            }

            // 老版本只存了位置，搬过来，窗口不会跳。
            foreach (string folder in Folders())
            {
                if (folder == null) continue;
                string old = Path.Combine(folder, "window.ini");
                if (!File.Exists(old)) continue;
                Ini ini = Ini.Read(old);
                int x = ini.Int("x", int.MinValue), y = ini.Int("y", int.MinValue);
                if (x != int.MinValue && y != int.MinValue) Where = new Point(x, y);
                return;
            }
        }

        internal static void Save()
        {
            Ini ini = new Ini();
            ini.Set("opacity", Opacity);
            ini.Set("opacitycap", OpacityCap);
            ini.Set("flash", Flash);
            ini.Set("density", DensityValue);
            ini.Set("autostart", AutoStart);
            ini.Set("wheelreverse", WheelReverse);
            ini.Set("sens", Sens);
            ini.Set("sensbase", 1);   // 滚轮步长基准版本的标记：老档迁移只做一次
            ini.Set("artscale", ArtScale);
            ini.Set("artoutline", ArtOutline);
            if (Where.HasValue)
            {
                ini.Set("x", Where.Value.X);
                ini.Set("y", Where.Value.Y);
            }
            // 写回“读进来的那个目录”，再顺手写一份到常规目录：
            // 两个目录都有档时 Load 只认第一个，所以读的那份必须是新的，
            // 否则就会出现“改了设置、重开又变回去”。写失败的那份忽略即可。
            bool any = false;
            if (loadedFrom != null && WriteIni(ini, loadedFrom)) any = true;
            foreach (string folder in Folders())
            {
                if (folder == null || folder == loadedFrom) continue;
                if (WriteIni(ini, folder)) any = true;
            }
            if (!any && loadedFrom == null)
            {
                // 从来没有旧档：至少落在 Folder 认的那个目录里
                WriteIni(ini, Folder);
            }
        }

        static bool WriteIni(Ini ini, string folder)
        {
            try
            {
                Directory.CreateDirectory(folder);
                ini.Write(Path.Combine(folder, "settings.ini"));
                return true;
            }
            catch { return false; }
        }
    }

    // 开机自启：HKCU 的 Run 键，不需要管理员。
    static class Startup
    {
        const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ValueName = "ScreenDimmer";

        internal static void Apply(bool on)
        {
            try
            {
                using (Microsoft.Win32.RegistryKey key =
                    Microsoft.Win32.Registry.CurrentUser.OpenSubKey(KeyPath, true))
                {
                    if (key == null) return;
                    if (on) key.SetValue(ValueName, "\"" + Application.ExecutablePath + "\"");
                    else key.DeleteValue(ValueName, false);
                }
            }
            catch (Exception ex) { Trace.Log("autostart failed: " + ex.GetType().Name); }
        }
    }

    static class NativeMethods
    {
        internal const int WM_NCLBUTTONDOWN = 0x00A1;
        internal const int HTCAPTION = 0x0002;
        internal const int SWP_NOMOVE = 0x0002;
        internal const int SWP_NOSIZE = 0x0001;
        internal const int SWP_NOACTIVATE = 0x0010;
        // 只改 z-order 的时候带上它：否则系统会把整个窗口当成"位置变了"再刷一遍
        internal const int SWP_NOREDRAW = 0x0008;
        internal static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        internal static readonly IntPtr HWND_BROADCAST = new IntPtr(0xffff);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern int RegisterWindowMessage(string message);
        [DllImport("user32.dll")]
        internal static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
            int x, int y, int cx, int cy, int flags);
        [DllImport("user32.dll")]
        internal static extern bool ReleaseCapture();
        [DllImport("user32.dll")]
        internal static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        internal static extern bool DestroyIcon(IntPtr hIcon);
        [DllImport("user32.dll")]
        internal static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll", SetLastError = true)]
        internal static extern IntPtr SetWindowsHookEx(int idHook, Delegate proc, IntPtr module, uint thread);
        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")]
        internal static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")]
        static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        [DllImport("user32.dll")]
        static extern short GetAsyncKeyState(int key);

        // 物理左键还按着没有：截屏工具这种“抢焦点 + 抢捕获”的窗口会让我们漏掉
        // 松手那一帧的 MouseUp，每帧拿它兜一次底（见 ControlForm.CancelPress）。
        internal static bool LeftDown()
        {
            return (GetAsyncKeyState(0x01) & 0x8000) != 0;
        }

        internal static void EnableDpiAwareness()
        {
            // 两段都要兜住：SetProcessDpiAwarenessContext 失败时只返回 false 不抛异常，
            // 以前只 catch 不判返回值，失败一次整个进程就退回 125% 虚拟化（窗口被缩成
            // 0.8 倍、文字发虚），看起来像“设置里字号变小了”。
            try
            {
                if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return;
            }
            catch { }
            try { SetProcessDPIAware(); }
            catch { }
        }
    }

    // GDI 屏幕抓取：两侧采样线程共用同一套 DIB / DC 生命周期。
    static class Gdi
    {
        internal const uint SrcCopy = 0x00CC0020;

        [StructLayout(LayoutKind.Sequential)]
        internal struct BitmapInfoHeader
        {
            public int size, width, height;
            public short planes, bits;
            public int compression, imageSize, xppm, yppm, used, important;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct BitmapInfo
        {
            public BitmapInfoHeader header;
            public int c0, c1, c2;
        }

        internal static IntPtr CreateDib(IntPtr dc, int w, int h, out IntPtr bits)
        {
            BitmapInfo info = new BitmapInfo();
            info.header.size = 40;
            info.header.width = w;
            info.header.height = -h;   // 自上而下
            info.header.planes = 1;
            info.header.bits = 32;
            return CreateDIBSection(dc, ref info, 0, out bits, IntPtr.Zero, 0);
        }

        [DllImport("user32.dll")] internal static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] internal static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);
        [DllImport("gdi32.dll")] internal static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] internal static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] internal static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] internal static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] internal static extern int SetStretchBltMode(IntPtr hdc, int mode);
        [DllImport("gdi32.dll")] internal static extern bool GdiFlush();
        [DllImport("gdi32.dll")] internal static extern IntPtr CreateDIBSection(IntPtr hdc,
            ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] internal static extern bool StretchBlt(IntPtr dest, int xd, int yd,
            int wd, int hd, IntPtr source, int xs, int ys, int ws, int hs, uint rop);
        [DllImport("ntdll.dll")] internal static extern void RtlZeroMemory(IntPtr dest, IntPtr length);
    }

    // 一块固定大小的屏幕抓取缓冲。Grab 一次 = 整屏缩略 + 拷进托管数组。
    sealed class ScreenGrab : IDisposable
    {
        IntPtr desk, dc, dib, bits, previous;
        readonly int width, height;
        internal readonly byte[] Pixels;

        internal ScreenGrab(int w, int h)
        {
            width = Math.Max(1, w);
            height = Math.Max(1, h);
            Pixels = new byte[width * height * 4];
            desk = Gdi.GetDC(IntPtr.Zero);
            dc = Gdi.CreateCompatibleDC(desk);
            dib = Gdi.CreateDib(dc, width, height, out bits);
            previous = Gdi.SelectObject(dc, dib);
            // COLORONCOLOR：最近邻抽点。HALFTONE 在这台机器上贵一倍。
            Gdi.SetStretchBltMode(dc, 3);
        }

        internal bool Grab(int x, int y, int w, int h)
        {
            if (dib == IntPtr.Zero) return false;
            if (!Gdi.StretchBlt(dc, 0, 0, width, height, desk, x, y, w, h, Gdi.SrcCopy)) return false;
            Gdi.GdiFlush();
            Marshal.Copy(bits, Pixels, 0, Pixels.Length);
            return true;
        }

        // 锁屏 / 切换用户会让桌面 DC 失效，隔一会儿重拿一次。
        internal void Reacquire()
        {
            if (desk != IntPtr.Zero) Gdi.ReleaseDC(IntPtr.Zero, desk);
            desk = Gdi.GetDC(IntPtr.Zero);
        }

        public void Dispose()
        {
            if (previous != IntPtr.Zero) Gdi.SelectObject(dc, previous);
            if (dib != IntPtr.Zero) Gdi.DeleteObject(dib);
            if (dc != IntPtr.Zero) Gdi.DeleteDC(dc);
            if (desk != IntPtr.Zero) Gdi.ReleaseDC(IntPtr.Zero, desk);
            dib = dc = desk = IntPtr.Zero;
        }
    }

    // 全局滚轮：光标在窗口 10px 内也要能调，普通 WinForms 收不到窗外的滚轮。
    static class WheelHook
    {
        const int WH_MOUSE_LL = 14;
        const int WM_MOUSEWHEEL = 0x020A;

        [StructLayout(LayoutKind.Sequential)]
        struct MouseInfo
        {
            public int x, y, data, flags, time;
            public IntPtr extra;
        }

        delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

        static HookProc proc;
        static IntPtr hook;
        internal static Func<int, int, int, bool> Handler;   // (x, y, delta) → 是否吞掉

        internal static bool Install()
        {
            if (hook != IntPtr.Zero) return true;
            try
            {
                proc = Callback;
                hook = NativeMethods.SetWindowsHookEx(WH_MOUSE_LL, proc,
                    NativeMethods.GetModuleHandle(null), 0);
                Trace.Log("wheel hook=" + (hook != IntPtr.Zero));
            }
            catch (Exception ex)
            {
                Trace.Log("wheel hook failed: " + ex.GetType().Name);
                hook = IntPtr.Zero;
            }
            return hook != IntPtr.Zero;
        }

        internal static void Uninstall()
        {
            if (hook == IntPtr.Zero) return;
            try { NativeMethods.UnhookWindowsHookEx(hook); } catch { }
            hook = IntPtr.Zero;
            proc = null;
        }

        static IntPtr Callback(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0 && wParam.ToInt32() == WM_MOUSEWHEEL)
            {
                try
                {
                    MouseInfo info = (MouseInfo)Marshal.PtrToStructure(lParam, typeof(MouseInfo));
                    int delta = (short)((info.data >> 16) & 0xFFFF);
                    Func<int, int, int, bool> handler = Handler;
                    if (handler != null && delta != 0 && handler(info.x, info.y, delta)) return (IntPtr)1;
                }
                catch { }
            }
            return NativeMethods.CallNextHookEx(hook, code, wParam, lParam);
        }
    }

    // 单实例握手：第二次启动不再静默退出，而是把已经在跑的那个叫出来。
    // 老版本实例不认这条消息，等 3 秒没回应就结束它接管，避免“双击没反应”。
    static class Instance
    {
        const string AcknowledgeName = "Local\\ScreenDimmer.Activate.Ack.1";
        internal static readonly int ActivateMessage =
            NativeMethods.RegisterWindowMessage("ScreenDimmer.Activate.1");

        static EventWaitHandle acknowledge;

        internal static void Listen()
        {
            try { acknowledge = new EventWaitHandle(false, EventResetMode.AutoReset, AcknowledgeName); }
            catch (Exception ex) { Trace.Log("single instance: ack unavailable " + ex.GetType().Name); }
        }

        internal static void Acknowledge()
        {
            try { if (acknowledge != null) acknowledge.Set(); }
            catch (ObjectDisposedException) { }
        }

        // 广播给所有顶层窗口；正在跑的那个收到后回一个事件。
        internal static bool ActivateRunning(int timeoutMs)
        {
            for (int waited = 0; waited < timeoutMs; waited += 250)
            {
                try
                {
                    NativeMethods.PostMessage(NativeMethods.HWND_BROADCAST, ActivateMessage,
                        IntPtr.Zero, IntPtr.Zero);
                    using (EventWaitHandle other = EventWaitHandle.OpenExisting(AcknowledgeName))
                    {
                        if (other.WaitOne(250)) return true;
                    }
                }
                catch (WaitHandleCannotBeOpenedException) { Thread.Sleep(250); }
                catch (Exception ex)
                {
                    Trace.Log("single instance: activate " + ex.GetType().Name);
                    Thread.Sleep(250);
                }
            }
            return false;
        }

        // 旧版本/卡死的实例不认这条消息：结束它，再拿回单实例锁。
        internal static bool TakeOverStale()
        {
            bool killed = false;
            int self = Process.GetCurrentProcess().Id;
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    if (p.Id == self) continue;
                    string name = p.ProcessName;
                    if (!name.Equals("屏幕变暗滤镜", StringComparison.Ordinal) &&
                        !name.Equals("ScreenDimmer", StringComparison.OrdinalIgnoreCase)) continue;
                    p.Kill();
                    p.WaitForExit(1500);
                    killed = true;
                    Trace.Log("single instance: took over pid=" + p.Id);
                }
                catch (Exception ex) { Trace.Log("single instance: take over " + ex.GetType().Name); }
                finally { p.Dispose(); }
            }
            return killed;
        }

        internal static void Explain()
        {
            Trace.Log("single instance: running copy did not answer");
            try
            {
                MessageBox.Show("屏幕变暗滤镜已经在运行，但没能把窗口叫出来。\n请在任务管理器里结束“屏幕变暗滤镜”，再重新打开。",
                    "屏幕变暗滤镜", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch { }
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            for (int i = 0; i + 1 < args.Length; i++)
                if (args[i] == "--trace") Trace.ForcePath(args[i + 1]);
            Trace.Log("boot pid=" + Process.GetCurrentProcess().Id + " args=" + string.Join(" ", args) +
                      " log=" + Trace.FilePath + " prefs=" + Prefs.Folder);
            Watchdog.Start();
            // 构建脚本用这个开关让程序自己吐出多尺寸 .ico，源里不用存图片。
            for (int i = 0; i + 1 < args.Length; i++)
            {
                if (args[i] != "--write-icon") continue;
                try { Skin.Logo.WriteIcon(args[i + 1]); }
                catch (Exception ex) { Trace.Log("icon write failed: " + ex.GetType().Name); }
                return;
            }

            // 调试开关：把一个媒体文件解成 PNG 条并报告帧数/延迟，验证各路解码器。
            for (int i = 0; i + 2 < args.Length; i++)
            {
                if (args[i] != "--render-media") continue;
                RenderMediaProbe(args[i + 1], args[i + 2]);
                return;
            }

            // 子进程：只有它敢碰 Shell 缩略图接口（第三方扩展崩了也伤不到主进程）。
            for (int i = 0; i + 1 < args.Length; i++)
            {
                if (args[i] != "--thumb") continue;
                MediaLoader.WriteThumb(args[i + 1], args[i + 2]);
                return;
            }

            // 调试开关：单独渲染一张自定义滑块图，验证 0.5~2 倍率和黑色描边。
            for (int i = 0; i + 3 < args.Length; i++)
            {
                if (args[i] != "--render-art") continue;
                RenderArtProbe(args[i + 1], args[i + 2], args[i + 3]);
                return;
            }

            using (Mutex mutex = new Mutex(false, "Local\\ScreenDimmer.SingleInstance"))
            {
                bool owned = false;
                try { owned = mutex.WaitOne(0); }
                catch (AbandonedMutexException) { owned = true; }

                if (!owned)
                {
                    // 双击第二次不是“没反应”：先让在跑的那个把窗口叫出来。
                    // 健康的实例几十毫秒就应了，等 3 秒纯属干等——缩到 1.2 秒，
                    // 叫不动就当成卡死的实例接管掉，别让人对着没有窗口的桌面发呆。
                    long asked = UiClock.NowMs;
                    if (Instance.ActivateRunning(1200))
                    {
                        Trace.Log("instance: running one answered in " + (UiClock.NowMs - asked) + "ms");
                        return;
                    }
                    Trace.Log("instance: no answer in " + (UiClock.NowMs - asked) + "ms, taking over");
                    if (Instance.TakeOverStale())
                    {
                        try { owned = mutex.WaitOne(3000); }
                        catch (AbandonedMutexException) { owned = true; }
                    }
                    if (!owned)
                    {
                        Instance.Explain();
                        return;
                    }
                    Trace.Log("instance: took over, starting fresh");
                }

                Instance.Listen();
                try { Run(args); }
                finally { try { mutex.ReleaseMutex(); } catch { } }
            }
        }

        // 调试用：把媒体解成一张横向条 PNG（最多 8 帧）并在旁边写一行结果。
        static void RenderMediaProbe(string input, string output)
        {
            string report = output + ".txt";
            try
            {
                MediaFrames media = MediaLoader.Load(input, 96);
                if (media == null || media.Count == 0)
                {
                    File.WriteAllText(report, "FAIL " + Path.GetFileName(input));
                    return;
                }
                int n = Math.Min(media.Count, 8), cell = 96;
                using (Bitmap sheet = new Bitmap(cell * n, cell))
                using (Graphics g = Graphics.FromImage(sheet))
                {
                    g.Clear(Color.FromArgb(28, 30, 38));
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    for (int i = 0; i < n; i++)
                    {
                        Bitmap frame = media.Frames[Math.Min(i, media.Count - 1)];
                        float s = Math.Min((float)cell / frame.Width, (float)cell / frame.Height);
                        float w = frame.Width * s, h = frame.Height * s;
                        g.DrawImage(frame, cell * i + (cell - w) / 2f, (cell - h) / 2f, w, h);
                    }
                    sheet.Save(output, System.Drawing.Imaging.ImageFormat.Png);
                }
                File.WriteAllText(report, "OK " + Path.GetFileName(input) +
                    "\r\nframes=" + media.Count + " video=" + media.Video +
                    " delays=" + string.Join(",", media.Delays));
                media.Dispose();
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(report, "THROW " + ex.GetType().Name + " " + ex.Message); }
                catch { }
            }
        }

        // 调试用：单独渲染一张自定义滑块图（三档倍率 × 有无描边），拼成一张对照图。
        static void RenderArtProbe(string input, string output, string scaleText)
        {
            float scale = 1f;
            float.TryParse(scaleText, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out scale);
            if (scale < 0.1f) scale = 1f;
            try
            {
                SliderArt art = SliderArt.Load(input);
                if (art == null) { File.WriteAllText(output + ".txt", "FAIL " + Path.GetFileName(input)); return; }
                const int cell = 160;
                using (Bitmap sheet = new Bitmap(cell * 3, cell))
                using (Graphics g = Graphics.FromImage(sheet))
                {
                    g.Clear(Color.FromArgb(24, 26, 32));
                    for (int i = 0; i < 2; i++)
                    {
                        Skin.ArtPicture(g, art.Frame, cell * i + cell / 2f, cell / 2f,
                            90f, 1f, 0f, scale, i == 1);
                        using (Pen pen = new Pen(Color.FromArgb(70, 255, 255, 255), 1f))
                            g.DrawRectangle(pen, cell * i + 1, 1, cell - 3, cell - 3);
                    }

                    // 第三格完全照抄 CustomForm 的绘制环境：同样的平滑/像素对齐设置 +
                    // 先画一块黑色圆角板再 SetClip 到板内，最后画图。
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                    RectangleF plateRect = new RectangleF(cell * 2 + 30f * scale, 30f,
                        100f, 100f);
                    using (GraphicsPath plate = Ink.Round(plateRect, 11f))
                    {
                        Ink.Fill(g, plate, Color.FromArgb(150, 0, 0, 0));
                        Ink.Edge(g, plate, Color.FromArgb(46, 255, 255, 255), 1f);
                        GraphicsState st = g.Save();
                        g.SetClip(plate);
                        g.FillRectangle(Brushes.Red, plateRect.Left + 2f, plateRect.Top + 2f, 6f, 6f);
                        Skin.ArtPicture(g, art.Frame, plateRect.Left + plateRect.Width / 2f,
                            plateRect.Top + plateRect.Height / 2f, 90f, 1f, 0f, scale, false);
                        g.Restore(st);
                    }
                    sheet.Save(output, System.Drawing.Imaging.ImageFormat.Png);
                }
                File.WriteAllText(output + ".txt", "OK " + Path.GetFileName(input) +
                    " scale=" + scale + " animated=" + art.Animated + " tone=" + art.Tone +
                    " size=" + art.Frame.Width + "x" + art.Frame.Height);
                art.Dispose();
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(output + ".txt", "THROW " + ex.GetType().Name + " " + ex.Message); }
                catch { }
            }
        }

        static void Run(string[] args)
        {
                Prefs.Load();
                Trace.Log("prefs read from " + (Prefs.LoadedFrom ?? "<none>") +
                          " -> write " + Prefs.Folder);
                bool settings = false;
                int opacity = Prefs.Opacity;
                for (int i = 0; i < args.Length; i++)
                {
                    int parsed;
                    if (args[i] == "--opacity" && i + 1 < args.Length && int.TryParse(args[i + 1], out parsed))
                        opacity = parsed;
                    else if (args[i] == "--settings") settings = true;
                }
                opacity = Math.Max(0, Math.Min(Prefs.Cap, opacity));

                NativeMethods.EnableDpiAwareness();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                // 出了没接住的异常至少留一行日志：silent 退出最难查。
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += delegate(object s, System.Threading.ThreadExceptionEventArgs e)
                { Trace.Log("fatal ui: " + e.Exception); };
                AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
                { Trace.Log("fatal: " + (e.ExceptionObject as Exception)); };

                using (OverlayForm overlay = new OverlayForm())
                using (ControlForm controller = new ControlForm(overlay, opacity, settings))
                {
                    overlay.SetAlpha(opacity / 100.0);
                    overlay.Show();
                    Application.Run(controller);
                }
                Trace.Log("exit");
                Watchdog.Stop();
        }
    }

    // 铺满虚拟屏幕的黑色遮罩，用分层窗口的 Opacity 当滤镜浓度。
    sealed class OverlayForm : Form
    {
        double appliedAlpha = -1.0;
        int appliedStep = -1;      // 已经真正写进分层窗口的 8 位不透明度

        public OverlayForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.Black;
            AutoScaleMode = AutoScaleMode.None;
            FitToVirtualScreen();
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                const int TRANSPARENT = 0x20, TOOLWINDOW = 0x80, LAYERED = 0x80000, NOACTIVATE = 0x08000000;
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= TRANSPARENT | TOOLWINDOW | LAYERED | NOACTIVATE;
                return cp;
            }
        }

        public void FitToVirtualScreen() { Bounds = SystemInformation.VirtualScreen; }

        public void SetAlpha(double alpha)
        {
            if (alpha < 0.0) alpha = 0.0;
            if (alpha > 1.0) alpha = 1.0;
            // 分层窗口的不透明度只有 8 位：先量化到 1/255，再和“真正生效过的值”比。
            // 以前用 0.0005 当阈值（比 1/255 还细），于是每个滤镜帧都在重新
            // SetLayeredWindowAttributes，整块虚拟屏幕被 DWM 重新合成一次 —— 那就是屏闪和卡顿的来源。
            int step = (int)Math.Round(alpha * 255.0);
            if (step == appliedStep) return;
            appliedStep = step;
            appliedAlpha = step / 255.0;
            Opacity = appliedAlpha;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x007E && IsHandleCreated) FitToVirtualScreen();   // WM_DISPLAYCHANGE
            if (m.Msg == 0x0021)                                            // WM_MOUSEACTIVATE
            {
                m.Result = (IntPtr)3;                                       // MA_NOACTIVATE
                return;
            }
            base.WndProc(ref m);
        }
    }
}
