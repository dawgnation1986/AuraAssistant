using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AuraAssistant.Effects;

public enum GlassKind
{
    /// <summary>液态玻璃：强边缘折射、RGB 色散、流动棱镜高光与彩色光晕。</summary>
    Liquid = 0,
    /// <summary>毛玻璃：水感磨砂，内部强模糊，边缘柔和低折射。</summary>
    Frosted = 1,
}

/// <summary>
/// 小豆玻璃光学渲染器（CPU 快速路径，整块固定画布逐帧重绘）。
/// 画布固定为「最大展开面板 + 四周留边」尺寸（DIP 1:1，输出 696×188 级别），
/// 胶囊在本画布内任意位置/大小变化时只重算玻璃，不截屏、不重新分配位图，因此展开/收起动画可以稳定跑满帧。
/// 内部：把桌面背景做快速盒式模糊后与水感底色混合，alpha 接近 0.9，彻底避免背后文字透出；
/// 边缘：沿圆角 SDF 外法线采样外圈真实桌面，折射位移 18 DIP（液态）/ 5 DIP（毛玻璃），
///       R/B 通道分别向外/向内偏移形成色散；棱镜高光沿圆角随时间流动，外圈带彩色光晕。
/// 说明：WPF AllowsTransparency 分层窗口里 PixelShaderEffect 输入纹理恒为透明黑（已实测），
/// 所以这里不走 ShaderEffect；渲染使用缓存背景 + 无分配数组 + SDF 快路径。
/// </summary>
public sealed class LiquidGlassRenderer
{
    private int _w, _h;
    private int[] _src = Array.Empty<int>();
    private int[] _blur = Array.Empty<int>();
    private int[] _chR = Array.Empty<int>(), _chG = Array.Empty<int>(), _chB = Array.Empty<int>();
    private int[] _tmpR = Array.Empty<int>(), _tmpG = Array.Empty<int>(), _tmpB = Array.Empty<int>();
    private int[] _dst = Array.Empty<int>();
    private WriteableBitmap? _bmp;
    private bool _hasBackdrop;
    private int[] _blurLiquid = Array.Empty<int>();
    private int[] _blurFrosted = Array.Empty<int>();
    // 水感焦散：每帧只预算一维 sin 条带（O(w+h)），内部每个像素一次乘法即可得到流动的水下光纹
    private float[] _waveX = Array.Empty<float>(), _waveY = Array.Empty<float>(), _sweepX = Array.Empty<float>();

    public bool HasBackdrop => _hasBackdrop;
    public int Width => _w;
    public int Height => _h;

