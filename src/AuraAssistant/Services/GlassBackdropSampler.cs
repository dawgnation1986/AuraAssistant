using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;
using Drawing2D = System.Drawing.Drawing2D;
using DrawingImaging = System.Drawing.Imaging;

namespace AuraAssistant.Services;

/// <summary>
/// 玻璃背景采样器：把灵动岛窗口所在的屏幕区域抓下来，缩放到固定的 DIP 画布（如 696×188），
/// 再把「当前胶囊 + 光晕/投影」覆盖的区域用四周干净像素做 Coons 曲面重建（避免玻璃采到自己的倒影）。
/// 固定画布 + 固定 GDI 缓冲：采样不分配新位图；动画期间完全复用缓存，不调用截屏。
/// </summary>
public sealed class GlassBackdropSampler : IDisposable
{
    private readonly Drawing.Bitmap? _staticBitmap;
    private Drawing.Bitmap? _physBmp;
    private Drawing.Graphics? _physG;
    private Drawing.Bitmap? _flatBmp;
    private Drawing.Graphics? _flatG;
    private WriteableBitmap? _writeable;
    private int _physW, _physH, _outW, _outH;
    private bool _failedLogged;

    public bool UsesStaticBackdrop => _staticBitmap != null;

    public GlassBackdropSampler()
    {
        var path = Environment.GetEnvironmentVariable("AURA_GLASS_BACKDROP");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try
        {
            using var img = Drawing.Image.FromFile(Path.GetFullPath(path));
            _staticBitmap = new Drawing.Bitmap(img);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Load static glass backdrop failed: " + ex.Message);
        }
    }

    /// <summary>
    /// 从屏幕物理矩形 (screenX, screenY, physW, physH) 采样并缩放到 outW×outH（DIP 画布）。
    /// 传入当前胶囊在画布中的 DIP 矩形时，会把它（外扩 margin，覆盖光晕与投影）用外围像素重建为干净背景。
    /// </summary>
    public ImageSource? Sample(int screenX, int screenY, int physW, int physH,
        int outW, int outH, int pillX, int pillY, int pillW, int pillH, int margin, bool inpaint)
    {
        if (outW < 8 || outH < 8 || physW < 8 || physH < 8) return null;
        try
        {
            EnsureBuffers(physW, physH, outW, outH);
            if (_staticBitmap != null)
            {
                using var g = Drawing.Graphics.FromImage(_flatBmp!);
                g.InterpolationMode = Drawing2D.InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode = Drawing2D.PixelOffsetMode.HighQuality;
                int sw = Math.Min(physW, Math.Max(1, _staticBitmap.Width - Math.Max(0, screenX)));
                int sh = Math.Min(physH, Math.Max(1, _staticBitmap.Height - Math.Max(0, screenY)));
                int sx = Math.Clamp(screenX, 0, Math.Max(0, _staticBitmap.Width - 1));
                int sy = Math.Clamp(screenY, 0, Math.Max(0, _staticBitmap.Height - 1));
                g.DrawImage(_staticBitmap, new Drawing.Rectangle(0, 0, outW, outH), new Drawing.Rectangle(sx, sy, sw, sh), Drawing.GraphicsUnit.Pixel);
            }
            else
            {
                _physicalG_CopyWithClipping(screenX, screenY, physW, physH);
                _flatG!.InterpolationMode = Drawing2D.InterpolationMode.HighQualityBilinear;
                _flatG.PixelOffsetMode = Drawing2D.PixelOffsetMode.HighQuality;
                _flatG.DrawImage(_physBmp!, new Drawing.Rectangle(0, 0, outW, outH), new Drawing.Rectangle(0, 0, physW, physH), Drawing.GraphicsUnit.Pixel);
            }
            if (inpaint && pillW > 4 && pillH > 4)
                InpaintRect(_flatBmp!, pillX, pillY, pillW, pillH, margin);
            CopyFlatToWriteable();
            return _writeable;
        }
        catch (Exception ex)
        {
            if (!_failedLogged)
            {
                _failedLogged = true;
                AppLog.Warn("Screen sampling failed: " + ex.Message);
            }
            return null;
        }
    }

