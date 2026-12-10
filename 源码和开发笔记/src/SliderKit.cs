// 滑条公式：给左 / 宽 / 顶（dip）和靠近程度，算出槽、滑块、齿轮半径与值↔坐标换算。

using System;
using System.Drawing;

namespace ScreenDimmer
{
    // 设置里所有滑条的“公式”。控制面板、自定义滑块窗用的是同一份：
    // 只要给「左 / 宽 / 顶（dip）+ 靠近程度」，槽的位置、厚度、滑块半径、
    // 值↔坐标换算和画法就都算出来了。
    //
    // 几何约定（全部按 dip 传，函数里再乘缩放）：
    //   宽 WidthDip     —— 整条槽的长度，含两端半圆（调用方给的是版面宽度）
    //   高 ThicknessDip —— 静息厚度，也是两端半圆的直径
    //   带 BandDip      —— 高光/阴影那一条的厚度：滑块顶部高光 + 底部阴影，
    //                      槽顶阴影 + 槽底高光，都由它决定
    // 齿轮外接半径是加性的：静息 = 端头半径 + GearPadDip；靠近滑条 +GearStepDip，
    // 再贴住齿轮又 +GearStepDip。靠近时槽本身只按 NearGrow 微微增厚，齿轮不再跟着翻倍。
    internal struct SliderKit
    {
        internal const float ThicknessDip = 16.8f;   // 静息厚度 = 半圆直径（dip）
        // 设置面板那两条：静息厚度再多 2 个物理像素（125% 缩放下 = 1.6dip，
        // 16.8 -> 18.4，实画 21px -> 23px）。只加静息高度，靠近的 +15% 照旧，
        // 所以靠近后 21->24.2px 变成 23->26.5px。
        internal const float PanelThicknessDip = 18.4f;
        internal const float BandDip = 3.5f;         // 高光/阴影带宽（dip）
        internal const float NearGrow = 0.15f;       // 靠近滑条：厚度/轮体 +15%
        internal const float HotGrow = 0.15f;        // 靠近齿轮：齿轮再 +15%
        internal const float NearPx = 12f;           // 指针离槽多近算“靠近”
        // 齿轮在端头半圆之外多出来的量（dip）：3.6dip = 125% 下 4.5px。
        // 三条滑条共用这一份，所以面板 11.5+4.5=16px、弹窗/其他设置 10.5+4.5=15px。
        internal const float GearPadDip = 3.6f;
        // 一次放大 / 二次放大的增量（dip）：1.2dip = 125% 下 1.5px。
        internal const float GearStepDip = 1.2f;

        internal RectangleF Track;   // 槽（含上下厚度弹动）
        internal float Radius;       // 齿轮“去齿”半径 = 当前厚度的一半 = 端头半圆半径
        internal float RadiusRest;   // 静息厚度的一半：两端圆心的位置由它定
        internal float Band;         // 高光/阴影带厚度（px）
        internal float Height;       // 当前厚度（含弹动，px）

        // 两端半圆的圆心：静息布局定下来以后就钉死，靠近时只长半径，不往里缩。
        // 槽的左右外侧 = 圆心 ∓ 当前半径，所以靠近时槽会往两边各鼓出 (R-R0)，
        // 但两个圆心之间的距离（也就是滑块的有效行程）永远不变。
        static RectangleF Groove(float capLeft, float capRight, float cy, float radius, float height)
        {
            return new RectangleF(capLeft - radius, cy - height * 0.5f,
                (capRight - capLeft) + radius * 2f, height);
        }

        // 厚度只保留一位小数：0.1px 以下的小数对 1x/1.25x 的屏没有意义，
        // 顺手把浮点尾巴抹掉，也让 RectangleF 的缓存比较更稳。
        static float Round1(float v)
        {
            return (float)Math.Round(v * 10.0) * 0.1f;
        }

        // f = 当前缩放（125% 时 1.25）；grow = 0 静息 .. 1 满厚。
        // 中轴钉死在 (topDip + ThicknessDip/2)：厚度上下对称地长，圆心不平移。
        internal static SliderKit Make(float f, float leftDip, float widthDip, float topDip, float grow)
        {
            return Make(f, leftDip, widthDip, topDip, ThicknessDip, BandDip, grow);
        }

