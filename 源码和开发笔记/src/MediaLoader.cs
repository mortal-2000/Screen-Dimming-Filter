// 素材解码：png/jpg/webp/heic/svg/视频统一取成 Bitmap 帧，供滑块图与图标使用。

using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace ScreenDimmer
{
    // 一组解码好的帧：静态图只有 1 帧；GIF 是多帧；视频目前只取封面帧。
    sealed class MediaFrames
    {
        internal Bitmap[] Frames;
        internal int[] Delays;
        internal bool Video;

        internal int Count { get { return Frames.Length; } }

        internal int Total
        {
            get
            {
                int total = 0;
                for (int i = 0; i < Delays.Length; i++) total += Delays[i];
                return Math.Max(1, total);
            }
        }

        internal void Dispose()
        {
            for (int i = 0; i < Frames.Length; i++) Frames[i].Dispose();
        }
    }

    // 所有“能把一张图变成一组帧”的解码器：GDI+（png/jpg/bmp/gif/tiff）、
    // WIC（webp/heic，走 WPF 的 BitmapFrame 反射）、Shell 缩略图（视频封面）、
    // 自己写的 SVG 光栅化（SvgArt）、以及 .ico 的 Icon 解码。
    // 统一在这里做等比缩放，上层只拿到“最长边不超过 maxPx”的位图。
    static class MediaLoader
    {
        // 顺序只影响“拖进来时提示哪几种”，不影响解码。
        internal static readonly string[] Extensions = new string[]
        {
            ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".tif", ".tiff",
            ".ico", ".svg", ".heic", ".heif", ".avif",
            ".mp4", ".webm", ".mov", ".mkv", ".wmv", ".avi", ".m4v",
        };

        internal static string DialogFilter
        {
            get
            {
                return "图片与视频|*.png;*.jpg;*.jpeg;*.gif;*.webp;*.bmp;*.tif;*.tiff;" +
                       "*.ico;*.svg;*.heic;*.heif;*.avif;*.mp4;*.webm;*.mov;*.mkv;*.wmv;*.avi;*.m4v" +
                       "|所有文件|*.*";
            }
        }

        internal static bool Handles(string path)
        {
            string ext = Path.GetExtension(path) ?? "";
            for (int i = 0; i < Extensions.Length; i++)
                if (string.Equals(ext, Extensions[i], StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        internal static bool IsVideo(string path)
        {
            string ext = Path.GetExtension(path) ?? "";
            return string.Equals(ext, ".mp4", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(ext, ".webm", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(ext, ".mov", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(ext, ".mkv", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(ext, ".wmv", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(ext, ".avi", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(ext, ".m4v", StringComparison.OrdinalIgnoreCase);
        }

        internal static MediaFrames Load(string path, int maxPx)
        {
            string ext = (Path.GetExtension(path) ?? "").ToLowerInvariant();
            try
            {
                // 每种格式先走最靠谱的那条路，失败再按代价从低到高兜底。
                if (ext == ".svg")
                {
                    MediaFrames svg = FromSvg(path, maxPx);
                    if (svg != null) return svg;
                }
                else if (IsVideo(path))
                {
                    // 视频没有托管解码器：先用 Shell 缩略图取封面帧，至少能当静态滑块。
                    MediaFrames shot = FromShell(path, maxPx);
                    if (shot != null) { shot.Video = true; return shot; }
                }
                else if (ext == ".ico")
                {
                    MediaFrames icon = FromIcon(path, maxPx);
                    if (icon != null) return icon;
                }

                MediaFrames gdi = FromGdi(path, maxPx);
                if (gdi != null) return gdi;
                MediaFrames wic = FromWic(path, maxPx);
                if (wic != null) return wic;
                // Shell 缩略图只留给视频：图片走这条路时第三方缩略图扩展
                // （比如这台机器上的 WebP 扩展）会直接把子进程打崩，也不划算。
                if (IsVideo(path)) return FromShell(path, maxPx);
            }
            catch (Exception ex)
            {
                Trace.Log("media decode failed " + Path.GetFileName(path) + ": " + ex.GetType().Name);
            }
            return null;
        }

        // ---- GDI+：png / jpg / bmp / gif / tif ---------------------------------
        static MediaFrames FromGdi(string path, int maxPx)
        {
            try
            {
                using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (Image source = Image.FromStream(stream, true, true))
                {
                    FrameDimension time = null;
                    int count = 1;
                    try
                    {
                        time = FrameDimension.Time;
                        count = source.GetFrameCount(time);
                        if (count < 1) count = 1;
                        if (count > SliderArt.MaxFrames) count = SliderArt.MaxFrames;
                    }
                    catch (Exception)
                    {
                        time = null;
                        count = 1;
                    }

                    // 单帧就走“画一次”，多帧（GIF）要把每帧叠在同一张帆布上：
                    // GIF 的帧常常只画变化的那一块，透明处必须保留上一帧的内容。
                    float scale = Math.Min(1f, (float)maxPx / Math.Max(source.Width, source.Height));
                    int cw = Math.Max(1, (int)Math.Round(source.Width * scale));
                    int ch = Math.Max(1, (int)Math.Round(source.Height * scale));

                    Bitmap[] frames = new Bitmap[count];
                    using (Bitmap canvas = new Bitmap(cw, ch, PixelFormat.Format32bppPArgb))
                    using (Graphics g = Graphics.FromImage(canvas))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.Clear(Color.Transparent);
                        for (int i = 0; i < count; i++)
                        {
                            if (count > 1) source.SelectActiveFrame(time, i);
                            g.DrawImage(source, new Rectangle(0, 0, cw, ch));
                            frames[i] = canvas.Clone(new Rectangle(0, 0, cw, ch),
                                PixelFormat.Format32bppPArgb);
                        }
                    }

                    int[] delays = new int[count];
                    for (int i = 0; i < count; i++) delays[i] = 100;
                    if (count > 1) ReadDelays(source, delays);
                    MediaFrames result = new MediaFrames();
                    result.Frames = frames;
                    result.Delays = delays;
                    return result;
                }
            }
            catch (Exception ex)
            {
                Trace.Log("gdi load failed " + Path.GetFileName(path) + ": " + ex.GetType().Name);
                return null;
            }
        }

        static void ReadDelays(Image source, int[] delays)
        {
            try
            {
                PropertyItem item = source.GetPropertyItem(0x5100);   // FrameDelay，1/100 秒
                if (item == null || item.Value == null) return;
                int have = Math.Min(delays.Length, item.Value.Length / 4);
                for (int i = 0; i < have; i++)
                {
                    int ms = BitConverter.ToInt32(item.Value, i * 4) * 10;
                    delays[i] = ms < 20 ? 20 : (ms > 2000 ? 2000 : ms);
                }
            }
            catch (Exception)
            {
                // 没有延时表就按 100ms 一帧，不是错误。
            }
        }

        // ---- .ico：GDI+ 对 PNG 压缩的 256 图标经常直接报错，Icon 类更稳 --------
        static MediaFrames FromIcon(string path, int maxPx)
        {
            try
            {
                using (Icon icon = new Icon(path, 256, 256))
                using (Bitmap bitmap = icon.ToBitmap())
                    return Single(bitmap, maxPx);
            }
            catch (Exception ex)
            {
                Trace.Log("ico load failed " + Path.GetFileName(path) + ": " + ex.GetType().Name);
                return null;
            }
        }

        // ---- WIC：webp / heic / avif（系统装了对应解码器才成功）-----------------
        static MediaFrames FromWic(string path, int maxPx)
        {
            try
            {
                Assembly core = Assembly.Load(
                    "PresentationCore, Version=4.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35");
                Type frameType = core.GetType("System.Windows.Media.Imaging.BitmapFrame");
                Type optionsType = core.GetType("System.Windows.Media.Imaging.BitmapCreateOptions");
                Type cacheType = core.GetType("System.Windows.Media.Imaging.BitmapCacheOption");
                MethodInfo create = frameType.GetMethod("Create",
                    new Type[] { typeof(Uri), optionsType, cacheType });
                object frame = create.Invoke(null, new object[]
                {
                    new Uri(path), Enum.Parse(optionsType, "None"), Enum.Parse(cacheType, "OnLoad")
                });

                Type encoderType = core.GetType("System.Windows.Media.Imaging.PngBitmapEncoder");
                object encoder = Activator.CreateInstance(encoderType);
                object frames = encoderType.GetProperty("Frames").GetValue(encoder, null);
                frames.GetType().GetMethod("Add", new Type[] { frameType })
                    .Invoke(frames, new object[] { frame });

                using (MemoryStream memory = new MemoryStream())
                {
                    encoderType.GetMethod("Save", new Type[] { typeof(Stream) })
                        .Invoke(encoder, new object[] { memory });
                    memory.Position = 0;
                    using (Image decoded = Image.FromStream(memory))
                        return Single(new Bitmap(decoded), maxPx);
                }
            }
            catch (Exception ex)
            {
                Trace.Log("wic load failed " + Path.GetFileName(path) + ": " +
                          (ex.InnerException != null ? ex.InnerException.GetType().Name : ex.GetType().Name));
                return null;
            }
        }

        // ---- SVG：自己写的极简光栅化器 ----------------------------------------
        static MediaFrames FromSvg(string path, int maxPx)
        {
            try
            {
                Bitmap bitmap = SvgArt.Render(path, maxPx);
                if (bitmap == null) return null;
                MediaFrames result = new MediaFrames();
                result.Frames = new Bitmap[] { bitmap };
                result.Delays = new int[] { 100 };
                return result;
            }
            catch (Exception ex)
            {
                Trace.Log("svg load failed " + Path.GetFileName(path) + ": " + ex.GetType().Name);
                return null;
            }
        }

        // ---- Shell 缩略图：放进子进程里跑 --------------------------------------
        // 直接在本进程里调 IShellItemImageFactory 会被第三方缩略图扩展的
        // AccessViolation 带走整个进程（corrupted state 异常 catch 不住），
        // 所以统一让本 exe 的 --thumb 模式在子进程里取图，挂了也只是少一张图。
        static MediaFrames FromShell(string path, int maxPx)
        {
            string temp = Path.Combine(Path.GetTempPath(), "sdthumb" + Guid.NewGuid().ToString("N") + ".png");
            try
            {
                string exe;
                try { exe = Process.GetCurrentProcess().MainModule.FileName; }
                catch { return null; }
                ProcessStartInfo si = new ProcessStartInfo(exe,
                    "--thumb \"" + path + "\" \"" + temp + "\"");
                // UseShellExecute=true 很关键：子进程不继承主进程的 stdio 管道，
                // 否则某些宿主会把“管道一直开着”误当成主进程还没退出。
                si.UseShellExecute = true;
                si.CreateNoWindow = true;
                si.WindowStyle = ProcessWindowStyle.Hidden;
                using (Process child = Process.Start(si))
                {
                    if (child == null) return null;
                    if (!child.WaitForExit(4000))
                    {
                        try { child.Kill(); } catch { }
                        return null;
                    }
                }
                if (!File.Exists(temp)) return null;
                Bitmap shot = new Bitmap(temp);
                return Single(shot, maxPx);
            }
            catch (Exception ex)
            {
                Trace.Log("shell thumb isolated failed " + Path.GetFileName(path) + ": " + ex.GetType().Name);
                return null;
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }

        // 子进程入口：真正调 Shell 取缩略图/图标，存成 PNG 就退。
        internal static void WriteThumb(string path, string output)
        {
            MediaFrames frames = FromShellInProc(path, 256);
            if (frames == null) return;
            try
            {
                using (Bitmap frame = (Bitmap)frames.Frames[0].Clone())
                    frame.Save(output, ImageFormat.Png);
            }
            finally
            {
                frames.Dispose();
            }
        }

        // ---- Shell 缩略图：本体（只在 --thumb 子进程里调用） -------------------
        static MediaFrames FromShellInProc(string path, int maxPx)
        {
            IntPtr hbitmap = IntPtr.Zero;
            try
            {
                Guid iid = typeof(IShellItemImageFactory).GUID;
                IShellItemImageFactory factory;
                SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out factory);
                if (factory == null) return null;
                int hr;
                try { hr = factory.GetImage(new SIZE(256, 256), 0x1, out hbitmap); }   // THUMBNAILONLY
                catch (COMException) { hr = -1; }
                if (hr != 0 || hbitmap == IntPtr.Zero)
                {
                    // 没有缩略图扩展时退回“文件图标”，总比报错强。
                    hr = factory.GetImage(new SIZE(256, 256), 0x4, out hbitmap);     // ICONONLY
                }
                if (hr != 0 || hbitmap == IntPtr.Zero) return null;
                using (Bitmap picked = Image.FromHbitmap(hbitmap))
                    return Single(picked, maxPx);
            }
            catch (Exception ex)
            {
                Trace.Log("shell thumb failed " + Path.GetFileName(path) + ": " + ex.GetType().Name);
                return null;
            }
            finally
            {
                if (hbitmap != IntPtr.Zero) DeleteObject(hbitmap);
            }
        }

        // ---- 公共：单帧封装 / 等比缩放 ----------------------------------------
        static MediaFrames Single(Bitmap source, int maxPx)
        {
            try
            {
                float scale = Math.Min(1f, (float)maxPx / Math.Max(source.Width, source.Height));
                int w = Math.Max(1, (int)Math.Round(source.Width * scale));
                int h = Math.Max(1, (int)Math.Round(source.Height * scale));
                Bitmap scaled = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                using (Graphics g = Graphics.FromImage(scaled))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.Clear(Color.Transparent);
                    g.DrawImage(source, new Rectangle(0, 0, w, h));
                }
                MediaFrames result = new MediaFrames();
                result.Frames = new Bitmap[] { scaled };
                result.Delays = new int[] { 100 };
                return result;
            }
            finally
            {
                source.Dispose();
            }
        }

        // ---- Shell COM --------------------------------------------------------
        [StructLayout(LayoutKind.Sequential)]
        struct SIZE
        {
            internal int cx, cy;
            internal SIZE(int x, int y) { cx = x; cy = y; }
        }

        [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItemImageFactory
        {
            [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr phbm);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        static extern void SHCreateItemFromParsingName(string path, IntPtr bindContext,
            ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory factory);

        [DllImport("gdi32.dll")]
        static extern bool DeleteObject(IntPtr handle);
    }
}