    private void _physicalG_CopyWithClipping(int screenX, int screenY, int physW, int physH)
    {
        // 允许透明画布伸出屏幕（拖动胶囊贴边时窗口 Left/Top 会为负）：只抓屏内交集，屏外部分用柔和底色填充，
        // 胶囊本体始终在屏内，所以它背后的采样完全准确。
        var vb = Win32.GetVirtualScreenBoundsPhysical();
        int l = Math.Max(screenX, vb.Left), t = Math.Max(screenY, vb.Top);
        int r = Math.Min(screenX + physW, vb.Right), b = Math.Min(screenY + physH, vb.Bottom);
        _physG!.Clear(_pinBg);
        if (r > l && b > t)
        {
            _physG.CopyFromScreen(l, t, l - screenX, t - screenY, new Drawing.Size(r - l, b - t), Drawing.CopyPixelOperation.SourceCopy);
        }
    }

    private readonly Drawing.Color _pinBg = Drawing.Color.FromArgb(255, 244, 247, 252);

    private void EnsureBuffers(int physW, int physH, int outW, int outH)
    {
        if (_physBmp == null || _physW != physW || _physH != physH)
        {
            _physG?.Dispose();
            _physBmp?.Dispose();
            _physBmp = new Drawing.Bitmap(physW, physH, DrawingImaging.PixelFormat.Format32bppArgb);
            _physG = Drawing.Graphics.FromImage(_physBmp);
            _physW = physW; _physH = physH;
        }
        if (_flatBmp == null || _outW != outW || _outH != outH)
        {
            _flatG?.Dispose();
            _flatBmp?.Dispose();
            _flatBmp = new Drawing.Bitmap(outW, outH, DrawingImaging.PixelFormat.Format32bppArgb);
            _flatG = Drawing.Graphics.FromImage(_flatBmp);
            _outW = outW; _outH = outH;
            _writeable = null;
        }
        if (_writeable == null || _writeable.PixelWidth != outW || _writeable.PixelHeight != outH)
            _writeable = new WriteableBitmap(outW, outH, 96, 96, PixelFormats.Bgra32, null);
    }