    /// <summary>喂入一张固定画布大小的桌面背景（DIP 1:1，已去除灵动岛自身与光晕）。</summary>
    public bool SetBackdrop(BitmapSource? source, int width, int height)
    {
        if (source == null || width < 8 || height < 8) return false;
        if (!ReferenceEquals(source, null) && (source.PixelWidth != width || source.PixelHeight != height))
        {
            // 尺寸不匹配时缩放一次，保证固定画布
            var scaled = new TransformedBitmap(source, new ScaleTransform((double)width / source.PixelWidth, (double)height / source.PixelHeight));
            source = scaled;
        }
        int need = width * height;
        EnsureBuffers(need);
        try
        {
            BitmapSource src = source!;
            if (src.Format != PixelFormats.Bgra32)
                src = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
            src.CopyPixels(_src, width * 4, 0);
            _w = width; _h = height;
            BuildBlurredSources();
            _hasBackdrop = true;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void EnsureBuffers(int need)
    {
        if (_src.Length < need)
        {
            _src = new int[need];
            _dst = new int[need];
            _blur = new int[need];
            _chR = new int[need]; _chG = new int[need]; _chB = new int[need];
            _tmpR = new int[need]; _tmpG = new int[need]; _tmpB = new int[need];
            _blurLiquid = new int[need]; _blurFrosted = new int[need];
        }
    }

    private void BuildBlurredSources()
    {
        int n = _w * _h;
        for (int i = 0; i < n; i++)
        {
            int p = _src[i];
            _chB[i] = p & 0xFF;
            _chG[i] = (p >> 8) & 0xFF;
            _chR[i] = (p >> 16) & 0xFF;
        }
        // 液态：水感强模糊（半径 10 两遍）；毛玻璃：更厚的磨砂（半径 16 两遍，再叠加一次半径 10）
        BoxBlurPass(10, twoPasses: true);
        PackBlur(_blurLiquid);

        BoxBlurPass(16, twoPasses: true);
        BoxBlurPass(10, twoPasses: false);
        PackBlur(_blurFrosted);
    }

    private void PackBlur(int[] target)
    {
        int n = _w * _h;
        for (int i = 0; i < n; i++)
        {
            int r = _chR[i]; if (r > 255) r = 255;
            int g = _chG[i]; if (g > 255) g = 255;
            int b = _chB[i]; if (b > 255) b = 255;
            target[i] = (0xFF << 24) | (r << 16) | (g << 8) | b;
        }
    }

    private void BoxBlurPass(int radius, bool twoPasses)
    {
        int passes = twoPasses ? 2 : 1;
        int r = Math.Max(1, radius);
        // 为避免超出 uint 累加上限，以 int 数组保存通道值，滑窗和最大 255*(2r+1) 很小
        for (int p = 0; p < passes; p++)
        {
            BlurHorizontal(_chR, _tmpR, r);
            BlurVertical(_tmpR, _chR, r);
            BlurHorizontal(_chG, _tmpG, r);
            BlurVertical(_tmpG, _chG, r);
            BlurHorizontal(_chB, _tmpB, r);
            BlurVertical(_tmpB, _chB, r);
        }
    }

    private void BlurHorizontal(int[] src, int[] dst, int r)
    {
        int w = _w, h = _h;
        int win = r * 2 + 1;
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            int sum = 0;
            for (int k = -r; k <= r; k++)
            {
                int xx = k < 0 ? 0 : (k >= w ? w - 1 : k);
                sum += src[row + xx];
            }
            for (int x = 0; x < w; x++)
            {
                dst[row + x] = sum / win;
                int addX = x + r + 1; if (addX >= w) addX = w - 1;
                int remX = x - r; if (remX < 0) remX = 0;
                sum += src[row + addX] - src[row + remX];
            }
        }
    }

    private void BlurVertical(int[] src, int[] dst, int r)
    {
        int w = _w, h = _h;
        int win = r * 2 + 1;
        for (int x = 0; x < w; x++)
        {
            int sum = 0;
            for (int k = -r; k <= r; k++)
            {
                int yy = k < 0 ? 0 : (k >= h ? h - 1 : k);
                sum += src[yy * w + x];
            }
            for (int y = 0; y < h; y++)
            {
                dst[y * w + x] = sum / win;
                int addY = y + r + 1; if (addY >= h) addY = h - 1;
                int remY = y - r; if (remY < 0) remY = 0;
                sum += src[addY * w + x] - src[remY * w + x];
            }
        }
    }

    private void EnsureTarget(int w, int h)
    {
        int need = w * h;
        if (_dst.Length < need) _dst = new int[need];
        if (_bmp == null || _bmp.PixelWidth != w || _bmp.PixelHeight != h)
            _bmp = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
    }

    /// <summary>在固定画布 (outW×outH) 上渲染一颗胶囊玻璃。</summary>
    public WriteableBitmap? Render(int outW, int outH, double pillX, double pillY, double pillW, double pillH,
        double radius, double time, GlassKind kind, bool expanded, Color tint)
    {
        if (outW < 8 || outH < 8) return null;
        EnsureTarget(outW, outH);
        var dst = _dst;
        var bmp = _bmp!;
        if (!_hasBackdrop || _w != outW || _h != outH)
        {
            Array.Clear(dst, 0, outW * outH);
            bmp.WritePixels(new Int32Rect(0, 0, outW, outH), dst, outW * 4, 0);
            return bmp;
        }

        Array.Clear(dst, 0, outW * outH);

        bool liquid = kind == GlassKind.Liquid;
        float pw = (float)pillW, ph = (float)pillH;
        if (pw < 8 || ph < 8) { bmp.WritePixels(new Int32Rect(0, 0, outW, outH), dst, outW * 4, 0); return bmp; }

        float cx0 = (float)pillX + pw * 0.5f;
        float cy0 = (float)pillY + ph * 0.5f;
        float halfW = pw * 0.5f;
        float halfH = ph * 0.5f;
        float r = MathF.Min((float)radius, MathF.Min(halfW, halfH));
        if (r < 0f) r = 0f;

        // 光学参数
        float bezel = liquid ? MathF.Min(22f, halfH * 0.92f) : MathF.Min(15f, halfH * 0.85f);
        float refract = liquid ? MathF.Min(19f, halfH * 0.78f) : MathF.Min(5f, halfH * 0.30f);
        float dispR = liquid ? 5.2f : 1.2f;
        float dispB = liquid ? 2.4f : 0.4f;
        float glowW = liquid ? 18f : 10f;
        float glowStrength = liquid ? 0.68f : 0.22f;
        float shadowW = liquid ? 14f : 11f;
        float shadowAlpha = liquid ? 0.20f : 0.15f;
        // 内部完全不透明：水感模糊来自缓存的桌面背景快照（含模糊与四周 Coons 重建），不再靠窗口透明透出实时桌面，
        // 因此任何情况下都不会出现清晰的“透字”；边缘抗锯齿由 aa 单独控制。
        float faceAlpha = 1.0f;
        float tintMix = liquid ? (expanded ? 0.24f : 0.16f) : (expanded ? 0.52f : 0.42f);
        float bevelMix = liquid ? 0.85f : 0.35f;
        float rimK = liquid ? 1.0f : 0.56f;
        float prismK = liquid ? 0.85f : 0.14f;

        float tintR = tint.R / 255f, tintG = tint.G / 255f, tintB = tint.B / 255f;
        float timeSec = (float)(time * 6.2831853);
        // 主光源方向随时间轻轻摆动，高光在顶边往来滑动
        float lx = 0.30f + 0.58f * MathF.Sin(timeSec * 0.5f);
        float ly = -0.86f;
        float ln = MathF.Sqrt(lx * lx + ly * ly);
        lx /= ln; ly /= ln;

        int[] src = _src;
        int[] blurSrc = liquid ? _blurLiquid : _blurFrosted;
        int w = outW, h = outH;
        UpdateWaves(time);
        float texW1 = w - 1, texH1 = h - 1;

        int bx0 = Math.Max(0, (int)MathF.Floor(cx0 - halfW - glowW - 2f));
        int bx1 = Math.Min(w - 1, (int)MathF.Ceiling(cx0 + halfW + glowW + 2f));
        int by0 = Math.Max(0, (int)MathF.Floor(cy0 - halfH - glowW - 2f));
        int by1 = Math.Min(h - 1, (int)MathF.Ceiling(cy0 + halfH + glowW + shadowW + 2f));

        for (int y = by0; y <= by1; y++)
        {
            float cy = y + 0.5f - cy0;
            float ay = MathF.Abs(cy) - (halfH - r);
            float vNorm = cy / MathF.Max(1f, halfH);
            for (int x = bx0; x <= bx1; x++)
            {
                float cx = x + 0.5f - cx0;
                float ax = MathF.Abs(cx) - (halfW - r);
                float sx = ax > 0f ? ax : 0f;
                float sy = ay > 0f ? ay : 0f;
                float d = MathF.Sqrt(sx * sx + sy * sy) + MathF.Min(MathF.Max(ax, ay), 0f) - r;
                float distOutside = d > 0f ? d : 0f;

                // ---------------- 外部：彩色光晕 + 柔和投影 ----------------
                if (d >= 0.75f)
                {
                    if (distOutside > glowW + shadowW) continue;
                    // 相对法线（外部）
                    float ex = cx / MathF.Max(1f, halfW);
                    float ey = cy / MathF.Max(1f, halfH);
                    float enx = ex * MathF.Abs(ex);
                    float eny = ey * MathF.Abs(ey);
                    float el = MathF.Sqrt(enx * enx + eny * eny);
                    if (el > 0.0001f) { enx /= el; eny /= el; }
                    float theta = MathF.Atan2(eny, enx);

                    // 彩色棱镜色（沿角度流动）
                    float flow = theta + timeSec * 0.9f;
                    float pR = 0.5f + 0.5f * MathF.Sin(flow);
                    float pG = 0.5f + 0.5f * MathF.Sin(flow + 2.0944f);
                    float pB = 0.5f + 0.5f * MathF.Sin(flow + 4.1888f);
                    // 光晕基色：冷青蓝为主，混入更饱和的棱镜色，在浅色桌面上也清晰可见
                    float gR = 0.16f + pR * 0.45f;
                    float gG = 0.44f + pG * 0.38f;
                    float gB = 0.98f;

                    float ga = 0f;
                    if (distOutside < glowW)
                    {
                        float gt = 1f - distOutside / glowW;
                        ga = gt * gt * glowStrength * (1.0f - 0.35f * Math.Clamp(ey * 0.5f + 0.5f, 0f, 1f));
                    }
                    // 底部投影更强
                    float sh = 1f - (d - 1.5f) / shadowW;
                    float sa = 0f;
                    if (sh > 0f && cy > -halfH * 0.2f)
                    {
                        sa = sh * sh * shadowAlpha * Math.Clamp(0.55f + 0.55f * vNorm, 0.25f, 1.1f);
                    }
                    if (ga <= 0f && sa <= 0f) continue;

                    // 把光晕与阴影合成到透明背景上：先阴影后光晕
                    float totalA = ga + sa * (1f - ga);
                    if (totalA <= 0.001f) continue;
                    float rr = (gR * ga + 0.05f * sa * (1f - ga)) / totalA;
                    float gg = (gG * ga + 0.10f * sa * (1f - ga)) / totalA;
                    float bb = (gB * ga + 0.22f * sa * (1f - ga)) / totalA;
                    dst[y * w + x] = ((int)(Clamp01(totalA) * 255f + 0.5f) << 24)
                                   | ((int)(Clamp01(rr) * 255f + 0.5f) << 16)
                                   | ((int)(Clamp01(gg) * 255f + 0.5f) << 8)
                                   | (int)(Clamp01(bb) * 255f + 0.5f);
                    continue;
                }

                // ---------------- 胶囊内部 ----------------
                float inside = -d;
                float aa = inside + 0.5f;
                if (aa < 0f) aa = 0f; else if (aa > 1f) aa = 1f;

                // 内部快路径：远离边缘 —— 模糊背景 + 水感底色，不采样原始背景
                if (inside > bezel + 1.5f)
                {
                    int bp = blurSrc[y * w + x];
                    float br = bp >> 16 & 0xFF, bg = bp >> 8 & 0xFF, bb = bp & 0xFF;
                    float fr = br * (1f - tintMix) + tintR * 255f * tintMix;
                    float fg = bg * (1f - tintMix) + tintG * 255f * tintMix;
                    float fb = bb * (1f - tintMix) + tintB * 255f * tintMix;
                    // 顶部极轻微提亮 + 水下焦散光纹 + 底部偏冷的水深色 + 沿表面滑动的高光带
                    float topGlow = 0.030f * Math.Clamp(1f - vNorm, 0f, 1f);
                    float depth = vNorm > 0f ? (vNorm > 1f ? 1f : vNorm) : 0f;
                    float causK = liquid ? 1.0f : 0.30f;
                    float caus = _waveX[x] * _waveY[y] * causK;
                    float sweep = _sweepX[x] * (0.55f + 0.45f * Math.Clamp(1f - MathF.Abs(vNorm), 0f, 1f)) * (liquid ? 16f : 7f);
                    fr += topGlow * 255f + caus * 8f - depth * 10f + sweep * 0.92f;
                    fg += topGlow * 255f + caus * 14f - depth * 3f + sweep * 0.97f;
                    fb += topGlow * 255f + caus * 24f + depth * 8f + sweep;
                    dst[y * w + x] = ((int)(faceAlpha * aa * 255f + 0.5f) << 24)
                                   | ((int)(Clamp01(fr / 255f) * 255f + 0.5f) << 16)
                                   | ((int)(Clamp01(fg / 255f) * 255f + 0.5f) << 8)
                                   | (int)(Clamp01(fb / 255f) * 255f + 0.5f);
                    continue;
                }

                // 边缘透镜带
                float band = 1f - inside / bezel;
                if (band < 0f) band = 0f; else if (band > 1f) band = 1f;
                float lens = MathF.Pow(band, 1.65f);
                float rx0 = cx / MathF.Max(1f, halfW);
                float ry0 = cy / MathF.Max(1f, halfH);
                float nx = rx0 * MathF.Abs(rx0);
                float ny = ry0 * MathF.Abs(ry0);
                float nl = MathF.Sqrt(nx * nx + ny * ny);
                if (nl > 0.0001f) { nx /= nl; ny /= nl; }

                float bend = refract * lens;
                // 折射采样：从更大范围的真实桌面取像素（pixel 坐标 + 法线方向位移）
                float sxBase = x + nx * bend;
                float syBase = y + ny * bend;
                SampleBilinear(src, w, h, sxBase, syBase, out float baseR, out float baseG, out float baseB);

                float redR, blueB;
                if (dispR > 0f || dispB > 0f)
                {
                    float rDisp = bend + dispR * lens;
                    float bDisp = bend - dispB * lens;
                    if (bDisp < 0f) bDisp = 0f;
                    SampleBilinearRed(src, w, h, x + nx * rDisp, y + ny * rDisp, out redR);
                    SampleBilinearBlue(src, w, h, x + nx * bDisp, y + ny * bDisp, out blueB);
                }
                else { redR = baseR; blueB = baseB; }

                // 向内与水感模糊底色混合：外侧显示折射实景，内侧平滑过渡到磨砂
                int bp2 = blurSrc[y * w + x];
                float br2 = bp2 >> 16 & 0xFF, bg2 = bp2 >> 8 & 0xFF, bb2 = bp2 & 0xFF;
                float ir = br2 * (1f - tintMix) + tintR * 255f * tintMix;
                float ig = bg2 * (1f - tintMix) + tintG * 255f * tintMix;
                float ib = bb2 * (1f - tintMix) + tintB * 255f * tintMix;

                float offR = redR * 255f, offG = baseG * 255f, offB = blueB * 255f;
                float mix = lens * bevelMix;
                if (mix > 1f) mix = 1f;
                float colR = ir + (offR - ir) * mix;
                float colG = ig + (offG - ig) * mix;
                float colB = ib + (offB - ib) * mix;

                // 外缘冷色吸收带（背光侧略深），在浅色桌面也能看出玻璃厚度
                float facing = nx * lx + ny * ly;
                float fneg = facing < 0f ? -facing : 0f;
                float edgeAbs = 1f - inside / 2.6f;
                if (edgeAbs < 0f) edgeAbs = 0f;
                edgeAbs *= edgeAbs;
                float absorb = edgeAbs * (0.06f + 0.30f * fneg);
                colR += (0.28f * 255f - colR) * absorb;
                colG += (0.42f * 255f - colG) * absorb;
                colB += (0.68f * 255f - colB) * absorb;

                // 棱镜色（沿边缘角度和时间的相位流动）
                float thetaIn = MathF.Atan2(ny, nx);
                float ph2 = thetaIn + timeSec * 0.9f;
                float prR = 0.5f + 0.5f * MathF.Sin(ph2);
                float prG = 0.5f + 0.5f * MathF.Sin(ph2 + 2.0944f);
                float prB = 0.5f + 0.5f * MathF.Sin(ph2 + 4.1888f);

                float fpos = facing > 0f ? facing : 0f;
                float f2 = fpos * fpos;
                float spec = f2 * f2; // 4 次方，滑动的镜面高光

                // 细亮边（外轮廓内 1.8 DIP）
                float edge = 1f - inside / 1.9f;
                if (edge < 0f) edge = 0f;
                edge *= edge;
                float rimWhite = edge * (0.26f + 0.74f * fpos) * rimK;
                float rimPrism = edge * prismK * (0.35f + 0.65f * (1f - fpos)) * 0.75f;
                // 内侧高光带（距外缘 3-5 DIP）
                float innerHi = lens * spec * rimK;
                float prismBand = lens * prismK * (0.30f + 0.70f * spec) * 0.50f;

                colR += rimWhite * 255f * 0.95f + innerHi * 255f + rimPrism * prR * 120f + prismBand * prR * 150f;
                colG += rimWhite * 255f * 0.95f + innerHi * 255f + rimPrism * prG * 120f + prismBand * prG * 150f;
                colB += rimWhite * 255f * 0.95f + innerHi * 255f + rimPrism * prB * 120f + prismBand * prB * 150f;

                // 内部完全不透明（边缘只由几何抗锯齿 aa 过渡），水感模糊全部来自快照背景
                float outA = aa;
                dst[y * w + x] = ((int)(outA * 255f + 0.5f) << 24)
                               | ((int)(Clamp01(colR / 255f) * 255f + 0.5f) << 16)
                               | ((int)(Clamp01(colG / 255f) * 255f + 0.5f) << 8)
                               | (int)(Clamp01(colB / 255f) * 255f + 0.5f);
            }
        }

        bmp.WritePixels(new Int32Rect(0, 0, outW, outH), dst, outW * 4, 0);
        return bmp;
    }

    private void UpdateWaves(double time)
    {
        if (_waveX.Length < _w) { _waveX = new float[_w]; _sweepX = new float[_w]; }
        if (_waveY.Length < _h) _waveY = new float[_h];
        float flowT = (float)(time * 6.2831853) * 1.25f;
        float sweepCenter = _w * (0.5f + 0.30f * MathF.Sin((float)time * 5.0f));
        float sweepInv = 1f / (_w * 0.11f);
        float sideInv = 1f / (_w * 0.055f);
        float sideCenter = _w * 0.72f;
        for (int x = 0; x < _w; x++)
        {
            _waveX[x] = MathF.Sin(x * 0.052f + flowT) * 0.62f + MathF.Sin(x * 0.019f - flowT * 0.73f + 1.7f) * 0.38f;
            float d1 = (x - sweepCenter) * sweepInv;
            float d2 = (x - sideCenter) * sideInv;
            _sweepX[x] = MathF.Exp(-d1 * d1) * 0.85f + MathF.Exp(-d2 * d2) * 0.35f;
        }
        for (int y = 0; y < _h; y++) _waveY[y] = MathF.Sin(y * 0.078f - flowT * 0.85f + 0.6f);
    }

    private static float Clamp01(float v) => v < 0f ? 0f : v > 1f ? 1f : v;

    private static void SampleBilinear(int[] src, int w, int h, float fx, float fy, out float r, out float g, out float b)
    {
        if (fx < 0f) fx = 0f; else if (fx > w - 1) fx = w - 1;
        if (fy < 0f) fy = 0f; else if (fy > h - 1) fy = h - 1;
        int x0 = (int)fx, y0 = (int)fy;
        int x1 = x0 + 1 < w ? x0 + 1 : x0;
        int y1 = y0 + 1 < h ? y0 + 1 : y0;
        float tx = fx - x0, ty = fy - y0;
        int p00 = src[y0 * w + x0], p10 = src[y0 * w + x1], p01 = src[y1 * w + x0], p11 = src[y1 * w + x1];
        float w00 = (1f - tx) * (1f - ty), w10 = tx * (1f - ty), w01 = (1f - tx) * ty, w11 = tx * ty;
        b = ((p00 & 0xFF) * w00 + (p10 & 0xFF) * w10 + (p01 & 0xFF) * w01 + (p11 & 0xFF) * w11) * (1f / 255f);
        g = (((p00 >> 8) & 0xFF) * w00 + ((p10 >> 8) & 0xFF) * w10 + ((p01 >> 8) & 0xFF) * w01 + ((p11 >> 8) & 0xFF) * w11) * (1f / 255f);
        r = (((p00 >> 16) & 0xFF) * w00 + ((p10 >> 16) & 0xFF) * w10 + ((p01 >> 16) & 0xFF) * w01 + ((p11 >> 16) & 0xFF) * w11) * (1f / 255f);
    }

    private static void SampleBilinearRed(int[] src, int w, int h, float fx, float fy, out float r)
    {
        if (fx < 0f) fx = 0f; else if (fx > w - 1) fx = w - 1;
        if (fy < 0f) fy = 0f; else if (fy > h - 1) fy = h - 1;
        int x0 = (int)fx, y0 = (int)fy;
        int x1 = x0 + 1 < w ? x0 + 1 : x0;
        int y1 = y0 + 1 < h ? y0 + 1 : y0;
        float tx = fx - x0, ty = fy - y0;
        int p00 = src[y0 * w + x0], p10 = src[y0 * w + x1], p01 = src[y1 * w + x0], p11 = src[y1 * w + x1];
        float w00 = (1f - tx) * (1f - ty), w10 = tx * (1f - ty), w01 = (1f - tx) * ty, w11 = tx * ty;
        r = (((p00 >> 16) & 0xFF) * w00 + ((p10 >> 16) & 0xFF) * w10 + ((p01 >> 16) & 0xFF) * w01 + ((p11 >> 16) & 0xFF) * w11) * (1f / 255f);
    }

    private static void SampleBilinearBlue(int[] src, int w, int h, float fx, float fy, out float b)
    {
        if (fx < 0f) fx = 0f; else if (fx > w - 1) fx = w - 1;
        if (fy < 0f) fy = 0f; else if (fy > h - 1) fy = h - 1;
        int x0 = (int)fx, y0 = (int)fy;
        int x1 = x0 + 1 < w ? x0 + 1 : x0;
        int y1 = y0 + 1 < h ? y0 + 1 : y0;
        float tx = fx - x0, ty = fy - y0;
        int p00 = src[y0 * w + x0], p10 = src[y0 * w + x1], p01 = src[y1 * w + x0], p11 = src[y1 * w + x1];
        float w00 = (1f - tx) * (1f - ty), w10 = tx * (1f - ty), w01 = (1f - tx) * ty, w11 = tx * ty;
        b = ((p00 & 0xFF) * w00 + (p10 & 0xFF) * w10 + (p01 & 0xFF) * w01 + (p11 & 0xFF) * w11) * (1f / 255f);
    }
}