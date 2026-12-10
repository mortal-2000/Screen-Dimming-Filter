// 屏闪自适应：后台线程按“10 + 采样密集度 × 5 Hz”的节奏把屏幕切格求平均亮度
// （高斯 40px 抹平），只把亮的地方压深一点；整屏遮罩（OverlayForm）不跟着这张图抖。

using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace ScreenDimmer
{
    // 自适应滤镜：旧的“频闪检测 + 额外压暗”两套逻辑已经合并成这一层。
    //   采样频率 = 10 + 采样密集度 × 5 Hz（密集度 1.0 → 15Hz，2.0 → 20Hz，3.0 → 25Hz），
    //   每拍抓一次半分辨率屏幕，按一格平均取样（格边长 = 40px ÷ 密集度，密集度 3.0 时约 13px）；
    //   亮度 >80% 的格子再取上下左右四格中心做 5 点平均；
    //   成片的高亮（3x3 里至少 6 格超 80%）把边缘往外铺一格，孤立的亮点不铺；
    //   粗采样隔一格取 2x2 平均（粗格边长加倍），保留最近两帧，按 0.8 / 0.2 平滑，
    //   铺回细格后再做一次 40px 可分离高斯，得到这一帧的亮度子图；
    //   子图 → alpha = 浓度 × 50% × 亮度权重（0.45 以下不压、1.0 满），越亮压得越狠；
    //   不再看整屏遮罩的不透明度；
    //   落屏限速：每秒至多降 50 个百分点（升不限），采样多快就更新多快。
    // 门控常开：浓度 0 时整层透明；浓度 > 0 就一直按内容重算，不再依赖缓存的那点“闪不闪”。
    // 被自家窗口盖住的格子由带羽化的蒙版清掉，避免把 UI 当成屏幕内容。
    sealed class ScreenFlash : IDisposable
    {
        // 采样密集度 1.0 时一格 40px；格边长 = BaseCell ÷ 密集度（2.0 → 20px，3.0 → 13px）。
        internal const float BaseCell = 40f;
        // 每秒最多降 50 个百分点（0.5 = 半个屏 alpha / 秒），按这一拍的时长换算。
        const float DropPerSec = 0.5f;
        // 空间高斯：按屏幕像素算；核半径随格子大小换算。
        // 80px 时，暗|亮交界处亮侧会被「0.45 以下不压」的拐点带出一条几十像素的全亮边，
        // 收到 40px 后过渡仍在、亮边缩到一格左右。
        const float BlurPx = 40f;
        const float Feather = 44f;                // 自家窗口蒙版的羽化半径
        const int WsEx = 0x080800A8;              // LAYERED|TRANSPARENT|TOOLWINDOW|NOACTIVATE|TOPMOST
        const int Ws = unchecked((int)0x90000000);// POPUP|VISIBLE

        internal static string LastStats = "";    // 诊断：最近一帧的网格统计
        internal static int Frames;               // 诊断：累计采集帧
        internal static float LastMean;           // 诊断：最近一帧全屏平均亮

        readonly Thread thread;
        readonly object gate = new object();
        Rectangle exclude;
        // 浓度 / 整屏遮罩 / 采样密集度：全部用整数跨线程传，避免 double 撕裂。
        volatile int amount, totalAlpha, densityPct;
        volatile bool stop;

        internal ScreenFlash()
        {
            thread = new Thread(Loop);
            thread.IsBackground = true;
            thread.Priority = ThreadPriority.BelowNormal;
            thread.Name = "screen-flash";
        }

        internal void Start() { thread.Start(); }

        // 自己的窗口贴在屏上，采样时要把这块挖掉，否则自家 UI 会被当成屏幕内容。
        internal Rectangle Exclude
        {
            get { lock (gate) return exclude; }
            set { lock (gate) exclude = value; }
        }

        // concentration：滑块浓度（0~1）；total：整屏遮罩 α；density：1.0~3.0。
        internal void Configure(double concentration, double total, Rectangle cut, double density)
        {
            amount = (int)Math.Round(Clamp(concentration) * 1000.0);
            totalAlpha = (int)Math.Round(Clamp(total) * 1000.0);
            densityPct = (int)Math.Round(Math.Max(1.0, Math.Min(3.0, density)) * 100.0);
            lock (gate) exclude = cut;
        }

        // 新版没有 UI 侧的 attack/release，保留这个接口给诊断/旧调用点。
        internal void Advance(double dt) { }

        public void Dispose()
        {
            stop = true;
            try { if (thread.IsAlive) thread.Join(700); }
            catch { }
        }

        static double Clamp(double v)
        {
            if (v < 0.0) return 0.0;
            if (v > 1.0) return 1.0;
            return v;
        }

        // 落屏量化：4/255 一档（0,4,…,252）。这一层本来就慢，多出来的两位精度
        // 画在屏幕上看不见，却会让整屏重合成跟着噪声每帧跑一次。
        static int Quant(float v)
        {
            if (v <= 0f) return 0;
            int step = (int)(v * 63.75f + 0.5f);   // 63.75 = 255 / 4
            return step > 63 ? 252 : step * 4;
        }

        // 密集度 → 格子边长（px）：格边长 × 密集度 恒定 = 40px，
        // 1.0=40、2.0=20、3.0≈13。只看格子数量不看屏幕尺寸，密集度再高也不会把格子
        // 切到比一个字形还小（下面留 9px 底）。
        static int CellFor(int pct)
        {
            int cell = (int)Math.Round(BaseCell * 100f / Math.Max(100, pct));
            if (cell < 9) cell = 9;
            if (cell > 40) cell = 40;
            return cell;
        }

        // 采样间隔（ms）= 1000 ÷ (10 + 密集度 × 5)：1.0 → 15Hz(67ms)，2.0 → 20Hz(50ms)，
        // 3.0 → 25Hz(40ms)。25Hz 是“一格 13px 还能跟上鼠标拖动”的上限，再快就纯烧 CPU。
        static int StepFor(int pct)
        {
            double hz = 10.0 + pct * 0.05;
            int ms = (int)Math.Round(1000.0 / hz);
            return ms < 40 ? 40 : ms;
        }

        static float SampleAt(byte[] p, int cw, int ch, int rw, int rh, int ox, int oy)
        {
            int x = (int)((long)ox * cw / rw), y = (int)((long)oy * ch / rh);
            if (x < 0) x = 0; else if (x >= cw) x = cw - 1;
            if (y < 0) y = 0; else if (y >= ch) y = ch - 1;
            int o = (y * cw + x) * 4;
            return (0.114f * p[o] + 0.587f * p[o + 1] + 0.299f * p[o + 2]) * (1f / 255f);
        }

        static void Show(IntPtr hwnd, IntPtr desk, int x, int y, int w, int h, IntPtr dc)
        {
            Point dst = new Point(x, y), src = new Point(0, 0);
            Size size = new Size(w, h);
            BlendFunction blend = new BlendFunction();
            blend.SourceConstantAlpha = 255;
            blend.AlphaFormat = 1;
            UpdateLayeredWindow(hwnd, desk, ref dst, ref size, dc, ref src, 0, ref blend, 2);
        }

        // 一整套与“格子边长”绑定的缓冲和几何。密度一变就整块重建。
        sealed class Grid : IDisposable
        {
            internal readonly int Cell, Cols, Rows, CCols, CRows;
            internal readonly float[] Bright;      // 这一帧每格亮度（已反解遮罩）
            internal readonly float[] Shown;       // 屏幕上真正画着的 alpha（反解用）
            internal readonly float[] Mask;        // 自家窗口蒙版：0 遮住、1 正常
            internal readonly float[] Work;        // 这一帧算出的目标 alpha
            internal float[] CNow, C1;
            internal readonly float[] CSmooth;
            internal readonly float[] Fine2;       // 额外采样后的细格亮度
            internal readonly float[] FineSmooth;  // 两帧平滑后铺回细格
            internal readonly byte[] Hot;          // 高亮格（>80%）
            internal readonly float[] Spread;      // 外扩前拷一份，避免一圈接一圈地连锁长
            internal readonly float[] BlurTemp;    // 可分离高斯中间结果
            internal readonly float[] Blurred;     // 高斯后的亮度（出 alpha 用）
            internal readonly float[] BlurKernel;
            internal readonly int BlurRadius;
            internal readonly byte[] GAlpha;
            internal readonly int[] Xi0, Yi0, Yf256, HBuf;
            internal readonly float[] Xf;
            internal bool Seeded;
            readonly IntPtr mapDc, mapDib, mapBits;

            internal Grid(IntPtr desk, int cell, int rw, int rh)
            {
                Cell = cell;
                Cols = (rw + cell - 1) / cell;
                Rows = (rh + cell - 1) / cell;
                CCols = (Cols + 1) / 2;
                CRows = (Rows + 1) / 2;
                int n = Cols * Rows, cn = CCols * CRows;
                Bright = new float[n];
                Shown = new float[n];
                Mask = new float[n];
                Work = new float[n];
                CNow = new float[cn];
                C1 = new float[cn];
                CSmooth = new float[cn];
                Fine2 = new float[n];
                FineSmooth = new float[n];
                Hot = new byte[n];
                Spread = new float[n];
                BlurTemp = new float[n];
                Blurred = new float[n];
                // 40px 高斯：σ 按格换算，核截到 3σ。密集度 3.0（13px 一格）时核半径约 10 格。
                float sigma = BlurPx / cell;
                BlurRadius = Math.Max(1, Math.Min(24, (int)Math.Ceiling(sigma * 3f)));
                BlurKernel = new float[BlurRadius * 2 + 1];
                float ksum = 0f;
                for (int k = -BlurRadius; k <= BlurRadius; k++)
                {
                    float w = (float)Math.Exp(-(k * k) / (2f * sigma * sigma));
                    BlurKernel[k + BlurRadius] = w;
                    ksum += w;
                }
                for (int k = 0; k < BlurKernel.Length; k++) BlurKernel[k] /= ksum;
                GAlpha = new byte[n];
                for (int i = 0; i < n; i++) Mask[i] = 1f;

                // 每个屏幕像素属于哪两个格子、混多少：按像素中心落在格子里的位置算，
                // 这样同一格内的过渡是连续的，两个格子交界处也不会突然跳一级。
                Xi0 = new int[rw]; Xf = new float[rw];
                for (int x = 0; x < rw; x++)
                {
                    float gx = (x + 0.5f) / cell - 0.5f;
                    if (gx < 0f) gx = 0f;
                    if (gx > Cols - 1) gx = Cols - 1;
                    int i0 = (int)gx;
                    Xi0[x] = i0;
                    Xf[x] = gx - i0;
                }
                Yi0 = new int[rh]; Yf256 = new int[rh];
                for (int y = 0; y < rh; y++)
                {
                    float gy = (y + 0.5f) / cell - 0.5f;
                    if (gy < 0f) gy = 0f;
                    if (gy > Rows - 1) gy = Rows - 1;
                    int i0 = (int)gy;
                    Yi0[y] = i0;
                    int w = (int)((gy - i0) * 256f + 0.5f);
                    Yf256[y] = w > 255 ? 255 : w;
                }
                HBuf = new int[Rows * rw];

                mapDc = Gdi.CreateCompatibleDC(desk);
                mapDib = Gdi.CreateDib(mapDc, Cols, Rows, out mapBits);
                if (mapDib != IntPtr.Zero) Gdi.SelectObject(mapDc, mapDib);
            }

            // 可分离高斯：先横后竖，边缘夹取，避免边上一圈发暗。
            internal void Blur()
            {
                int c = Cols, r = Rows, rad = BlurRadius;
                float[] k = BlurKernel;
                for (int y = 0; y < r; y++)
                {
                    int line = y * c;
                    for (int x = 0; x < c; x++)
                    {
                        float sum = 0f;
                        for (int t = -rad; t <= rad; t++)
                        {
                            int xx = x + t;
                            if (xx < 0) xx = 0; else if (xx >= c) xx = c - 1;
                            sum += FineSmooth[line + xx] * k[t + rad];
                        }
                        BlurTemp[line + x] = sum;
                    }
                }
                for (int y = 0; y < r; y++)
                {
                    for (int x = 0; x < c; x++)
                    {
                        float sum = 0f;
                        for (int t = -rad; t <= rad; t++)
                        {
                            int yy = y + t;
                            if (yy < 0) yy = 0; else if (yy >= r) yy = r - 1;
                            sum += BlurTemp[yy * c + x] * k[t + rad];
                        }
                        Blurred[y * c + x] = sum;
                    }
                }
            }

            public void Dispose()
            {
                if (mapDib != IntPtr.Zero) Gdi.DeleteObject(mapDib);
                if (mapDc != IntPtr.Zero) Gdi.DeleteDC(mapDc);
            }
        }

        void Loop()
        {
            IntPtr hwnd = IntPtr.Zero, bigDc = IntPtr.Zero, bigDib = IntPtr.Zero;
            IntPtr bigBits = IntPtr.Zero, desk = IntPtr.Zero;
            ScreenGrab grab = null;
            Grid grid = null;
            int rx = 0, ry = 0, rw = 1, rh = 1, cw = 1, ch = 1, fails = 0;
            byte[] bigBytes = null;
            bool painted = false;
            try
            {
                Rectangle screen = Screen.PrimaryScreen != null
                    ? Screen.PrimaryScreen.Bounds : SystemInformation.VirtualScreen;
                rx = screen.Left;
                ry = screen.Top;
                rw = Math.Max(64, screen.Width);
                rh = Math.Max(64, screen.Height);
                // 整屏回读的代价跟缩放比例基本无关，直接用半分辨率缓冲。
                cw = Math.Max(16, rw / 2);
                ch = Math.Max(16, rh / 2);

                grab = new ScreenGrab(cw, ch);
                desk = Gdi.GetDC(IntPtr.Zero);
                bigDc = Gdi.CreateCompatibleDC(desk);
                bigDib = Gdi.CreateDib(bigDc, rw, rh, out bigBits);
                if (bigDib == IntPtr.Zero)
                {
                    Trace.Log("screen flash: dib alloc failed");
                    return;
                }
                Gdi.SelectObject(bigDc, bigDib);
                bigBytes = new byte[rw * rh * 4];

                hwnd = CreateWindowEx(WsEx, "STATIC", "", Ws, rx, ry, rw, rh,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                Trace.Log("screen flash " + rw + "x" + rh + " at " + rx + "," + ry +
                          " hwnd " + hwnd);
                if (hwnd == IntPtr.Zero) return;

                while (!stop)
                {
                    long began = UiClock.NowMs;
                    float conc = amount * 0.001f;
                    float ta = totalAlpha * 0.001f;
                    int cell = CellFor(densityPct);
                    int step = StepFor(densityPct);

                    // 浓度 0：整层透明。清一次屏，把网格扔掉，下次开的时候从 0 长起来。
                    if (conc <= 0.0005f)
                    {
                        if (painted)
                        {
                            Gdi.RtlZeroMemory(bigBits, new IntPtr(rw * rh * 4));
                            Show(hwnd, desk, rx, ry, rw, rh, bigDc);
                            painted = false;
                        }
                        if (grid != null) { grid.Dispose(); grid = null; }
                        LastStats = "off";
                        Thread.Sleep(step);
                        continue;
                    }

                    if (grid == null || grid.Cell != cell)
                    {
                        if (grid != null) grid.Dispose();
                        grid = new Grid(desk, cell, rw, rh);
                        if (grid.Cols <= 0 || grid.Rows <= 0) { Thread.Sleep(step); continue; }
                        Trace.Log("screen flash grid " + cell + "px " + grid.Cols + "x" +
                                  grid.Rows + " coarse " + grid.CCols + "x" + grid.CRows +
                                  " step " + step + "ms");
                    }

                    if (!grab.Grab(rx, ry, rw, rh))
                    {
                        if (++fails >= 8)
                        {
                            fails = 0;
                            grab.Reacquire();
                            Trace.Log("screen flash: re-acquire screen dc");
                        }
                        Thread.Sleep(120);
                        continue;
                    }
                    fails = 0;
                    byte[] shot = grab.Pixels;

                    Rectangle cut;
                    lock (gate) cut = exclude;
                    if (cut.Width > 0) cut.Inflate(18, 18);

                    // 自家窗口蒙版：0 完全遮住，1 正常，中间做 smoothstep 羽化。
                    // 以前是先清零再高斯，模糊会把外侧的暗值糊回洞里，窗口边反而多一圈黑边；
                    // 现在只把“输出”乘蒙版，亮度图不动。
                    bool hasCut = cut.Width > 0;
                    for (int gy = 0; gy < grid.Rows; gy++)
                    {
                        int cy = ry + gy * cell + cell / 2;
                        int dy = !hasCut ? 0 :
                            (cy < cut.Top ? cut.Top - cy : (cy > cut.Bottom ? cy - cut.Bottom : 0));
                        int line = gy * grid.Cols;
                        for (int gx = 0; gx < grid.Cols; gx++)
                        {
                            int i = line + gx;
                            if (!hasCut) { grid.Mask[i] = 1f; continue; }
                            int cx = rx + gx * cell + cell / 2;
                            int dx = cx < cut.Left ? cut.Left - cx
                                : (cx > cut.Right ? cx - cut.Right : 0);
                            float d = (float)Math.Sqrt(dx * (double)dx + dy * (double)dy) / Feather;
                            if (d >= 1f) grid.Mask[i] = 1f;
                            else if (d <= 0f) grid.Mask[i] = 0f;
                            else grid.Mask[i] = d * d * (3f - 2f * d);
                        }
                    }

                    // 取样：一格一个点。屏幕里已经压着一层遮罩 α 和上一层自适应 α，
                    // 都要先反解回原始亮度。
                    float undoBase = 1f / Math.Max(0.10f, 1f - ta);
                    for (int gy = 0; gy < grid.Rows; gy++)
                    {
                        int cy = gy * cell + cell / 2;
                        int line = gy * grid.Cols;
                        for (int gx = 0; gx < grid.Cols; gx++)
                        {
                            int cx = gx * cell + cell / 2;
                            float raw = SampleAt(shot, cw, ch, rw, rh, cx, cy);
                            float local = grid.Shown[line + gx];
                            if (local > 0.0005f) raw /= Math.Max(0.2f, 1f - local);
                            raw *= undoBase;
                            grid.Bright[line + gx] = raw > 1f ? 1f : raw;
                        }
                    }

                    // 额外采样：亮度超过 80% 的格子，再取上下左右四格的中心，与格心做 5 点平均。
                    // 普通格子仍然是单点采样，只在亮点附近多花这一点计算。
                    for (int gy = 0; gy < grid.Rows; gy++)
                    {
                        int line = gy * grid.Cols;
                        int up = (gy > 0 ? gy - 1 : gy) * grid.Cols;
                        int dn = (gy < grid.Rows - 1 ? gy + 1 : gy) * grid.Cols;
                        for (int gx = 0; gx < grid.Cols; gx++)
                        {
                            int i = line + gx;
                            float b = grid.Bright[i];
                            if (b > 0.8f)
                            {
                                int lf = gx > 0 ? gx - 1 : gx;
                                int rt = gx < grid.Cols - 1 ? gx + 1 : gx;
                                b = (b + grid.Bright[line + lf] + grid.Bright[line + rt] +
                                     grid.Bright[up + gx] + grid.Bright[dn + gx]) * 0.2f;
                            }
                            grid.Fine2[i] = b;
                        }
                    }

                    // 大片高亮外扩：屏幕上一整块白（白底窗口、亮照片）的边界正好压在格线上，
                    // 模糊之后滤镜总要慢半格才盖过去，边缘会留一圈没压到的亮边。
                    // 只对“成片”的亮块（3x3 里至少 6 格 >80%）往外铺一格；孤立亮点（光标、
                    // 小图标）不铺，否则满屏小白点全都长出一圈黑晕。
                    bool hot = false;
                    for (int i = 0; i < grid.Hot.Length; i++)
                        grid.Hot[i] = grid.Fine2[i] > 0.8f ? (byte)1 : (byte)0;
                    for (int gy = 0; gy < grid.Rows; gy++)
                    {
                        int line = gy * grid.Cols;
                        int up = (gy > 0 ? gy - 1 : gy) * grid.Cols;
                        int dn = (gy < grid.Rows - 1 ? gy + 1 : gy) * grid.Cols;
                        for (int gx = 0; gx < grid.Cols; gx++)
                        {
                            int i = line + gx;
                            if (grid.Hot[i] == 0) continue;
                            int lf = gx > 0 ? gx - 1 : gx;
                            int rt = gx < grid.Cols - 1 ? gx + 1 : gx;
                            int cnt = 0;
                            for (int k = 0; k < 3; k++)
                            {
                                int row = k == 0 ? up : (k == 1 ? line : dn);
                                cnt += grid.Hot[row + lf] + grid.Hot[row + gx] + grid.Hot[row + rt];
                            }
                            if (cnt >= 6) { grid.Hot[i] = 2; hot = true; }   // 2 = 成片亮块的核心格
                        }
                    }
                    if (hot)
                    {
                        Array.Copy(grid.Fine2, grid.Spread, grid.Fine2.Length);
                        for (int gy = 0; gy < grid.Rows; gy++)
                        {
                            int line = gy * grid.Cols;
                            int up = (gy > 0 ? gy - 1 : gy) * grid.Cols;
                            int dn = (gy < grid.Rows - 1 ? gy + 1 : gy) * grid.Cols;
                            for (int gx = 0; gx < grid.Cols; gx++)
                            {
                                int i = line + gx;
                                if (grid.Hot[i] != 0) continue;
                                int lf = gx > 0 ? gx - 1 : gx;
                                int rt = gx < grid.Cols - 1 ? gx + 1 : gx;
                                float best = -1f;
                                for (int k = 0; k < 3; k++)
                                {
                                    int row = k == 0 ? up : (k == 1 ? line : dn);
                                    int j0 = row + lf, j1 = row + gx, j2 = row + rt;
                                    if (grid.Hot[j0] == 2 && grid.Spread[j0] > best) best = grid.Spread[j0];
                                    if (grid.Hot[j1] == 2 && grid.Spread[j1] > best) best = grid.Spread[j1];
                                    if (grid.Hot[j2] == 2 && grid.Spread[j2] > best) best = grid.Spread[j2];
                                }
                                if (best > grid.Fine2[i]) grid.Fine2[i] = best;
                            }
                        }
                    }

                    // 粗采样：隔一格（2x2 细格）平均。取不到有效格时沿用上一帧，别往黑里跳。
                    for (int cyi = 0; cyi < grid.CRows; cyi++)
                        for (int cxi = 0; cxi < grid.CCols; cxi++)
                        {
                            float sum = 0f;
                            int cnt = 0;
                            for (int y = cyi * 2; y < grid.Rows && y < cyi * 2 + 2; y++)
                                for (int x = cxi * 2; x < grid.Cols && x < cxi * 2 + 2; x++)
                                {
                                    int i = y * grid.Cols + x;
                                    if (grid.Mask[i] < 0.5f) continue;
                                    sum += grid.Fine2[i];
                                    cnt++;
                                }
                            int ci = cyi * grid.CCols + cxi;
                            if (cnt > 0) grid.CNow[ci] = sum / cnt;
                            else if (grid.Seeded) grid.CNow[ci] = grid.C1[ci];
                            else grid.CNow[ci] = 0.5f;
                        }

                    // 当前帧 0.8 / 上一帧 0.2（两帧就够：采样已经 15~25Hz，再多留一帧只会更拖）。
                    if (!grid.Seeded)
                    {
                        Array.Copy(grid.CNow, grid.C1, grid.CNow.Length);
                        grid.Seeded = true;
                    }
                    for (int ci = 0; ci < grid.CNow.Length; ci++)
                        grid.CSmooth[ci] = grid.CNow[ci] * 0.8f + grid.C1[ci] * 0.2f;
                    // 轮转两个粗采样缓冲：C1 ← CNow。
                    float[] swap = grid.C1;
                    grid.C1 = grid.CNow;
                    grid.CNow = swap;

                    // 粗格平滑值铺回细格，再做 40px 空间高斯：子图既跟手又不会一格一跳。
                    for (int gy = 0; gy < grid.Rows; gy++)
                    {
                        int line = gy * grid.Cols;
                        int cline = (gy / 2) * grid.CCols;
                        for (int gx = 0; gx < grid.Cols; gx++)
                            grid.FineSmooth[line + gx] = grid.CSmooth[cline + gx / 2];
                    }
                    grid.Blur();

                    // 子图 → alpha：浓度 × 50% × 亮度权重 × 蒙版（越亮越压）。
                    // 顺序和节奏跟采样一致：这一拍算完就落屏，升不限、每秒最多降 50 个百分点；
                    // 自家窗口里直接清 0。
                    bool dirty = !painted;
                    float mean = 0f;
                    int marked = 0;
                    float drop = DropPerSec * step * 0.001f;
                    for (int gy = 0; gy < grid.Rows; gy++)
                    {
                        int line = gy * grid.Cols;
                        for (int gx = 0; gx < grid.Cols; gx++)
                        {
                            int i = line + gx;
                            float b = grid.Blurred[i];
                            if (b < 0f) b = 0f; else if (b > 1f) b = 1f;
                            float t = (b - 0.45f) * (1f / 0.55f);
                            if (t < 0f) t = 0f; else if (t > 1f) t = 1f;
                            t = t * t * (3f - 2f * t);
                            float target = conc * 0.5f * t * grid.Mask[i];
                            float prev = grid.Shown[i];
                            float next = target >= prev ? target : Math.Max(target, prev - drop);
                            if (grid.Mask[i] <= 0.004f) next = 0f;
                            grid.Work[i] = next;
                            if (grid.Mask[i] >= 0.5f) { marked++; mean += grid.Bright[i]; }
                            if (Quant(next) != grid.GAlpha[i]) dirty = true;
                        }
                    }

                    long t1 = UiClock.NowMs;
                    if (dirty)
                    {
                        for (int i = 0; i < grid.Work.Length; i++)
                        {
                            int q = Quant(grid.Work[i]);
                            grid.Shown[i] = q / 255f;
                            grid.GAlpha[i] = (byte)q;
                        }
                        // 横向：每行 rw 个点按格点 alpha 线性插值
                        for (int gy = 0; gy < grid.Rows; gy++)
                        {
                            int line = gy * grid.Cols, hline = gy * rw;
                            for (int x = 0; x < rw; x++)
                            {
                                int i0 = grid.Xi0[x];
                                int a0 = grid.GAlpha[line + i0];
                                int a1 = grid.GAlpha[line + (i0 < grid.Cols - 1 ? i0 + 1 : i0)];
                                grid.HBuf[hline + x] = a0 + (int)((a1 - a0) * grid.Xf[x] + 0.5f);
                            }
                        }
                        // 纵向：整数权重铺满全屏，只写 alpha 字节（RGB 一直是 0）
                        int o = 3;
                        for (int y = 0; y < rh; y++)
                        {
                            int r0 = grid.Yi0[y] * rw;
                            int r1 = (grid.Yi0[y] < grid.Rows - 1 ? grid.Yi0[y] + 1 : grid.Yi0[y]) * rw;
                            int fy = grid.Yf256[y];
                            for (int x = 0; x < rw; x++)
                            {
                                int a0 = grid.HBuf[r0 + x];
                                bigBytes[o] = (byte)(a0 + (((grid.HBuf[r1 + x] - a0) * fy) >> 8));
                                o += 4;
                            }
                        }
                        Marshal.Copy(bigBytes, 0, bigBits, bigBytes.Length);
                        Show(hwnd, desk, rx, ry, rw, rh, bigDc);
                        painted = true;
                    }

                    Frames++;
                    LastMean = marked > 0 ? mean / marked : 0f;
                    LastStats = grid.Cols + "x" + grid.Rows + " cell=" + cell +
                                " step=" + step +
                                " blur=" + grid.BlurRadius +
                                " mean=" + LastMean.ToString("0.000") +
                                " a=" + (amount * 0.001f).ToString("0.000");
                    if ((Frames % 50) == 0)
                        Trace.Log("flash " + LastStats + " draw=" + (UiClock.NowMs - t1));

                    int wait = step - (int)(UiClock.NowMs - began);
                    if (wait > 0) Thread.Sleep(wait);
                }
            }
            catch (Exception ex) { Trace.Log("screen flash: " + ex.Message); }
            finally
            {
                if (grid != null) grid.Dispose();
                if (hwnd != IntPtr.Zero) DestroyWindow(hwnd);
                if (bigDib != IntPtr.Zero) Gdi.DeleteObject(bigDib);
                if (bigDc != IntPtr.Zero) Gdi.DeleteDC(bigDc);
                if (grab != null) grab.Dispose();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BlendFunction
        {
            public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat;
        }

        [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowEx(int ex,
            string cls, string name, int style, int x, int y, int w, int h,
            IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dst,
            ref Point pos, ref Size size, IntPtr src, ref Point srcPos, int color,
            ref BlendFunction blend, int flags);
    }
}