        internal static SliderKit Make(float f, float leftDip, float widthDip, float topDip,
            float heightDip, float bandDip, float grow)
        {
            SliderKit kit;
            float g = Ease.Clamp01(grow);
            float rest = Round1(heightDip * f);
            kit.Height = Round1(heightDip * (1f + NearGrow * g) * f);
            kit.RadiusRest = rest * 0.5f;
            kit.Radius = kit.Height * 0.5f;
            kit.Band = Round1(bandDip * f);
            float cy = Round1((topDip + heightDip * 0.5f) * f);
            float capLeft = Round1(leftDip * f) + kit.RadiusRest;
            float capRight = Round1(leftDip * f) + Round1(widthDip * f) - kit.RadiusRest;
            kit.Track = Groove(capLeft, capRight, cy, kit.Radius, kit.Height);
            return kit;
        }

        // 同一个公式的像素版：直接给布局区（左/宽/顶已经乘过缩放），少一次换算。
        internal static SliderKit Make(RectangleF area, float grow, float f)
        {
            return Make(area, ThicknessDip, BandDip, grow, f);
        }

        internal static SliderKit Make(RectangleF area, float heightDip, float bandDip, float grow, float f)
        {
            SliderKit kit;
            float g = Ease.Clamp01(grow);
            float rest = Round1(heightDip * f);
            kit.Height = Round1(heightDip * (1f + NearGrow * g) * f);
            kit.RadiusRest = rest * 0.5f;
            kit.Radius = kit.Height * 0.5f;
            kit.Band = Round1(bandDip * f);
            float cy = Round1(area.Top + area.Height * 0.5f);
            kit.Track = Groove(area.Left + kit.RadiusRest, area.Right - kit.RadiusRest,
                cy, kit.Radius, kit.Height);
            return kit;
        }

        // 齿轮外接半径（含齿，px）。三档尺寸一个进位一个进位地加，不再乘百分比：
        //   静息       = 端头半径 + 3.6dip（125% 下 +4.5px）
        //   靠近滑条   = 静息 +1.2dip 半径（125% 下 +1.5px）
        //   再靠近齿轮 = 上一档 +1.2dip 半径（125% 下再 +1.5px）
        // 以前是 ×1.15、×1.15²，基础半径一大增量就跟着放大：面板那两根滑条
        // 基础差一点点，齿轮在靠近时就差出 2~3px，看着像“两个不是一套东西”。
        // 加性之后增量恒定，任何基础半径下两档都是 1.5px，几块钱同时靠近也一样大。
        internal float Gear(float grow, float hot)
        {
            float g = Ease.Clamp01(grow), h = Ease.Clamp01(hot);
            return GearBase + GearStepDip * UiScale.Factor * g + GearStepDip * UiScale.Factor * h;
        }

        // 静息下的齿轮外接半径：命中判定要用“最大那颗”，这里给的是没放大的基础值。
        // 端头半径 + 固定留白，而不是“端头半径 ÷ 齿根 + 1px”：后者会把齿根比例
        // (0.76) 也带进外径里，改齿形会把尺寸一起带跑。
        // 这里乘的是浮点 Factor 而不是 UiScale.Px()：Px 会四舍五入到整像素，
        // 3.6dip 在 125% 下会变成 4px 而不是 4.5px，齿轮直接小半像素。
        internal float GearBase
        {
            get { return RadiusRest + GearPadDip * UiScale.Factor; }
        }

        // 值 → 滑块圆心横坐标。和 Skin.Slider 里亮段圆头的圆心严格同一个点，
        // 所以齿轮滑块永远压在亮段头上，不会因为厚度弹动而错位。
        internal float X(float t)
        {
            return Track.Left + Radius + Math.Max(0f, Track.Width - Radius * 2f) * Ease.Clamp01(t);
        }

        internal float Y { get { return Track.Top + Track.Height * 0.5f; } }

        // 指针横坐标 → 0..1：两端各留一个滑块半径，拖到头正好是 0 / 1。
        internal float Value(Point p)
        {
            float span = Track.Width - Radius * 2f;
            return span > 0.5f ? Ease.Clamp01((p.X - Track.Left - Radius) / span) : 0f;
        }

        // 命中带：比槽本身四周各放宽一点，细的静息态也好点中。
        internal bool Near(Point p, float padX, float padY)
        {
            return p.X >= Track.Left - padX && p.X <= Track.Right + padX &&
                   p.Y >= Track.Top - padY && p.Y <= Track.Bottom + padY;
        }

        internal void Draw(Graphics g, float t, float alpha, Color tint)
        {
            Skin.Slider(g, Track, Radius, t, alpha, tint, Band);
        }

        // 和 ControlForm.ThumbAt 同一条公式（那边只是转发到这里）。
        internal static float ThumbAt(RectangleF track, float radius, float t)
        {
            return track.Left + radius + Math.Max(0f, track.Width - radius * 2f) * Ease.Clamp01(t);
        }
    }
}
