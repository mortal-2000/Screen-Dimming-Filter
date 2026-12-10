// 极简 SVG 光栅化：只依赖 GDI+，覆盖图标常用的静态子集。

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Xml;
namespace ScreenDimmer {
    // 极简 SVG 光栅化器：只依赖 GDI+，覆盖图标常见的静态子集。
    // 为什么入口吞掉所有异常：SVG 坏掉最多图标空白，不能把宿主进程带崩。
    internal static class SvgArt {
        internal static Bitmap Render(string path, int maxPx) {
            try { return RenderCore(path, maxPx); }
            catch { return null; }
        }
        private static Bitmap RenderCore(string path, int maxPx) {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            if (maxPx <= 0) maxPx = 72; // 0/-1 时给个安全边长，避免比例变成 0/NaN
            XmlDocument doc = new XmlDocument();
            XmlReaderSettings settings = new XmlReaderSettings();
            settings.DtdProcessing = DtdProcessing.Prohibit;
            settings.XmlResolver = null;
            settings.IgnoreComments = true;
            using (XmlReader reader = XmlReader.Create(path, settings)) doc.Load(reader);
            XmlElement root = doc.DocumentElement;
            if (root == null || root.LocalName.ToLowerInvariant() != "svg") return null;
            double vbX, vbY, vbW, vbH;
            ReadViewBox(root, out vbX, out vbY, out vbW, out vbH);
            double scale = (double)maxPx / Math.Max(vbW, vbH);
            int cw = Math.Max(1, (int)Math.Ceiling(vbW * scale));
            int ch = Math.Max(1, (int)Math.Ceiling(vbH * scale));
            Bitmap bmp = new Bitmap(cw, ch, PixelFormat.Format32bppPArgb);
            try {
                int drawn = 0;
                using (Graphics g = Graphics.FromImage(bmp)) {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    // GDI+ 默认 Prepend：先 Scale 再 Translate，世界变换等价于 (p - viewBox 原点) * scale
                    g.ScaleTransform((float)scale, (float)scale);
                    g.TranslateTransform((float)-vbX, (float)-vbY);
                    SvgStyle rootStyle = new SvgStyle();
                    ApplyStyle(root, rootStyle);
                    if (rootStyle.Display) {
                        SvgMatrix rootMatrix = SvgMatrix.Identity;
                        SvgMatrix t;
                        if (TryParseTransform(root.GetAttribute("transform"), out t)) rootMatrix = t;
                        for (XmlNode n = root.FirstChild; n != null; n = n.NextSibling) {
                            XmlElement child = n as XmlElement;
                            if (child != null) DrawElement(child, rootStyle, rootMatrix, g, ref drawn);
                        }
                    }
                }
                if (drawn == 0) { bmp.Dispose(); return null; }
                return bmp;
            }
            catch { bmp.Dispose(); throw; }
        }
        private static void ReadViewBox(XmlElement root, out double x, out double y, out double w, out double h) {
            x = 0; y = 0; w = 300; h = 150;
            string vb = root.GetAttribute("viewBox");
            if (!string.IsNullOrEmpty(vb)) {
                double[] nums = ParseNumberList(vb);
                if (nums != null && nums.Length >= 4 && nums[2] > 0 && nums[3] > 0)
                { x = nums[0]; y = nums[1]; w = nums[2]; h = nums[3]; return; }
            }
            // 没有 viewBox 时用 width/height 建立用户坐标系；百分比按 100 处理
            double ww = ParseLength(root.GetAttribute("width"), 300);
            double hh = ParseLength(root.GetAttribute("height"), 150);
            w = ww > 0 ? ww : 300;
            h = hh > 0 ? hh : 150;
        }
        private static void DrawElement(XmlElement el, SvgStyle parentStyle, SvgMatrix parentMatrix, Graphics g, ref int drawn) {
            string name = el.LocalName.ToLowerInvariant();
            // defs/元信息/资源元素不直接绘制；未知元素按 <g> 处理，继续画子节点
            if (name == "defs" || name == "title" || name == "desc" || name == "metadata" || name == "style" ||
                name == "clippath" || name == "mask" || name == "symbol" || name == "pattern" || name == "filter" ||
                name.EndsWith("gradient", StringComparison.Ordinal)) return;
            SvgStyle style = parentStyle.Clone();
            ApplyStyle(el, style);
            if (!style.Display) return; // display:none 抑制整棵子树
            SvgMatrix matrix = parentMatrix;
            SvgMatrix local;
            if (TryParseTransform(el.GetAttribute("transform"), out local)) matrix = parentMatrix.Multiply(local);
            if (IsShape(name)) { RenderShape(el, name, style, matrix, g, ref drawn); return; }
            for (XmlNode n = el.FirstChild; n != null; n = n.NextSibling) {
                XmlElement child = n as XmlElement;
                if (child != null) DrawElement(child, style, matrix, g, ref drawn);
            }
        }
        private static bool IsShape(string name) {
            return name == "path" || name == "rect" || name == "circle" || name == "ellipse" ||
                   name == "line" || name == "polyline" || name == "polygon";
        }
        private static void RenderShape(XmlElement el, string name, SvgStyle s, SvgMatrix m, Graphics g, ref int drawn) {
            if (!s.Visible) return;
            double alpha = s.Opacity;
            Color fill = Alpha(s.Fill, s.FillOpacity * alpha);
            Color stroke = Alpha(s.Stroke, s.StrokeOpacity * alpha);
            bool doFill = fill.A > 0;
            bool doStroke = stroke.A > 0 && s.StrokeWidth > 0;
            if (!doFill && !doStroke) return;
            GraphicsPath src = null, dst = null;
            try {
                src = BuildShapePath(el, name);
                if (src == null || src.PointCount == 0) return;
                // 按需求用 Matrix.TransformPoints 把局部路径点（含贝塞尔控制点）送进设备空间
                PointF[] pts = src.PathPoints;
                using (Matrix gm = m.ToGdiMatrix()) gm.TransformPoints(pts);
                dst = new GraphicsPath(pts, src.PathTypes);
                dst.FillMode = s.FillMode;
                if (doFill) using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, dst);
                if (doStroke) using (Pen p = CreatePen(s, stroke)) g.DrawPath(p, dst);
                drawn++;
            }
            catch { } // 单个图元的极端坐标/坏路径只跳过它自己
            finally {
                if (dst != null) dst.Dispose();
                if (src != null) src.Dispose();
            }
        }
        private static Pen CreatePen(SvgStyle s, Color color) {
            Pen pen = new Pen(color, (float)Math.Max(0.01, s.StrokeWidth));
            pen.LineJoin = s.Join;
            pen.StartCap = s.Cap;
            pen.EndCap = s.Cap;
            // DashCap 没有 Square；方头端点的虚线帽只能用 Flat，形状差异可忽略
            pen.DashCap = s.Cap == LineCap.Round ? DashCap.Round : DashCap.Flat;
            pen.MiterLimit = 4f;
            if (s.DashArray != null && s.DashArray.Length > 0 && s.StrokeWidth > 0) {
                try {
                    double[] d = s.DashArray;
                    int n = d.Length;
                    if ((n & 1) == 1) n *= 2; // 奇数个 dash 值按 SVG 规范重复一遍
                    float[] pat = new float[n];
                    for (int i = 0; i < n; i++) pat[i] = (float)(d[i % d.Length] / s.StrokeWidth);
                    pen.DashStyle = DashStyle.Custom;
                    pen.DashPattern = pat;
                }
                catch { pen.DashStyle = DashStyle.Solid; } // 非法 dasharray 退化成实线，不能崩
            }
            return pen;
        }
        private static GraphicsPath BuildShapePath(XmlElement el, string name) {
            if (name == "path") {
                string d = el.GetAttribute("d");
                return string.IsNullOrEmpty(d) ? null : BuildPath(d);
            }
            if (name == "rect") {
                double x = ParseLength(el.GetAttribute("x"), 0), y = ParseLength(el.GetAttribute("y"), 0);
                double w = ParseLength(el.GetAttribute("width"), 0), h = ParseLength(el.GetAttribute("height"), 0);
                if (w <= 0 || h <= 0) return null;
                double rx = ParseLength(el.GetAttribute("rx"), -1), ry = ParseLength(el.GetAttribute("ry"), -1);
                if (rx < 0 && ry < 0) { rx = 0; ry = 0; }
                else if (rx < 0) rx = ry;
                else if (ry < 0) ry = rx;
                rx = Math.Min(Math.Abs(rx), w / 2); ry = Math.Min(Math.Abs(ry), h / 2);
                return BuildRect(x, y, w, h, rx, ry);
            }
            if (name == "circle" || name == "ellipse") {
                double cx = ParseLength(el.GetAttribute("cx"), 0), cy = ParseLength(el.GetAttribute("cy"), 0);
                double rx = name == "circle" ? ParseLength(el.GetAttribute("r"), 0) : ParseLength(el.GetAttribute("rx"), 0);
                double ry = name == "circle" ? rx : ParseLength(el.GetAttribute("ry"), 0);
                if (rx <= 0 || ry <= 0) return null;
                GraphicsPath p = new GraphicsPath();
                p.AddEllipse((float)(cx - rx), (float)(cy - ry), (float)(rx * 2), (float)(ry * 2));
                return p;
            }
            if (name == "line") {
                GraphicsPath p = new GraphicsPath();
                p.AddLine((float)ParseLength(el.GetAttribute("x1"), 0), (float)ParseLength(el.GetAttribute("y1"), 0),
                          (float)ParseLength(el.GetAttribute("x2"), 0), (float)ParseLength(el.GetAttribute("y2"), 0));
                return p;
            }
            double[] pts = ParseNumberList(el.GetAttribute("points"));
            if (pts == null || pts.Length < 4 || (pts.Length & 1) != 0) return null;
            GraphicsPath poly = new GraphicsPath();
            poly.AddLine((float)pts[0], (float)pts[1], (float)pts[2], (float)pts[3]);
            for (int i = 2; i < pts.Length / 2; i++)
                poly.AddLine((float)pts[(i - 1) * 2], (float)pts[(i - 1) * 2 + 1], (float)pts[i * 2], (float)pts[i * 2 + 1]);
            if (name == "polygon") poly.CloseFigure();
            return poly;
        }
        private static GraphicsPath BuildRect(double x, double y, double w, double h, double rx, double ry) {
            GraphicsPath p = new GraphicsPath();
            if (rx <= 0 || ry <= 0) {
                p.AddRectangle(new RectangleF((float)x, (float)y, (float)w, (float)h));
                return p;
            }
            p.StartFigure();
            p.AddLine((float)(x + rx), (float)y, (float)(x + w - rx), (float)y);
            AddArcSegment(p, x + w - rx, y, rx, ry, 0, false, true, x + w, y + ry);
            p.AddLine((float)(x + w), (float)(y + ry), (float)(x + w), (float)(y + h - ry));
            AddArcSegment(p, x + w, y + h - ry, rx, ry, 0, false, true, x + w - rx, y + h);
            p.AddLine((float)(x + w - rx), (float)(y + h), (float)(x + rx), (float)(y + h));
            AddArcSegment(p, x + rx, y + h, rx, ry, 0, false, true, x, y + h - ry);
            p.AddLine((float)x, (float)(y + h - ry), (float)x, (float)(y + ry));
            AddArcSegment(p, x, y + ry, rx, ry, 0, false, true, x + rx, y);
            p.CloseFigure();
            return p;
        }
        // SVG 的 endpoint 圆弧先按 F.6.5 换成圆心参数，再以 <=90 度的分段三次贝塞尔逼近
        private static void AddArcSegment(GraphicsPath p, double x1, double y1, double rx, double ry,
            double rot, bool large, bool sweep, double x2, double y2) {
            if (rx == 0 || ry == 0) { p.AddLine((float)x1, (float)y1, (float)x2, (float)y2); return; }
            rx = Math.Abs(rx); ry = Math.Abs(ry);
            double phi = rot * Math.PI / 180, cs = Math.Cos(phi), sn = Math.Sin(phi);
            double dx = (x1 - x2) / 2, dy = (y1 - y2) / 2;
            double x1p = cs * dx + sn * dy, y1p = -sn * dx + cs * dy;
            double lam = x1p * x1p / (rx * rx) + y1p * y1p / (ry * ry);
            if (lam > 1) { double k = Math.Sqrt(lam); rx *= k; ry *= k; }
            double rx2 = rx * rx, ry2 = ry * ry;
            double den = rx2 * y1p * y1p + ry2 * x1p * x1p;
            double num = rx2 * ry2 - den;
            double coef = den > 0 ? Math.Sqrt(Math.Max(0, num / den)) : 0;
            if (large == sweep) coef = -coef;
            double cxp = coef * rx * y1p / ry, cyp = -coef * ry * x1p / rx;
            double cx = cs * cxp - sn * cyp + (x1 + x2) / 2, cy = sn * cxp + cs * cyp + (y1 + y2) / 2;
            double ux = (x1p - cxp) / rx, uy = (y1p - cyp) / ry;
            double vx = (-x1p - cxp) / rx, vy = (-y1p - cyp) / ry;
            double a1 = VectorAngle(1, 0, ux, uy), da = VectorAngle(ux, uy, vx, vy);
            if (!sweep && da > 0) da -= 2 * Math.PI;
            else if (sweep && da < 0) da += 2 * Math.PI;
            int seg = Math.Max(1, (int)Math.Ceiling(Math.Abs(da) / (Math.PI / 2)));
            double step = da / seg, th = a1;
            for (int i = 0; i < seg; i++) {
                double th2 = th + step;
                double c1 = Math.Cos(th), s1 = Math.Sin(th), c2 = Math.Cos(th2), s2 = Math.Sin(th2);
                double p1x = cx + rx * c1 * cs - ry * s1 * sn, p1y = cy + rx * c1 * sn + ry * s1 * cs;
                double p2x = cx + rx * c2 * cs - ry * s2 * sn, p2y = cy + rx * c2 * sn + ry * s2 * cs;
                double k = 4.0 / 3.0 * Math.Tan(step / 4);
                double d1x = -rx * s1 * cs - ry * c1 * sn, d1y = -rx * s1 * sn + ry * c1 * cs;
                double d2x = -rx * s2 * cs - ry * c2 * sn, d2y = -rx * s2 * sn + ry * c2 * cs;
                p.AddBezier((float)p1x, (float)p1y, (float)(p1x + k * d1x), (float)(p1y + k * d1y),
                    (float)(p2x - k * d2x), (float)(p2y - k * d2y), (float)p2x, (float)p2y);
                th = th2;
            }
        }
        private static double VectorAngle(double ux, double uy, double vx, double vy) {
            double dot = ux * vx + uy * vy;
            double len = Math.Sqrt((ux * ux + uy * uy) * (vx * vx + vy * vy));
            if (len <= 0) return 0;
            double c = dot / len;
            if (c > 1) c = 1; else if (c < -1) c = -1;
            double a = Math.Acos(c);
            return ux * vy - uy * vx < 0 ? -a : a;
        }
        private static GraphicsPath BuildPath(string d) {
            GraphicsPath path = new GraphicsPath();
            try {
                PathReader r = new PathReader(d);
                double cx = 0, cy = 0, sx = 0, sy = 0, cbx = 0, cby = 0, qbx = 0, qby = 0;
                char prev = '\0';
                bool open = false, hasPoint = false;
                while (!r.AtEnd) {
                    char cmd;
                    if (!r.TryCommand(out cmd)) throw new FormatException("d: command");
                    char lc = char.ToLowerInvariant(cmd);
                    bool abs = char.IsUpper(cmd);
                    if (lc == 'z') {
                        if (open && hasPoint) path.CloseFigure();
                        open = false; hasPoint = false; cx = sx; cy = sy; prev = 'z';
                        continue;
                    }
                    int k = 0;
                    while (k == 0 || r.NextIsNumber()) {
                        switch (lc) {
                            case 'm': {
                                    double nx = r.ReadNumber(), ny = r.ReadNumber();
                                    if (!abs) { nx += cx; ny += cy; }
                                    if (k == 0) { path.StartFigure(); open = true; hasPoint = false; sx = nx; sy = ny; prev = 'm'; }
                                    else { EnsureFigure(path, ref open); path.AddLine((float)cx, (float)cy, (float)nx, (float)ny); hasPoint = true; prev = 'l'; }
                                    cx = nx; cy = ny;
                                    break;
                                }
                            case 'l': {
                                    double nx = r.ReadNumber(), ny = r.ReadNumber();
                                    if (!abs) { nx += cx; ny += cy; }
                                    EnsureFigure(path, ref open);
                                    path.AddLine((float)cx, (float)cy, (float)nx, (float)ny);
                                    cx = nx; cy = ny; hasPoint = true; prev = 'l';
                                    break;
                                }
                            case 'h': {
                                    double nx = r.ReadNumber();
                                    if (!abs) nx += cx;
                                    EnsureFigure(path, ref open);
                                    path.AddLine((float)cx, (float)cy, (float)nx, (float)cy);
                                    cx = nx; hasPoint = true; prev = 'h';
                                    break;
                                }
                            case 'v': {
                                    double ny = r.ReadNumber();
                                    if (!abs) ny += cy;
                                    EnsureFigure(path, ref open);
                                    path.AddLine((float)cx, (float)cy, (float)cx, (float)ny);
                                    cy = ny; hasPoint = true; prev = 'v';
                                    break;
                                }
                            case 'c': {
                                    double c1x = r.ReadNumber(), c1y = r.ReadNumber();
                                    double c2x = r.ReadNumber(), c2y = r.ReadNumber();
                                    double nx = r.ReadNumber(), ny = r.ReadNumber();
                                    if (!abs) { c1x += cx; c1y += cy; c2x += cx; c2y += cy; nx += cx; ny += cy; }
                                    EnsureFigure(path, ref open);
                                    path.AddBezier((float)cx, (float)cy, (float)c1x, (float)c1y, (float)c2x, (float)c2y, (float)nx, (float)ny);
                                    cbx = c2x; cby = c2y; cx = nx; cy = ny; hasPoint = true; prev = 'c';
                                    break;
                                }
                            case 's': {
                                    double c2x = r.ReadNumber(), c2y = r.ReadNumber();
                                    double nx = r.ReadNumber(), ny = r.ReadNumber();
                                    if (!abs) { c2x += cx; c2y += cy; nx += cx; ny += cy; }
                                    double c1x = (prev == 'c' || prev == 's') ? 2 * cx - cbx : cx;
                                    double c1y = (prev == 'c' || prev == 's') ? 2 * cy - cby : cy;
                                    EnsureFigure(path, ref open);
                                    path.AddBezier((float)cx, (float)cy, (float)c1x, (float)c1y, (float)c2x, (float)c2y, (float)nx, (float)ny);
                                    cbx = c2x; cby = c2y; cx = nx; cy = ny; hasPoint = true; prev = 's';
                                    break;
                                }
                            case 'q': {
                                    double qx = r.ReadNumber(), qy = r.ReadNumber();
                                    double nx = r.ReadNumber(), ny = r.ReadNumber();
                                    if (!abs) { qx += cx; qy += cy; nx += cx; ny += cy; }
                                    EnsureFigure(path, ref open);
                                    AddQuadratic(path, cx, cy, qx, qy, nx, ny);
                                    qbx = qx; qby = qy; cx = nx; cy = ny; hasPoint = true; prev = 'q';
                                    break;
                                }
                            case 't': {
                                    double nx = r.ReadNumber(), ny = r.ReadNumber();
                                    if (!abs) { nx += cx; ny += cy; }
                                    double qx = (prev == 'q' || prev == 't') ? 2 * cx - qbx : cx;
                                    double qy = (prev == 'q' || prev == 't') ? 2 * cy - qby : cy;
                                    EnsureFigure(path, ref open);
                                    AddQuadratic(path, cx, cy, qx, qy, nx, ny);
                                    qbx = qx; qby = qy; cx = nx; cy = ny; hasPoint = true; prev = 't';
                                    break;
                                }
                            case 'a': {
                                    double arx = r.ReadNumber(), ary = r.ReadNumber(), rot = r.ReadNumber();
                                    bool large = r.ReadFlag(), sweep = r.ReadFlag();
                                    double nx = r.ReadNumber(), ny = r.ReadNumber();
                                    if (!abs) { nx += cx; ny += cy; }
                                    EnsureFigure(path, ref open);
                                    AddArcSegment(path, cx, cy, arx, ary, rot, large, sweep, nx, ny);
                                    cx = nx; cy = ny; hasPoint = true; prev = 'a';
                                    break;
                                }
                            default:
                                throw new FormatException("d: unsupported command");
                        }
                        k++;
                    }
                }
                return path;
            }
            catch { path.Dispose(); throw; }
        }
        private static void EnsureFigure(GraphicsPath path, ref bool open) {
            if (!open) { path.StartFigure(); open = true; }
        }
        private static void AddQuadratic(GraphicsPath path, double x0, double y0, double qx, double qy, double x1, double y1) {
            // 二次贝塞尔升阶为三次，控制点按 2/3 规则换算，交给 GDI+ 统一处理
            double c1x = x0 + 2.0 / 3.0 * (qx - x0), c1y = y0 + 2.0 / 3.0 * (qy - y0);
            double c2x = x1 + 2.0 / 3.0 * (qx - x1), c2y = y1 + 2.0 / 3.0 * (qy - y1);
            path.AddBezier((float)x0, (float)y0, (float)c1x, (float)c1y, (float)c2x, (float)c2y, (float)x1, (float)y1);
        }
        private sealed class PathReader {
            private readonly string _s;
            private int _i;
            public PathReader(string s) { _s = s ?? string.Empty; }
            public bool AtEnd { get { Skip(); return _i >= _s.Length; } }
            public bool TryCommand(out char cmd) {
                Skip(); cmd = '\0';
                if (_i >= _s.Length || !char.IsLetter(_s[_i])) return false;
                cmd = _s[_i++];
                return true;
            }
            public bool NextIsNumber() {
                Skip();
                if (_i >= _s.Length) return false;
                char c = _s[_i];
                return (c >= '0' && c <= '9') || c == '-' || c == '+' || c == '.';
            }
            public double ReadNumber() {
                Skip(); double v;
                if (!TryReadNumber(_s, ref _i, out v)) throw new FormatException("d: number");
                return v;
            }
            public bool ReadFlag() {
                Skip();
                if (_i < _s.Length && _s[_i] == '0') { _i++; return false; }
                if (_i < _s.Length && _s[_i] == '1') { _i++; return true; }
                throw new FormatException("d: arc flag");
            }
            private void Skip() {
                while (_i < _s.Length && (char.IsWhiteSpace(_s[_i]) || _s[_i] == ',')) _i++;
            }
        }
        private static void ApplyStyle(XmlElement el, SvgStyle s) {
            Dictionary<string, string> css = ParseInlineStyle(el.GetAttribute("style"));
            string v;
            double o;
            v = Prop(el, css, "opacity");
            if (v != null && TryParseOpacity(v, out o)) s.Opacity *= o;
            v = Prop(el, css, "display");
            if (v != null) s.Display = !IsKeyword(v, "none");
            v = Prop(el, css, "visibility");
            if (v != null) s.Visible = !(IsKeyword(v, "hidden") || IsKeyword(v, "collapse"));
            v = Prop(el, css, "fill");
            if (v != null && !IsKeyword(v, "inherit")) { Color c; if (TryParseColor(v, out c)) s.Fill = c; }
            v = Prop(el, css, "fill-opacity");
            if (v != null && TryParseOpacity(v, out o)) s.FillOpacity = o;
            v = Prop(el, css, "fill-rule");
            if (v != null) s.FillMode = IsKeyword(v, "evenodd") ? FillMode.Alternate : FillMode.Winding;
            v = Prop(el, css, "stroke");
            if (v != null && !IsKeyword(v, "inherit")) { Color c; if (TryParseColor(v, out c)) s.Stroke = c; }
            v = Prop(el, css, "stroke-width");
            if (v != null) { double w = ParseLength(v, -1); if (w >= 0) s.StrokeWidth = w; }
            v = Prop(el, css, "stroke-opacity");
            if (v != null && TryParseOpacity(v, out o)) s.StrokeOpacity = o;
            v = Prop(el, css, "stroke-linecap");
            if (v != null) {
                if (IsKeyword(v, "round")) s.Cap = LineCap.Round;
                else if (IsKeyword(v, "square")) s.Cap = LineCap.Square;
                else if (IsKeyword(v, "butt")) s.Cap = LineCap.Flat;
            }
            v = Prop(el, css, "stroke-linejoin");
            if (v != null) {
                if (IsKeyword(v, "round")) s.Join = LineJoin.Round;
                else if (IsKeyword(v, "bevel")) s.Join = LineJoin.Bevel;
                else if (IsKeyword(v, "miter")) s.Join = LineJoin.Miter;
            }
            v = Prop(el, css, "stroke-dasharray");
            if (v != null) ApplyDashArray(v, s);
        }
        private static string Prop(XmlElement el, Dictionary<string, string> css, string name) {
            string v;
            if (css != null && css.TryGetValue(name, out v)) return v; // style 优先于同名属性
            string a = el.GetAttribute(name);
            return a.Length > 0 ? a : null;
        }
        private static Dictionary<string, string> ParseInlineStyle(string text) {
            if (string.IsNullOrEmpty(text)) return null;
            Dictionary<string, string> d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string[] parts = text.Split(';');
            for (int i = 0; i < parts.Length; i++) {
                int colon = parts[i].IndexOf(':');
                if (colon <= 0) continue;
                string key = parts[i].Substring(0, colon).Trim();
                string val = parts[i].Substring(colon + 1).Trim();
                if (key.Length > 0 && val.Length > 0) d[key] = val;
            }
            return d;
        }
        private static void ApplyDashArray(string text, SvgStyle s) {
            if (IsKeyword(text, "none")) { s.DashArray = null; return; }
            double[] nums = ParseNumberList(text);
            if (nums == null || nums.Length == 0) return;
            double sum = 0;
            for (int i = 0; i < nums.Length; i++) {
                if (nums[i] < 0 || double.IsNaN(nums[i])) return;
                sum += nums[i];
            }
            if (sum > 0) s.DashArray = nums;
        }
        private sealed class SvgStyle {
            public Color Fill = Color.Black;
            public Color Stroke = Color.Empty;
            public double FillOpacity = 1, StrokeOpacity = 1, StrokeWidth = 1, Opacity = 1;
            public FillMode FillMode = FillMode.Winding;
            public LineCap Cap = LineCap.Flat;
            public LineJoin Join = LineJoin.Miter;
            public bool Display = true, Visible = true;
            public double[] DashArray;
            public SvgStyle Clone() { return (SvgStyle)MemberwiseClone(); }
        }
        private struct SvgMatrix {
            public double A, B, C, D, E, F;
            public static SvgMatrix Identity { get { SvgMatrix m = new SvgMatrix(); m.A = 1; m.D = 1; return m; } }
            public static SvgMatrix Translate(double x, double y) { SvgMatrix m = Identity; m.E = x; m.F = y; return m; }
            public static SvgMatrix Scale(double x, double y) { SvgMatrix m = new SvgMatrix(); m.A = x; m.D = y; return m; }
            public static SvgMatrix Rotate(double deg) {
                double r = deg * Math.PI / 180;
                SvgMatrix m = new SvgMatrix();
                m.A = Math.Cos(r); m.B = Math.Sin(r); m.C = -m.B; m.D = m.A;
                return m;
            }
            // this ∘ m：列向量约定下先应用 m，再应用 this
            public SvgMatrix Multiply(SvgMatrix m) {
                SvgMatrix r = new SvgMatrix();
                r.A = A * m.A + C * m.B; r.B = B * m.A + D * m.B;
                r.C = A * m.C + C * m.D; r.D = B * m.C + D * m.D;
                r.E = A * m.E + C * m.F + E; r.F = B * m.E + D * m.F + F;
                return r;
            }
            public Matrix ToGdiMatrix() { return new Matrix((float)A, (float)B, (float)C, (float)D, (float)E, (float)F); }
        }
        private static bool TryParseTransform(string text, out SvgMatrix m) {
            m = SvgMatrix.Identity;
            if (string.IsNullOrEmpty(text)) return false;
            int i = 0, n = 0;
            while (i < text.Length) {
                SkipSeparators(text, ref i);
                if (i >= text.Length) break;
                int start = i;
                while (i < text.Length && char.IsLetter(text[i])) i++;
                if (i == start) return false;
                string name = text.Substring(start, i - start).ToLowerInvariant();
                SkipSeparators(text, ref i);
                if (i >= text.Length || text[i] != '(') return false;
                int close = text.IndexOf(')', i + 1);
                if (close < 0) return false;
                double[] args = ParseNumberList(text.Substring(i + 1, close - i - 1));
                if (args == null) return false;
                SvgMatrix one;
                if (!BuildTransform(name, args, out one)) return false;
                m = m.Multiply(one); // A B 表示 A∘B，依次右乘
                n++;
                i = close + 1;
            }
            return n > 0;
        }
        private static bool BuildTransform(string name, double[] a, out SvgMatrix m) {
            m = SvgMatrix.Identity;
            if (name == "translate" && (a.Length == 1 || a.Length == 2))
            { m = SvgMatrix.Translate(a[0], a.Length == 2 ? a[1] : 0); return true; }
            if (name == "scale" && (a.Length == 1 || a.Length == 2))
            { m = SvgMatrix.Scale(a[0], a.Length == 2 ? a[1] : a[0]); return true; }
            if (name == "rotate" && a.Length == 1) { m = SvgMatrix.Rotate(a[0]); return true; }
            if (name == "rotate" && a.Length == 3) {
                m = SvgMatrix.Translate(a[1], a[2]).Multiply(SvgMatrix.Rotate(a[0])).Multiply(SvgMatrix.Translate(-a[1], -a[2]));
                return true;
            }
            if (name == "matrix" && a.Length == 6) {
                m = new SvgMatrix();
                m.A = a[0]; m.B = a[1]; m.C = a[2]; m.D = a[3]; m.E = a[4]; m.F = a[5];
                return true;
            }
            return false;
        }
        private static void SkipSeparators(string s, ref int i) {
            while (i < s.Length && (char.IsWhiteSpace(s[i]) || s[i] == ',')) i++;
        }
        private static bool TryReadNumber(string s, ref int i, out double value) {
            value = 0;
            int start = i;
            if (i < s.Length && (s[i] == '+' || s[i] == '-')) i++;
            bool digits = false;
            while (i < s.Length && s[i] >= '0' && s[i] <= '9') { i++; digits = true; }
            if (i < s.Length && s[i] == '.') {
                i++;
                while (i < s.Length && s[i] >= '0' && s[i] <= '9') { i++; digits = true; }
            }
            if (!digits) { i = start; return false; }
            if (i < s.Length && (s[i] == 'e' || s[i] == 'E')) {
                int save = i;
                i++;
                if (i < s.Length && (s[i] == '+' || s[i] == '-')) i++;
                bool exp = false;
                while (i < s.Length && s[i] >= '0' && s[i] <= '9') { i++; exp = true; }
                if (!exp) i = save;
            }
            return double.TryParse(s.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }
        private static double[] ParseNumberList(string text) {
            if (string.IsNullOrEmpty(text)) return null;
            List<double> vals = new List<double>();
            int i = 0;
            while (i < text.Length) {
                SkipSeparators(text, ref i);
                if (i >= text.Length) break;
                double v;
                if (!TryReadNumber(text, ref i, out v)) return null;
                vals.Add(v);
            }
            return vals.Count > 0 ? vals.ToArray() : null;
        }
        private static double ParseLength(string text, double fallback) {
            if (string.IsNullOrEmpty(text)) return fallback;
            string t = text.Trim();
            if (t.EndsWith("px", StringComparison.OrdinalIgnoreCase)) t = t.Substring(0, t.Length - 2);
            else if (t.EndsWith("%", StringComparison.Ordinal)) t = t.Substring(0, t.Length - 1); // 百分比按 100 处理
            double v;
            return double.TryParse(t.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : fallback;
        }
        private static bool TryParseOpacity(string text, out double value) {
            value = 1;
            if (string.IsNullOrEmpty(text)) return false;
            string t = text.Trim();
            bool pct = t.EndsWith("%", StringComparison.Ordinal);
            if (pct) t = t.Substring(0, t.Length - 1).Trim();
            double v;
            if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return false;
            if (pct) v /= 100;
            value = v < 0 ? 0 : (v > 1 ? 1 : v);
            return true;
        }
        private static bool TryParseColor(string text, out Color color) {
            color = Color.Black; // 未知名字按规范回退黑色
            if (string.IsNullOrEmpty(text)) return false;
            string t = text.Trim().ToLowerInvariant();
            if (t.Length == 0) return false;
            if (t == "none") { color = Color.Empty; return true; }
            if (t == "transparent") { color = Color.Transparent; return true; }
            if (t[0] == '#') {
                string h = t.Substring(1);
                if (h.Length == 3) {
                    char[] e = new char[6];
                    for (int i = 0; i < 3; i++) { e[i * 2] = h[i]; e[i * 2 + 1] = h[i]; }
                    h = new string(e);
                }
                if (h.Length != 6) return true;
                int r, g, b;
                if (int.TryParse(h.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r) &&
                    int.TryParse(h.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g) &&
                    int.TryParse(h.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b))
                    color = Color.FromArgb(255, r, g, b);
                return true;
            }
            int op = t.IndexOf('(');
            if (op > 0 && t[t.Length - 1] == ')') {
                string fn = t.Substring(0, op).Trim();
                if (fn == "rgb" || fn == "rgba") {
                    string[] p = t.Substring(op + 1, t.Length - op - 2).Split(
                        new char[] { ',', ' ', '\t', '\r', '\n', '/' }, StringSplitOptions.RemoveEmptyEntries);
                    if (p.Length >= 3) {
                        double a = 1;
                        if (p.Length >= 4) TryParseOpacity(p[3], out a);
                        color = Color.FromArgb((int)Math.Round(a * 255), Channel(p[0]), Channel(p[1]), Channel(p[2]));
                        return true;
                    }
                }
            }
            int rgb;
            if (NamedColors.TryGetValue(t, out rgb))
                color = Color.FromArgb(255, (rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
            return true;
        }
        private static byte Channel(string s) {
            string t = s.Trim();
            double v;
            bool pct = t.EndsWith("%", StringComparison.Ordinal);
            if (pct) t = t.Substring(0, t.Length - 1);
            if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) v = 0;
            else if (pct) v = v * 255 / 100;
            if (v < 0) v = 0; else if (v > 255) v = 255;
            return (byte)Math.Round(v);
        }
        private static Color Alpha(Color c, double scale) {
            // opacity 的语义就是把 alpha 整体相乘；直接改 A 与 ColorMatrix 的 Matrix33 等价
            int a = (int)Math.Round(c.A * scale);
            if (a < 0) a = 0; else if (a > 255) a = 255;
            return Color.FromArgb(a, c.R, c.G, c.B);
        }
        private static bool IsKeyword(string text, string keyword) {
            return string.Equals(text.Trim(), keyword, StringComparison.OrdinalIgnoreCase);
        }
        private static readonly Dictionary<string, int> NamedColors = CreateNamedColors();
        private static Dictionary<string, int> CreateNamedColors() {
            string[] defs = { "black:000000", "white:FFFFFF", "red:FF0000", "green:008000", "blue:0000FF",
                "gray:808080", "grey:808080", "yellow:FFFF00", "orange:FFA500", "purple:800080",
                "cyan:00FFFF", "magenta:FF00FF", "pink:FFC0CB", "brown:A52A2A", "lime:00FF00",
                "navy:000080", "teal:008080", "olive:808000", "maroon:800000", "silver:C0C0C0",
                "aqua:00FFFF", "fuchsia:FF00FF", "gold:FFD700", "darkgray:A9A9A9", "lightgray:D3D3D3" };
            Dictionary<string, int> d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < defs.Length; i++) {
                int p = defs[i].IndexOf(':');
                d[defs[i].Substring(0, p)] = int.Parse(defs[i].Substring(p + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }
            return d;
        }
    }
}
