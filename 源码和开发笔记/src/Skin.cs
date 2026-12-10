// 绘制原语与设计令牌：配色、字体、渐变、齿轮、按钮、图标。

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

namespace ScreenDimmer
{
    // 皮肤：一套太阳 ─ 月亮 ─ 齿轮的矢量标记，胶囊、设置行、任务栏图标共用。
    static class Skin
    {
        internal static readonly Color BodyTop = Color.FromArgb(58, 61, 71);
        internal static readonly Color BodyBottom = Color.FromArgb(26, 28, 34);
        internal static readonly Color TrackBg = Color.FromArgb(62, 66, 78);
        internal static readonly Color Warm = Color.FromArgb(255, 178, 84);
        internal static readonly Color WarmTop = Color.FromArgb(255, 232, 158);
        internal static readonly Color Moon = Color.FromArgb(166, 172, 184);
        internal static readonly Color MoonTop = Color.FromArgb(228, 232, 240);
        internal static readonly Color MoonRay = Color.FromArgb(150, 168, 200);
        internal static readonly Color TextColor = Color.FromArgb(238, 234, 226);
        internal static readonly Color Dim = Color.FromArgb(146, 152, 165);
        internal static readonly Color Soft = Color.FromArgb(184, 190, 202);
        internal static readonly Color ButtonFill = Color.FromArgb(44, 47, 57);
        internal static readonly Color SliderGroove = Color.FromArgb(20, 22, 28);
        internal static readonly Color SliderFill = Color.FromArgb(168, 174, 188);
        internal static readonly Color ButtonHot = Color.FromArgb(60, 64, 76);
        internal static readonly Color Hole = Color.FromArgb(20, 22, 28);

        const float StrokeMax = 204f;
        const float StrokeSpan = 0.5f;
        internal const float RayThird = 1f / 3f;   // 数值到三分之一处太阳光芒完全隐去
        internal const float SunTip = 1.62f;       // 光芒三角形尖端半径 / 圆半径
        // 光芒根部半径 / 圆半径。必须小于 1：原来停在 1.05，圆盘和光芒之间留出的一圈
        // 背景色会被看成“太阳外面描了一圈黑边”，远看就是旗徽上那种硬轮廓。
        internal const float SunBase = 0.95f;

        // ---- 字体 --------------------------------------------------------------

        static readonly Dictionary<string, Font> fonts = new Dictionary<string, Font>();

        internal static Font F(float size, FontStyle style)
        {
            string key = size.ToString("0.##", CultureInfo.InvariantCulture) + "/" + (int)style;
            Font font;
            if (fonts.TryGetValue(key, out font)) return font;
            try { font = new Font("Microsoft YaHei UI", size, style, GraphicsUnit.Point); }
            catch
            {
                try { font = new Font("Segoe UI", size, style, GraphicsUnit.Point); }
                catch { font = SystemFonts.DefaultFont; }
            }
            fonts[key] = font;
            return font;
        }

        // ---- 基础零件 ----------------------------------------------------------

        internal static void Label(Graphics g, string text, Font font, Color color,
            RectangleF rect, StringAlignment align, float alpha)
        {
            color = Ink.Alpha(color, alpha);
            Ink.Text(g, text, font, color, rect, align, true);
        }

        // 和按钮文字同一套比例：纵向 1.15、横向 1.05。这里不画底板，只借它的字形，
        // 所以三个标签和三个按钮放在一起时笔画的长宽比完全一致。
        internal static void LabelButton(Graphics g, string text, float size, Color color,
            RectangleF rect, StringAlignment align, float alpha)
        {
            if (alpha <= 0.004f) return;
            float cy = rect.Top + rect.Height / 2f;
            float ax = align == StringAlignment.Near ? rect.Left
                : (align == StringAlignment.Far ? rect.Right : rect.Left + rect.Width / 2f);
            GraphicsState state = g.Save();
            g.TranslateTransform(ax, cy);
            g.ScaleTransform(TextStretchX / TextStretchY, 1f);
            g.TranslateTransform(-ax, -cy);
            Ink.Text(g, text, F(size * TextStretchY, FontStyle.Regular),
                Ink.Alpha(color, alpha), rect, align, false);
            g.Restore(state);
        }

        internal static void Button(Graphics g, RectangleF r, string text, float hot, float alpha)
        {
            Button(g, r, r, text, hot, alpha);
        }

        // 文字比底板多一点：纵向拉 15%、横向拉 5%。不走整体缩放 —— 放大字号再横向压回来，
        // 竖着永远是真实字号，字才不发虚。
        const float TextStretchX = 1.05f;
        const float TextStretchY = 1.15f;

        internal static void Button(Graphics g, RectangleF r, RectangleF textRect, string text,
            float hot, float alpha)
        {
            if (alpha <= 0.004f) return;
            using (GraphicsPath path = Ink.Round(r, Math.Min(r.Height / 2f, UiScale.Px(11))))
            {
                Ink.Fill(g, path, Ink.Alpha(Ink.Mix(ButtonFill, ButtonHot, hot), alpha));
                Ink.Edge(g, path, Color.FromArgb((int)((34 + 58 * hot) * alpha), 255, 255, 255), 1f);
            }

            GraphicsState state = g.Save();
            float cx = textRect.Left + textRect.Width / 2f;
            float cy = textRect.Top + textRect.Height / 2f;
            g.TranslateTransform(cx, cy);
            g.ScaleTransform(TextStretchX / TextStretchY, 1f);
            g.TranslateTransform(-cx, -cy);
            Ink.Text(g, text, F(9f * TextStretchY, FontStyle.Regular),
                Ink.Alpha(Ink.Mix(TextColor, Color.White, hot * 0.35f), alpha),
                textRect, StringAlignment.Center, false);
            g.Restore(state);
        }

