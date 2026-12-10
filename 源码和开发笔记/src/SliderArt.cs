// 自定义滑块图：裁掉透明留白、逐帧解码、取主色调，绘制时按帧延时轮播。

using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace ScreenDimmer
{
    // 自定义滑块图：先按“看得见的部分”裁掉四周空白，再算一刀主色调；
    // 多帧（GIF）就在加载时把每一帧都解出来，绘制时按帧延时轮播。
    // 解码本身交给 MediaLoader（png/jpg/webp/heic/svg/视频封面都走它）。
    sealed class SliderArt : IDisposable
    {
        // 屏幕上的滑块直径不到 20px，最大还能被“调整大小”拉到 2 倍，留 96px 足够，
        // 再大只是白占内存（120 帧的 GIF 会到 4MB）。
        internal const int MaxPx = 96;
        // 300 帧的 GIF 逐帧合成太慢，超出就只取前 120 帧（循环播放依旧正常）。
        internal const int MaxFrames = 120;
        // 用户要的规则：不透明度大于 50% 才算图案，四周透明留白全部裁掉。
        const int AlphaCut = 128;

        readonly Bitmap[] frames;
        readonly int[] delays;
        readonly int total;
        readonly long born;
        readonly Color[] tones;

        internal readonly string FilePath;
        internal readonly bool Animated;

        SliderArt(string path, Bitmap[] frames, int[] delays)
        {
            this.frames = frames;
            this.delays = delays;
            FilePath = path;
            Animated = frames.Length > 1;
            for (int i = 0; i < delays.Length && i < frames.Length; i++) total += delays[i];
            if (total < 1) total = 1;
            born = UiClock.NowMs;
            tones = new Color[frames.Length];
            for (int i = 0; i < frames.Length; i++) tones[i] = ToneOf(frames[i]);
        }

        // 滑块现在的色调：拖动时那圈光环、以及轨道里那段渐变都用它，
        // 动图逐帧一份，播到哪一帧就是哪一帧的颜色。
        internal Color Tone { get { return tones[FrameIndex]; } }

        // 兼容旧名字（图标、标题栏还在用它取颜色）。
        internal Color Accent { get { return Tone; } }

        internal int Width { get { return frames[0].Width; } }
        internal int Height { get { return frames[0].Height; } }

        internal int FrameIndex
        {
            get
            {
                if (!Animated) return 0;
                long t = (UiClock.NowMs - born) % total;
                for (int i = 0; i < delays.Length && i < frames.Length; i++)
                {
                    if (t < delays[i]) return i;
                    t -= delays[i];
                }
                return frames.Length - 1;
            }
        }

        internal Image Frame { get { return frames[FrameIndex]; } }
        internal Image First { get { return frames[0]; } }

        // 动图换帧不是硬切：到这一帧的最后 90ms 里把下一帧叠上来，
        // 和“多张图之间 0.35s 渐变”是同一套观感（滑块只有二十来像素，
        // 硬切会像闪了一下）。
        internal const int BlendMs = 90;

        // 返回 0 表示不用叠；否则 next 是下一帧、返回它的权重。
        internal float Blend(out Image next)
        {
            next = null;
            if (!Animated) return 0f;
            int index = FrameIndex;
            int dur = index < delays.Length ? delays[index] : 100;
            if (dur <= 0) return 0f;
            long into = ElapsedIn(index);
            long left = dur - into;
            if (left > BlendMs) return 0f;
            next = frames[(index + 1) % frames.Length];
            float w = 1f - left / (float)BlendMs;
            return w < 0f ? 0f : (w > 1f ? 1f : w);
        }

        long ElapsedIn(int index)
        {
            long t = (UiClock.NowMs - born) % total;
            for (int i = 0; i < index && i < delays.Length; i++) t -= delays[i];
            return t < 0 ? 0 : t;
        }

        // 用来判断“这一帧画过了没有”，避免每 22ms 无条件重画。
        internal int FrameStamp { get { return FrameIndex; } }

        public void Dispose()
        {
            for (int i = 0; i < frames.Length; i++) frames[i].Dispose();
        }

        internal static SliderArt Load(string path)
        {
            MediaFrames media = MediaLoader.Load(path, MaxPx);
            if (media == null || media.Frames == null || media.Frames.Length == 0) return null;

            // 所有帧取并集再裁：动图里图案会移动，必须保证每一帧都裁在同一块画布上，
            // 否则轮播时会看到图案在滑块里“跳格子”。
            Rectangle box = Bounds(media.Frames[0]);
            for (int i = 1; i < media.Frames.Length; i++)
                box = Rectangle.Union(box, Bounds(media.Frames[i]));

            Bitmap[] cut = new Bitmap[media.Frames.Length];
            for (int i = 0; i < media.Frames.Length; i++)
            {
                cut[i] = media.Frames[i].Clone(box, PixelFormat.Format32bppPArgb);
                media.Frames[i].Dispose();
            }

            int[] delays = new int[cut.Length];
            for (int i = 0; i < cut.Length; i++)
                delays[i] = i < media.Delays.Length ? media.Delays[i] : 100;
            if (cut.Length == 1) delays[0] = 100;
            return new SliderArt(path, cut, delays);
        }

        static Rectangle Bounds(Bitmap frame)
        {
            int w = frame.Width, h = frame.Height;
            int left = w, top = h, right = -1, bottom = -1;
            int[] row = new int[w];
            BitmapData data = frame.LockBits(new Rectangle(0, 0, w, h),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                for (int y = 0; y < h; y++)
                {
                    IntPtr line = new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride);
                    Marshal.Copy(line, row, 0, w);
                    for (int x = 0; x < w; x++)
                    {
                        if (((row[x] >> 24) & 0xFF) <= AlphaCut) continue;
                        if (x < left) left = x;
                        if (x > right) right = x;
                        if (y < top) top = y;
                        if (y > bottom) bottom = y;
                    }
                }
            }
            finally
            {
                frame.UnlockBits(data);
            }
            if (right < left || bottom < top) return new Rectangle(0, 0, w, h);
            return Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
        }

        // 主色调：只看“实际缩放调节区域”里可见的像素，取纵向 25%~75%（下四分线到
        // 上四分线之间）那一带的平均值。边缘一圈往往是最亮的描边或最暗的抗锯齿，
        // 混进来会把颜色整体拉白/拉黑，所以先去掉上下各四分之一。
        static Color ToneOf(Bitmap frame)
        {
            int y0 = (int)Math.Floor(frame.Height * 0.25f);
            int y1 = (int)Math.Ceiling(frame.Height * 0.75f);
            if (y1 <= y0) { y0 = 0; y1 = frame.Height; }

            long sr = 0, sg = 0, sb = 0, n = 0;
            int[] row = new int[frame.Width];
            BitmapData data = frame.LockBits(new Rectangle(0, 0, frame.Width, frame.Height),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                for (int y = y0; y < y1; y++)
                {
                    IntPtr line = new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride);
                    Marshal.Copy(line, row, 0, frame.Width);
                    for (int x = 0; x < frame.Width; x++)
                    {
                        int pixel = row[x];
                        int a = (pixel >> 24) & 0xFF;
                        if (a <= AlphaCut) continue;
                        sr += ((pixel >> 16) & 0xFF) * a;
                        sg += ((pixel >> 8) & 0xFF) * a;
                        sb += (pixel & 0xFF) * a;
                        n += a;
                    }
                }
            }
            finally
            {
                frame.UnlockBits(data);
            }
            if (n == 0) return Skin.Warm;
            return Visible((int)(sr / n), (int)(sg / n), (int)(sb / n));
        }

        // 纯平均色可能是全黑或全白：轨道里的渐变会直接消失。只把亮度夹进 [72, 232]，
        // 色相不动——用户要的是“这张图的颜色”，不是“换一个颜色”。
        static Color Visible(int r, int g, int b)
        {
            int lum = (r * 299 + g * 587 + b * 114) / 1000;
            if (lum < 72) return Ink.Mix(Color.FromArgb(r, g, b), Color.White, (72 - lum) / 255f * 1.4f);
            if (lum > 232) return Ink.Mix(Color.FromArgb(r, g, b), Color.Black, (lum - 232) / 255f * 1.2f);
            return Color.FromArgb(r, g, b);
        }
    }
}