    /// <summary>
    /// 把 [pillX-margin, pillY-margin] 到 [pillX+pw+margin, pillY+ph+margin] 的矩形用其外侧 2px 的边界做 Coons 曲面插值。
    /// 先预计算上下左右边界颜色，再逐像素双线性 + Coons 修正，10 万像素级别约 1~2ms。
    /// </summary>
    private static unsafe void InpaintRect(Drawing.Bitmap bmp, int pillX, int pillY, int pillW, int pillH, int margin)
    {
        int w = bmp.Width, h = bmp.Height;
        int x0 = Math.Clamp(pillX - margin, 3, w - 4);
        int y0 = Math.Clamp(pillY - margin, 3, h - 4);
        int x1 = Math.Clamp(pillX + pillW + margin, x0 + 2, w - 3);
        int y1 = Math.Clamp(pillY + pillH + margin, y0 + 2, h - 3);
        int spanX = x1 - x0, spanY = y1 - y0;
        if (spanX < 2 || spanY < 2) return;

        var data = bmp.LockBits(new Drawing.Rectangle(0, 0, w, h), DrawingImaging.ImageLockMode.ReadWrite, DrawingImaging.PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride;
            byte* p0 = (byte*)data.Scan0;
            // 边界采样带：x0-2 / x1+2 / y0-2 / y1+2，再往外 1px 去掉采样污染
            int lx = Math.Max(0, x0 - 2), rx = Math.Min(w - 1, x1 + 2);
            int ty = Math.Max(0, y0 - 2), by = Math.Min(h - 1, y1 + 2);

            // 预计算四条边的颜色（3 个通道）
            var top = new int[spanX * 3]; var bot = new int[spanX * 3];
            var lef = new int[spanY * 3]; var rig = new int[spanY * 3];
            for (int i = 0; i < spanX; i++)
            {
                int x = x0 + i;
                int tb = 0, tg = 0, tr = 0, bb = 0, bg = 0, br = 0;
                for (int xx = Math.Max(0, x - 1); xx <= Math.Min(w - 1, x + 1); xx++)
                {
                    byte* ct = p0 + ty * stride + xx * 4;
                    tb += ct[0]; tg += ct[1]; tr += ct[2];
                    byte* cb = p0 + by * stride + xx * 4;
                    bb += cb[0]; bg += cb[1]; br += cb[2];
                }
                top[i * 3] = tr / 3; top[i * 3 + 1] = tg / 3; top[i * 3 + 2] = tb / 3;
                bot[i * 3] = br / 3; bot[i * 3 + 1] = bg / 3; bot[i * 3 + 2] = bb / 3;
            }
            for (int j = 0; j < spanY; j++)
            {
                int y = y0 + j;
                int lb = 0, lg = 0, lr = 0, rb = 0, rg = 0, rr = 0;
                for (int yy = Math.Max(0, y - 1); yy <= Math.Min(h - 1, y + 1); yy++)
                {
                    byte* cl = p0 + yy * stride + lx * 4;
                    lb += cl[0]; lg += cl[1]; lr += cl[2];
                    byte* cr = p0 + yy * stride + rx * 4;
                    rb += cr[0]; rg += cr[1]; rr += cr[2];
                }
                lef[j * 3] = lr / 3; lef[j * 3 + 1] = lg / 3; lef[j * 3 + 2] = lb / 3;
                rig[j * 3] = rr / 3; rig[j * 3 + 1] = rg / 3; rig[j * 3 + 2] = rb / 3;
            }
            int tlR = lef[0], tlG = lef[1], tlB = lef[2];
            int trR = rig[0], trG = rig[1], trB = rig[2];
            int blR = lef[(spanY - 1) * 3], blG = lef[(spanY - 1) * 3 + 1], blB = lef[(spanY - 1) * 3 + 2];
            int brR = rig[(spanY - 1) * 3], brG = rig[(spanY - 1) * 3 + 1], brB = rig[(spanY - 1) * 3 + 2];
            float invX = 1f / spanX, invY = 1f / spanY;

            for (int j = 0; j < spanY; j++)
            {
                float v = (j + 0.5f) * invY;
                int ly = lef[j * 3], lg = lef[j * 3 + 1], lb = lef[j * 3 + 2];
                int ry = rig[j * 3], rg = rig[j * 3 + 1], rb = rig[j * 3 + 2];
                for (int i = 0; i < spanX; i++)
                {
                    float u = (i + 0.5f) * invX;
                    float omU = 1f - u, omV = 1f - v;

                    float topR = top[i * 3], topG = top[i * 3 + 1], topB = top[i * 3 + 2];
                    float botR = bot[i * 3], botG = bot[i * 3 + 1], botB = bot[i * 3 + 2];
                    float hR = ly + (ry - ly) * u, hG = lg + (rg - lg) * u, hB = lb + (rb - lb) * u;
                    float vR = topR + (botR - topR) * v, vG = topG + (botG - topG) * v, vB = topB + (botB - topB) * v;
                    float cR = omU * omV * tlR + u * omV * trR + omU * v * blR + u * v * brR;
                    float cG = omU * omV * tlG + u * omV * trG + omU * v * blG + u * v * brG;
                    float cB = omU * omV * tlB + u * omV * trB + omU * v * blB + u * v * brB;

                    byte* dst = p0 + (y0 + j) * stride + (x0 + i) * 4;
                    float bv = hB + vB - cB; if (bv < 0f) bv = 0f; else if (bv > 255f) bv = 255f;
                    float gv = hG + vG - cG; if (gv < 0f) gv = 0f; else if (gv > 255f) gv = 255f;
                    float rv = hR + vR - cR; if (rv < 0f) rv = 0f; else if (rv > 255f) rv = 255f;
                    dst[0] = (byte)bv; dst[1] = (byte)gv; dst[2] = (byte)rv; dst[3] = 255;
                }
            }
            _ = brG; _ = brB;
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    private void CopyFlatToWriteable()
    {
        var data = _flatBmp!.LockBits(new Drawing.Rectangle(0, 0, _outW, _outH), DrawingImaging.ImageLockMode.ReadOnly, DrawingImaging.PixelFormat.Format32bppArgb);
        try
        {
            _writeable!.Lock();
            try
            {
                int rowBytes = _outW * 4;
                for (int y = 0; y < _outH; y++)
                {
                    unsafe
                    {
                        Buffer.MemoryCopy(
                            (void*)(data.Scan0 + y * data.Stride),
                            (void*)(_writeable.BackBuffer + y * _writeable.BackBufferStride),
                            rowBytes, rowBytes);
                    }
                }
                _writeable.AddDirtyRect(new Int32Rect(0, 0, _outW, _outH));
            }
            finally { _writeable.Unlock(); }
        }
        finally { _flatBmp.UnlockBits(data); }
    }

    public void Dispose()
    {
        try { _physG?.Dispose(); } catch { }
        try { _flatG?.Dispose(); } catch { }
        try { _physBmp?.Dispose(); } catch { }
        try { _flatBmp?.Dispose(); } catch { }
        _physG = null; _flatG = null; _physBmp = null; _flatBmp = null; _writeable = null;
    }
}