        // 一根轨道：底色 + 高亮段（整条一个暖黄→月灰的渐变，颜色只跟横向位置有关）。
        internal static void Track(Graphics g, RectangleF r, float from, float to, float alpha)
        {
            float radius = Math.Max(1.5f, r.Height / 2f);
            using (GraphicsPath path = Ink.Round(r, radius))
                Ink.Fill(g, path, Color.FromArgb((int)(102 * alpha), TrackBg));

            float a = Math.Min(from, to), b = Math.Max(from, to);
            if (b - a < 0.0005f) return;
            RectangleF seg = RectangleF.FromLTRB(
                r.Left + r.Width * a, r.Top, r.Left + r.Width * b, r.Bottom);
            if (seg.Width < 0.6f) return;

            GraphicsState state = g.Save();
            // 用 Intersect 而不是 Replace：滑块下面那圈遮挡也是在裁剪区里，
            // 这里一旦 Replace 就会把遮挡裁掉，亮条又会从月牙缺口里穿出来。
            using (GraphicsPath clip = Ink.Round(r, radius)) g.SetClip(clip, CombineMode.Intersect);
            using (LinearGradientBrush brush = new LinearGradientBrush(r,
                Ink.Alpha(Warm, alpha), Ink.Alpha(Moon, alpha), LinearGradientMode.Horizontal))
                g.FillRectangle(brush, seg);
            using (LinearGradientBrush brush = new LinearGradientBrush(r,
                Color.FromArgb((int)(74 * alpha), 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90f))
                g.FillRectangle(brush, seg);
            g.Restore(state);
        }

        // 设置里的滑动条：一根粗胶囊槽 + 一段灰色高亮。
        // 槽做成有内阴影/底部反光的凹槽，亮部做成带顶部高光和底部投影的凸起；
        // 即使拖到最左侧，亮部也保留一小截，不会被直接“擦掉”。
        internal static void Slider(Graphics g, RectangleF groove, float radius, float t, float alpha)
        {
            Slider(g, groove, radius, t, alpha, Color.Empty, groove.Height * 0.21f);
        }

        // tint 参数只为兼容旧调用保留，现在一律忽略：滑条是一块金属件，
        // 颜色钉死在月白/钛灰这一套里，不再跟着自定义图的主色跑。
        // band = 高光/阴影那一条的厚度（px），由 SliderKit 按 dip 折算后传进来。
        internal static void Slider(Graphics g, RectangleF groove, float radius, float t, float alpha,
            Color tint)
        {
            Slider(g, groove, radius, t, alpha, tint, groove.Height * 0.21f);
        }

        internal static void Slider(Graphics g, RectangleF groove, float radius, float t, float alpha,
            Color tint, float band)
        {
            if (alpha <= 0.004f || groove.Height < 2f) return;
            float cy = groove.Top + groove.Height / 2f;
            float left = groove.Left + radius;
            float right = groove.Right - radius;
            // 槽的两个端头是半圆：圆心钉在 left / right 上，半径跟着厚度变（= h/2）。
            // 圆形随厚度向外长，圆心绝不平移——滑条变厚/变薄时两端不会“缩进去一点”。
            float cap = Math.Max(1.5f, groove.Height * 0.5f);
            RectangleF body = RectangleF.FromLTRB(left - cap, cy - cap, right + cap, cy + cap);
            t = Ease.Clamp01(t);
            float x = left + (right - left) * t;

            // ---- 凹槽：外投影 + 上暗下亮的竖向渐变 + 上阴影带 / 下高光带 ----
            // 两条带的厚度都由 band 决定（调用方按 dip 折算），跟“上高光下阴影”的
            // 滑块正好相反：凹进去的东西，上沿吃阴影、下沿反而被托亮。
            using (GraphicsPath path = Ink.Round(body, cap))
            {
                GraphicsState lifted = g.Save();
                g.TranslateTransform(0f, 1.4f);
                Ink.Fill(g, path, Color.FromArgb((int)(46 * alpha), 0, 0, 0));
                g.Restore(lifted);

                // 整条槽只填一笔四段渐变：以前是“基底渐变 + 上半段一块独立的内阴影
                // 矩形”，那块矩形的下边界落在 62% 高度上，21px 高的槽里就是一道横贯
                // 全宽的暗线。改成一条曲线（上沿最暗、到底部转为反光）就没有硬边界了。
                Color top = Color.FromArgb((int)(214 * alpha), 12, 13, 18);
                Color upper = Color.FromArgb((int)(214 * alpha), 24, 26, 33);
                Color lower = Color.FromArgb((int)(214 * alpha), 39, 42, 52);
                Color foot = Color.FromArgb((int)(214 * alpha), 50, 54, 66);
                using (LinearGradientBrush baseFill = new LinearGradientBrush(body, top, foot, 90f))
                {
                    baseFill.InterpolationColors = new ColorBlend
                    {
                        Colors = new Color[] { top, upper, lower, foot },
                        Positions = new float[] { 0f, 0.34f, 0.72f, 1f }
                    };
                    g.FillPath(baseFill, path);
                }

                GraphicsState clipped = g.Save();
                g.SetClip(path, CombineMode.Replace);
                // 上阴影带：紧贴顶沿往下的一段黑，压出“挖进去”的深度。
                float topBand = Math.Max(1.2f, band * 0.72f);
                RectangleF topBox = new RectangleF(body.Left, body.Top, body.Width, topBand);
                using (LinearGradientBrush upperShade = new LinearGradientBrush(topBox,
                    Color.FromArgb((int)(52 * alpha), 0, 0, 0), Color.FromArgb(0, 0, 0, 0), 90f))
                    g.FillRectangle(upperShade, topBox);
                // 下高光带：一窄条渐变而不是 1px 实线，既能托住滑块的底沿，
                // 又不会在槽底再添一条“线”。厚度同样吃 band。
                float lipH = Math.Max(1.4f, band * 0.8f);
                RectangleF lipBox = new RectangleF(body.Left, body.Bottom - lipH, body.Width, lipH);
                using (LinearGradientBrush lip = new LinearGradientBrush(lipBox,
                    Color.FromArgb(0, 255, 255, 255), Color.FromArgb((int)(26 * alpha), 226, 233, 244), 90f))
                    g.FillRectangle(lip, lipBox);
                g.Restore(clipped);

                using (Pen edge = new Pen(Color.FromArgb((int)(74 * alpha), 0, 0, 0), 1f))
                    g.DrawPath(edge, path);
            }

            // ---- 亮部：最左端正好收成一个与槽端同心的圆 ----
            // 圆头半径跟槽一样按厚度走（cap），圆心仍是 left，所以 t=0 时就是一个
            // 和端头半圆完全同心的圆，不会因为滑条变厚而错位。
            float span = x - left;
            float fillW = Math.Max(span + cap * 2f, cap * 2f);
            RectangleF fill = new RectangleF(left - cap, body.Top, fillW, body.Height);
            using (GraphicsPath path = Ink.Round(fill, cap))
            {
                GraphicsState lifted = g.Save();
                g.TranslateTransform(0f, 1.2f);
                Ink.Fill(g, path, Color.FromArgb((int)(64 * alpha), 0, 0, 0));
                g.Restore(lifted);

                // 亮部是根圆柱：顶部近乎镜面，中段快速转灰，底部压到深一档，
                // 再叠顶部细高光和底部内阴影 —— 光只从上方来，立体感靠这四层堆。
                // 对比度比上一版收了一档：255→96 那套在高 DPI 下白边太抢眼。
                using (LinearGradientBrush lit = new LinearGradientBrush(fill,
                    Color.FromArgb((int)(246 * alpha), 252, 253, 255),
                    Color.FromArgb((int)(246 * alpha), 112, 117, 130), 90f))
                {
                    lit.InterpolationColors = new ColorBlend
                    {
                        Colors = new Color[]
                        {
                            Color.FromArgb((int)(246 * alpha), 252, 253, 255),
                            Color.FromArgb((int)(246 * alpha), 238, 242, 249),
                            Color.FromArgb((int)(246 * alpha), 204, 210, 222),
                            Color.FromArgb((int)(246 * alpha), 170, 176, 189),
                            Color.FromArgb((int)(246 * alpha), 134, 140, 153),
                            Color.FromArgb((int)(246 * alpha), 112, 117, 130)
                        },
                        Positions = new float[] { 0f, 0.06f, 0.40f, 0.70f, 0.92f, 1f }
                    };
                    g.FillPath(lit, path);
                }

                GraphicsState clipped = g.Save();
                g.SetClip(path, CombineMode.Replace);
                // 上高光带：贴着顶沿的一条白，亮度随 band 收放。
                float sheenOff = Math.Max(0.8f, band * 0.3f);
                using (Pen sheen = new Pen(Color.FromArgb((int)(126 * alpha), 255, 255, 255), 1f))
                    g.DrawLine(sheen, fill.Left + cap, fill.Top + sheenOff,
                        fill.Right - cap, fill.Top + sheenOff);
                // 下阴影带：上沿透明、下沿压深，让圆柱真正“落”在槽里。
                float shadeH = Math.Max(3f, band * 1.55f);
                RectangleF shadeBox = new RectangleF(fill.Left, fill.Bottom - shadeH,
                    fill.Width, shadeH);
                using (LinearGradientBrush shade = new LinearGradientBrush(shadeBox,
                    Color.FromArgb(0, 0, 0, 0), Color.FromArgb((int)(74 * alpha), 0, 0, 0), 90f))
                    g.FillRectangle(shade, shadeBox);
                g.Restore(clipped);

                // 描边分上下两半：上半圈打白边（顶部受光），下半圈压暗边。
                // 以前是一整圈白 rim，底沿那条 1px 白线叠在下阴影上，就是用户看到的
                // “滑动条下端多了点高光” —— 圆柱的底边应该是暗的，不是亮的。
                GraphicsState topEdge = g.Save();
                g.SetClip(new RectangleF(fill.Left - 1f, fill.Top - 1f,
                    fill.Width + 2f, fill.Height * 0.56f + 1f), CombineMode.Intersect);
                using (Pen rim = new Pen(Color.FromArgb((int)(54 * alpha), 255, 255, 255), 1f))
                    g.DrawPath(rim, path);
                g.Restore(topEdge);
                GraphicsState bottomEdge = g.Save();
                g.SetClip(new RectangleF(fill.Left - 1f, fill.Top + fill.Height * 0.52f,
                    fill.Width + 2f, fill.Height * 0.48f + 1f), CombineMode.Intersect);
                using (Pen under = new Pen(Color.FromArgb((int)(70 * alpha), 0, 0, 0), 1f))
                    g.DrawPath(under, path);
                g.Restore(bottomEdge);
            }
        }

        // 自定义滑块图：等比放进 box，再乘一个 0.5~2 的手动倍率。
        // outline=true 时先垫一圈 40% 不透明度的 2px 黑边：把图本身当蒙版，
        // 沿半径 2px 的方向各画一遍纯黑，图案内部的渐变最后由正常那次绘制盖回去。
        internal static void ArtPicture(Graphics g, Image image, float cx, float cy, float box,
            float alpha, float spin, float scale, bool outline)
        {

            if (image == null || alpha <= 0.004f || box <= 0.5f) return;
            float side = Math.Max(1f, box * Math.Max(0.05f, scale));
            RectangleF dest = new RectangleF(-side / 2f, -side / 2f, side, side);

            GraphicsState state = g.Save();
            g.TranslateTransform(cx, cy);
            if (Math.Abs(spin) > 0.05f) g.RotateTransform(spin);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            if (outline)
            {
                using (ImageAttributes attrs = new ImageAttributes())
                {
                    ColorMatrix black = new ColorMatrix(new float[][]
                    {
                        new float[] { 0f, 0f, 0f, 0f, 0f },
                        new float[] { 0f, 0f, 0f, 0f, 0f },
                        new float[] { 0f, 0f, 0f, 0f, 0f },
                        new float[] { 0f, 0f, 0f, 0.4f * alpha, 0f },
                        new float[] { 0f, 0f, 0f, 0f, 1f }
                    });
                    attrs.SetColorMatrix(black);
                    const int Steps = 12;
                    for (int i = 0; i < Steps; i++)
                    {
                        double a = Math.PI * 2.0 * i / Steps;
                        Rectangle at = new Rectangle(
                            (int)Math.Round(dest.X + (float)Math.Cos(a) * 2f),
                            (int)Math.Round(dest.Y + (float)Math.Sin(a) * 2f),
                            (int)Math.Round(side), (int)Math.Round(side));
                        g.DrawImage(image, at, 0f, 0f, image.Width, image.Height,
                            GraphicsUnit.Pixel, attrs);
                    }
                }
            }

            if (alpha < 0.998f)
            {
                using (ImageAttributes attrs = new ImageAttributes())
                {
                    ColorMatrix fade = new ColorMatrix();
                    fade.Matrix33 = alpha;
                    attrs.SetColorMatrix(fade);
                    g.DrawImage(image, Rectangle.Round(dest), 0f, 0f, image.Width, image.Height,
                        GraphicsUnit.Pixel, attrs);
                }
            }
            else
            {
                g.DrawImage(image, Rectangle.Round(dest), 0f, 0f, image.Width, image.Height,
                    GraphicsUnit.Pixel);
            }
            g.Restore(state);
        }

        // ---- 太阳 / 月亮 ------------------------------------------------------

        // detail=0 时是纯圆，之后内凹成月牙。
        // 用“两个几乎等大的圆错开”求交，才是 emoji 那种对称、两角圆润的弯月；
        // 旧版内圆太小，到最右会变成“圆盘被咬掉一口”。
        static GraphicsPath ThumbShape(float cx, float cy, float r, float m, float d)
        {
            float cut = Ease.Clamp01(m * d);
            if (cut > 0.012f)
            {
                // 前半段是“月相”：内圆从右侧切进来，圆 -> 凸月 -> 弯月；
                // 到 cut=1 时内圆半径 0.78r、偏移 0.46r：月牙更厚、两角更短，
                // 接近 emoji 的圆润弯月，而不是现在这种细长钩子。
                float ri = r * (0.32f + 0.46f * cut);
                float dist = r * (1.42f - 0.96f * cut);
                double x = (dist * dist + r * r - ri * ri) / (2.0 * dist);
                double y2 = r * r - x * x;
                if (y2 > 0.0005)
                {
                    double y = Math.Sqrt(y2);
                    float a = (float)(Math.Atan2(y, x) * 180.0 / Math.PI);
                    float b = (float)(Math.Atan2(y, x - dist) * 180.0 / Math.PI);
                    GraphicsPath moon = new GraphicsPath();
                    moon.AddArc(cx - r, cy - r, r * 2f, r * 2f, a, 360f - 2f * a);
                    moon.AddArc(cx + dist - ri, cy - ri, ri * 2f, ri * 2f, 360f - b, 2f * b - 360f);
                    moon.CloseFigure();
                    return moon;
                }
            }
            GraphicsPath full = new GraphicsPath();
            full.AddEllipse(cx - r, cy - r, r * 2f, r * 2f);
            return full;
        }

        // 滑块：远处是当前色调的圆，凑近才展开成太阳（圆 + 八道三角光芒）→ 内凹 → 月牙。
        // ratio 同时决定光芒强度与黑色描边：最左没有描边，走到中点全浓。
        // spin 转本体（月牙/高光），ringSpin 单独转外圈八道光芒：齿圈可以有额外运动。
        // 滑块那一圈光圈的颜色：暖黄 → 月灰，和 Thumb 里的 cm 用同一条曲线，
        // 这样"拖动时图标外的光圈跟着图标主色调变"在月亮这一套上也成立。
        internal static Color ThumbAccent(float morph)
        {
            float cm = Ease.Smooth((Ease.Clamp01(morph) - 0.35f) / 0.55f);
            return Ink.Mix(Warm, MoonRay, cm);
        }

        internal static void Thumb(Graphics g, float cx, float cy, float r,
            float ratio, float morph, float detail, float spin, float ringSpin, float glow, float alpha)
        {
            if (r < 0.6f || alpha <= 0.004f) return;
            float m = Ease.Clamp01(morph);
            float d = Ease.Clamp01(detail);
            // 光芒只看数值：过了三分之一就完全隐去，用的是上一版那条规则；
            // 不能跟月亮形变走，否则月牙都出来了，光还挂在外圈。
            float ray = (1f - Math.Min(1f, Ease.Clamp01(ratio) / RayThird)) * d;

            int rayAlpha = (int)(205.0 * ray * (0.32 + 0.68 * glow) * alpha);
            if (rayAlpha > 4)
            {
                double spinRad = ringSpin * Math.PI / 180.0;
                using (SolidBrush brush = new SolidBrush(Color.FromArgb(rayAlpha, Warm)))
                {
                    PointF[] tri = new PointF[3];
                    for (int i = 0; i < 8; i++)
                    {
                        double ang = Math.PI * i / 4.0 + spinRad;
                        const double spread = 0.21;
                        tri[0] = new PointF((float)(cx + Math.Cos(ang - spread) * r * SunBase),
                                            (float)(cy + Math.Sin(ang - spread) * r * SunBase));
                        tri[1] = new PointF((float)(cx + Math.Cos(ang + spread) * r * SunBase),
                                            (float)(cy + Math.Sin(ang + spread) * r * SunBase));
                        tri[2] = new PointF((float)(cx + Math.Cos(ang) * r * SunTip),
                                            (float)(cy + Math.Sin(ang) * r * SunTip));
                        g.FillPolygon(brush, tri);
                    }
                }
            }

            // 颜色比形状慢一步：前 35% 保持暖黄，再平滑过渡到月灰。
            float cm = Ease.Smooth((m - 0.35f) / 0.55f);
            Color halo = Ink.Mix(Warm, MoonRay, cm);

            using (GraphicsPath haze = new GraphicsPath())
            {
                float hr = r + Math.Max(4f, r / 2f);
                haze.AddEllipse(cx - hr, cy - hr, hr * 2f, hr * 2f);
                using (PathGradientBrush brush = new PathGradientBrush(haze))
                {
                    brush.CenterColor = Color.FromArgb(
                        (int)((60 + 62 * glow) * (1f - 0.55f * m) * (0.55f + 0.45f * d) * alpha), halo);
                    brush.SurroundColors = new Color[] { Color.FromArgb(0, halo) };
                    brush.FocusScales = new PointF(0.12f, 0.12f);
                    g.FillPath(brush, haze);
                }
            }

            // 太阳形态（光芒全出、ratio≈0）时本体只收 0.5 像素：光芒根部已经缩到 0.95r
            // 插在圆盘底下，圆盘再像原来那样收 1 像素反而会把根部露出来、缝里透出背景色。
            // sun=0 时完全不影响。
            float sun = Ease.Smooth(Ease.Clamp01(ray));
            float rr = r - 0.5f * sun;

            RectangleF area = new RectangleF(
                (float)Math.Floor(cx - rr), (float)Math.Floor(cy - rr),
                Math.Max(2f, (float)Math.Ceiling(rr * 2f)), Math.Max(2f, (float)Math.Ceiling(rr * 2f)));

            using (GraphicsPath shape = ThumbShape(cx, cy, rr, m, d))
            {
                if (Math.Abs(spin) > 0.01f)
                {
                    using (Matrix rot = new Matrix())
                    {
                        rot.RotateAt(spin, new PointF(cx, cy));
                        shape.Transform(rot);
                    }
                }

                using (GraphicsPath shadow = (GraphicsPath)shape.Clone())
                using (Matrix shift = new Matrix())
                {
                    shift.Translate(1f, 2f);
                    shadow.Transform(shift);
                    // 太阳形态把投影一起收掉：深色圆盘在亮黄盘外圈糊成一圈黑边，
                    // 和上面那条描边叠在一起就是"旗徽"那种硬轮廓。
                    Ink.Fill(g, shadow, Color.FromArgb((int)((80 - 80 * sun) * alpha), 0, 0, 0));
                }

                Ink.Fill(g, shape, new LinearGradientBrush(area,
                    Ink.Alpha(Ink.Mix(WarmTop, MoonTop, cm), alpha),
                    Ink.Alpha(Ink.Mix(Warm, Moon, cm), alpha), 90f));

                GraphicsState state = g.Save();
                g.SetClip(shape, CombineMode.Replace);
                using (SolidBrush sheen = new SolidBrush(
                    Color.FromArgb((int)((90 - 55 * m) * alpha), 255, 255, 255)))
                {
                    // 高光跟着 spin 绕圆心转：圆形本体自己转是看不出来的，
                    // 让光斑兜圈，滑块被靠近时才有一记“翻面”的手感。
                    if (Math.Abs(spin) > 0.01f)
                    {
                        using (GraphicsPath light = new GraphicsPath())
                        {
                            light.AddEllipse(cx - rr * 0.62f, cy - rr * 0.78f, rr * 0.86f, rr * 0.62f);
                            using (Matrix rot = new Matrix())
                            {
                                rot.RotateAt(spin, new PointF(cx, cy));
                                light.Transform(rot);
                            }
                            g.FillPath(sheen, light);
                        }
                    }
                    else g.FillEllipse(sheen, cx - rr * 0.62f, cy - rr * 0.78f, rr * 0.86f, rr * 0.62f);
                }
                g.Restore(state);

                // 描边的黑度：缩成圆形时（鼠标离窗口近、离滑条远，detail≈0）固定 80%（StrokeMax
                // 本身就是 204），这样它在任何底色上都立得住；长成太阳（光齿全出来、ratio≈0）时
                // 完全不描边——光芒已经贴着圆盘长出来，再加一条深边就成了"白太阳 + 八道光芒"
                // 那种旗徽图案。两个分量各自跟着 sun / detail 连续渐变，连宽度也一起插值，
                // 所以形态来回过渡时不会跳一下。
                float strokeMix = Ease.Lerp(1f, Ease.Smooth(ratio / StrokeSpan), d);
                float circleStroke = StrokeMax * strokeMix;
                float sunStroke = 0f;                 // 太阳形态彻底不描边
                int stroke = (int)(Math.Max(circleStroke, sunStroke) * alpha);
                float edgeW = Ease.Lerp(1f, Math.Max(1f, rr * 0.185f),
                    circleStroke / Math.Max(1f, circleStroke + sunStroke));
                if (stroke > 2)
                    Ink.Edge(g, shape, Color.FromArgb(stroke, 0, 0, 0), edgeW);
            }
        }

        // ---- 齿轮 --------------------------------------------------------------

        // 齿形的单位圆模板：九齿 × 4 点（齿根、齿顶、齿顶、齿根），齿根 0.76r。
        // 角度是固定的，启动时算一次，之后每帧只做旋转。
        static readonly PointF[] GearUnit = BuildGearUnit();

        static PointF[] BuildGearUnit()
        {
            const int teeth = 9;
            const float root = 0.76f;
            double step = Math.PI * 2.0 / teeth;
            double half = step * 0.31, tipHalf = step * 0.155;
            PointF[] p = new PointF[teeth * 4];
            for (int i = 0; i < teeth; i++)
            {
                double a = i * step;
                p[i * 4] = Unit(a - half, root);
                p[i * 4 + 1] = Unit(a - tipHalf, 1f);
                p[i * 4 + 2] = Unit(a + tipHalf, 1f);
                p[i * 4 + 3] = Unit(a + half, root);
            }
            return p;
        }

        static PointF Unit(double angle, float radius)
        {
            return new PointF((float)Math.Cos(angle) * radius,
                              (float)Math.Sin(angle) * radius);
        }

        // 九齿，齿根 0.76r、齿顶 1.0r，中间挖一个暗孔。warm 用来把配色拉向暖黄，
        // hot 是“被鼠标靠近”的强度。立体感拆成四层：投影 -> 厚度侧壁 -> 顶面径向渐变
        // -> 每个齿边的受光/背光倒角，再加中心孔环的高光；不依赖任何图片。
        internal static void Gear(Graphics g, float cx, float cy, float r, float spin,
            float alpha, float warm, float hot = 0f)
        {
            if (r < 1.5f || alpha <= 0.004f) return;
            // 齿轮每帧都要画：面板里两条滑条的滑块 + 左下角那颗大齿轮，一帧最多 3 次。
            // 原来每个点现算一次 sin/cos（9 齿 × 4 点 = 36 次），一帧光这一项就是上百次
            // 三角函数。齿形本身是死的，先在单位圆上算好一份，运行时只做一次旋转
            // （2 次 sin/cos）+ 乘半径 + 平移，画出来的点一个像素都不差。
            float cosS = (float)Math.Cos(spin * Math.PI / 180.0);
            float sinS = (float)Math.Sin(spin * Math.PI / 180.0);
            PointF[] points = new PointF[GearUnit.Length];
            for (int i = 0; i < GearUnit.Length; i++)
            {
                float ux = GearUnit[i].X, uy = GearUnit[i].Y;
                points[i] = new PointF(
                    cx + (ux * cosS - uy * sinS) * r,
                    cy + (ux * sinS + uy * cosS) * r);
            }

            int a255 = (int)(255 * alpha);
            Color top = Color.FromArgb(a255, 224, 230, 241);
            Color bottom = Color.FromArgb(a255, 122, 129, 145);
            if (warm > 0.002f)
            {
                top = Ink.Mix(top, Color.FromArgb(a255, 255, 225, 164), warm);
                bottom = Ink.Mix(bottom, Color.FromArgb(a255, 232, 160, 82), warm);
            }
            Color sideTop = Ink.Mix(bottom, Color.FromArgb(a255, 74, 79, 92), 0.45f);
            Color sideBottom = Color.FromArgb(a255, 54, 58, 70);
            int shade = (int)((125 + 80 * hot) * alpha);
            float depth = Math.Max(0.85f, r * 0.065f) * (1f + 0.18f * hot);

            using (GraphicsPath path = new GraphicsPath())
            {
                path.AddPolygon(points);
                RectangleF box = new RectangleF(cx - r, cy - r, r * 2f, r * 2f);

                // 1) 地面投影：右下薄薄一层，齿轮像是浮在面板上。
                using (GraphicsPath shadow = (GraphicsPath)path.Clone())
                using (Matrix shift = new Matrix())
                {
                    shift.Translate(0f, depth + 1.1f);
                    shadow.Transform(shift);
                    Ink.Fill(g, shadow, Color.FromArgb((int)(64 * alpha), 0, 0, 0));
                }

                // 2) 厚度侧壁：把轮廓整体下移后填暗色，底边就比顶面低一层。
                using (GraphicsPath side = (GraphicsPath)path.Clone())
                using (Matrix shift = new Matrix())
                {
                    shift.Translate(0f, depth);
                    side.Transform(shift);
                    using (LinearGradientBrush wall = new LinearGradientBrush(
                        new RectangleF(cx - r, cy - r + depth, r * 2f, r * 2f + depth),
                        sideTop, sideBottom, 90f))
                        g.FillPath(wall, side);
                    Ink.Edge(g, side, Color.FromArgb((int)((150 + 40 * hot) * alpha), 20, 22, 28),
                        Math.Max(0.8f, r * 0.045f));
                }

                // 3) 顶面：左上亮、右下暗的斜向渐变。
                // 这里以前用星形 PathGradient：中心到 36 个齿点各拉一条色带，
                // 会在轴心周围形成九瓣“花瓣”阴影；线性渐变没有这种径向色带。
                using (LinearGradientBrush face = new LinearGradientBrush(
                    box, Ink.Mix(top, Color.White, 0.06f), bottom, 58f))
                    g.FillPath(face, path);

                // 再叠一层“圆形”柔光把中心提亮。注意这里必须用圆形路径：
                // 用齿轮星形路径做 PathGradient 才会在轴心拉出九瓣色带。
                using (GraphicsPath bloom = new GraphicsPath())
                {
                    bloom.AddEllipse(cx - r * 0.95f, cy - r * 1.08f, r * 1.28f, r * 1.28f);
                    GraphicsState faceState = g.Save();
                    g.SetClip(path, CombineMode.Intersect);
                    using (PathGradientBrush glow = new PathGradientBrush(bloom))
                    {
                        glow.CenterColor = Color.FromArgb(
                            (int)(54 * alpha), Ink.Mix(top, Color.White, 0.18f));
                        glow.SurroundColors = new Color[] { Color.FromArgb(0, top) };
                        glow.FocusScales = new PointF(0.28f, 0.28f);
                        g.FillPath(glow, bloom);
                    }
                    g.Restore(faceState);
                }
                using (LinearGradientBrush shadeBrush = new LinearGradientBrush(box,
                    Color.FromArgb(0, 255, 255, 255), Color.FromArgb((int)(66 * alpha), 0, 0, 0), 90f))
                    g.FillPath(shadeBrush, path);

                // 4) 逐边倒角：朝左上的边提亮，朝右下的边压暗，齿的棱才立得起来。
                float lightX = -0.62f, lightY = -0.78f;
                using (Pen bevel = new Pen(Color.White, Math.Max(0.7f, r * 0.032f)))
                {
                    bevel.StartCap = LineCap.Round;
                    bevel.EndCap = LineCap.Round;
                    for (int i = 0; i < points.Length; i++)
                    {
                        PointF p = points[i], q = points[(i + 1) % points.Length];
                        float nx = (p.X + q.X) * 0.5f - cx;
                        float ny = (p.Y + q.Y) * 0.5f - cy;
                        float len = (float)Math.Sqrt(nx * nx + ny * ny);
                        if (len < 0.01f) continue;
                        float lit = (nx / len) * lightX + (ny / len) * lightY;
                        if (lit > 0.10f)
                            bevel.Color = Color.FromArgb((int)((34 + 34 * hot) * alpha * lit), 255, 255, 255);
                        else if (lit < -0.16f)
                            bevel.Color = Color.FromArgb((int)(30 * alpha * -lit), 0, 0, 0);
                        else continue;
                        g.DrawLine(bevel, p, q);
                    }
                }

                // 顶面高光只裁在齿轮内部，避免盖到侧壁。
                GraphicsState clipped = g.Save();
                g.SetClip(path, CombineMode.Replace);
                using (SolidBrush gloss = new SolidBrush(Color.FromArgb((int)(40 * alpha), 255, 255, 255)))
                    g.FillEllipse(gloss, cx - r * 0.52f, cy - r * 0.62f, r * 0.72f, r * 0.30f);
                g.Restore(clipped);

                Ink.Edge(g, path, Color.FromArgb(shade, 0, 0, 0), 1f + 0.5f * hot);
            }

            // 中心孔：毂只做简单的上亮下暗，不再用径向渐变（那也是花瓣纹的来源之一）；
            // 轴心整块纯黑，再压一圈粗黑描边，孔口和轮面之间有清楚的黑色轮廓。
            float hr = r * 0.285f;
            RectangleF hub = new RectangleF(cx - hr * 1.26f, cy - hr * 1.26f, hr * 2.52f, hr * 2.52f);
            using (GraphicsPath ring = new GraphicsPath())
            {
                ring.AddEllipse(hub);
                using (LinearGradientBrush brush = new LinearGradientBrush(
                    hub, Ink.Mix(top, Color.White, 0.14f), bottom, 90f))
                    g.FillPath(brush, ring);
                Ink.Edge(g, ring, Color.FromArgb((int)((90 + 40 * hot) * alpha), 0, 0, 0), 1f);
            }

            RectangleF holeRect = new RectangleF(cx - hr, cy - hr, hr * 2f, hr * 2f);
            using (GraphicsPath hole = new GraphicsPath())
            {
                hole.AddEllipse(holeRect);
                // 镂空：中心不再是一块死黑，只压暗 75%（能透出一点面板的底色和渐变），
                // 边缘也从硬黑改成一层薄的暗环，近看才有“钻穿”的感觉。
                Ink.Fill(g, hole, Color.FromArgb((int)(a255 * 0.75f), 0, 0, 0));
                Ink.Edge(g, hole, Color.FromArgb((int)(a255 * 0.45f), 0, 0, 0),
                    Math.Max(1.5f, hr * 0.14f));
            }
        }

        // ---- 自定义图片 --------------------------------------------------------

        // 等比缩放到 box 见方，绕自身中心转 spin，alpha 用颜色矩阵整体淡入淡出。
        internal static void Picture(Graphics g, Image image, float cx, float cy, float box,
            float alpha, float spin)
        {
            if (image == null || box < 1f || alpha <= 0.004f) return;
            float scale = Math.Min(box / image.Width, box / image.Height);
            float w = image.Width * scale, h = image.Height * scale;
            RectangleF rect = new RectangleF(cx - w / 2f, cy - h / 2f, w, h);

            GraphicsState state = g.Save();
            if (Math.Abs(spin) > 0.01f)
            {
                g.TranslateTransform(cx, cy);
                g.RotateTransform(spin);
                g.TranslateTransform(-cx, -cy);
            }
            if (alpha < 0.998f)
            {
                ColorMatrix matrix = new ColorMatrix();
                matrix.Matrix33 = alpha;
                using (ImageAttributes attributes = new ImageAttributes())
                {
                    attributes.SetColorMatrix(matrix);
                    g.DrawImage(image,
                        new Rectangle((int)Math.Round(rect.X), (int)Math.Round(rect.Y),
                            Math.Max(1, (int)Math.Round(w)), Math.Max(1, (int)Math.Round(h))),
                        0, 0, image.Width, image.Height, GraphicsUnit.Pixel, attributes);
                }
            }
            else g.DrawImage(image, rect);
            g.Restore(state);
        }

        // ---- 图标 --------------------------------------------------------------

        internal static class Logo
        {
            internal const int Size = 48;

            // 纯代码画 HICON：透明背景上直接是当前实时 logo，不铺底板、不读图片素材。
            internal static void Install(Form form, float ratio, float morph, float detail,
                float spin, float ringSpin, float glow, Image image,
                ref IntPtr handle, ref Icon icon)
            {
                using (Bitmap bitmap = new Bitmap(Size, Size, PixelFormat.Format32bppArgb))
                {
                    using (Graphics g = Graphics.FromImage(bitmap))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.Clear(Color.Transparent);
                        if (image != null)
                            Picture(g, image, Size / 2f, Size / 2f, Size * 0.88f, 1f, 0f);
                        else
                            Thumb(g, Size / 2f, Size / 2f, Size * 0.34f, ratio, morph, detail, spin, ringSpin, glow, 1f);
                    }

                    IntPtr next = bitmap.GetHicon();
                    IntPtr previousHandle = handle;
                    Icon previousIcon = icon;
                    handle = next;
                    icon = Icon.FromHandle(next);   // 只包装，不拥有 next；HICON 仍由 DestroyIcon 释放
                    form.Icon = icon;
                    if (previousHandle != IntPtr.Zero) NativeMethods.DestroyIcon(previousHandle);
                    if (previousIcon != null) previousIcon.Dispose();
                }
            }

            // 多尺寸 .ico（PNG 负载）：每个尺寸现画，透明底、无图片素材。
            // 画的就是运行时那颗太阳/月亮滑块（旧版一直这么做），emoji 版看着太怪，退回自绘。
            internal static void WriteIcon(string path)
            {
                int[] sizes = new int[] { 16, 32, 48, 64 };
                List<byte[]> payload = new List<byte[]>();
                for (int i = 0; i < sizes.Length; i++)
                {
                    int size = sizes[i];
                    using (Bitmap bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb))
                    {
                        using (Graphics g = Graphics.FromImage(bitmap))
                        {
                            g.SmoothingMode = SmoothingMode.AntiAlias;
                            g.Clear(Color.Transparent);
                            Thumb(g, size / 2f, size / 2f, size * 0.34f, 1f, 1f, 1f, -30f, 0f, 1f, 1f);
                        }
                        using (MemoryStream stream = new MemoryStream())
                        {
                            bitmap.Save(stream, ImageFormat.Png);
                            payload.Add(stream.ToArray());
                        }
                    }
                }

                using (FileStream file = new FileStream(path, FileMode.Create, FileAccess.Write))
                using (BinaryWriter writer = new BinaryWriter(file))
                {
                    writer.Write((ushort)0);
                    writer.Write((ushort)1);
                    writer.Write((ushort)sizes.Length);
                    int offset = 6 + 16 * sizes.Length;
                    for (int i = 0; i < sizes.Length; i++)
                    {
                        writer.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                        writer.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                        writer.Write((byte)0);
                        writer.Write((byte)0);
                        writer.Write((ushort)1);
                        writer.Write((ushort)32);
                        writer.Write(payload[i].Length);
                        writer.Write(offset);
                        offset += payload[i].Length;
                    }
                    for (int i = 0; i < payload.Count; i++) writer.Write(payload[i]);
                }
            }
        }

        // ---- 图片解码 ----------------------------------------------------------

        // PNG 走 GDI+；WebP 只有 WIC（Windows 自带解码器）认识，用反射挂上去，避免编译期依赖 WPF。
        internal static Image LoadImage(string path)
        {
            try
            {
                using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (Image source = Image.FromStream(stream, true, true))
                    return new Bitmap(source);
            }
            catch (Exception ex) { Trace.Log("gdi load failed " + Path.GetFileName(path) + ": " + ex.GetType().Name); }
            return LoadViaWic(path);
        }

        static Image LoadViaWic(string path)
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
                        return new Bitmap(decoded);
                }
            }
            catch (Exception ex)
            {
                Trace.Log("wic load failed " + Path.GetFileName(path) + ": " +
                          (ex.InnerException != null ? ex.InnerException.GetType().Name : ex.GetType().Name));
            }
            return null;
        }
    }
}
