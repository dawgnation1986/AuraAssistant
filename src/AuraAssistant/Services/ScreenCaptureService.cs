using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

namespace AuraAssistant.Services;

/// <summary>主屏幕截图：保存原始 JPEG 到 data/screenshots，并生成给视觉模型用的压缩 data URL。</summary>
public sealed class ScreenCaptureService
{
    public sealed class Shot
    {
        public string Path { get; init; } = "";
        public int ScreenWidth { get; init; }
        public int ScreenHeight { get; init; }
        public int ImageWidth { get; init; }
        public int ImageHeight { get; init; }
        public string DataUrl { get; init; } = "";
    }

    public Shot Capture()
    {
        var (w, h) = Win32.GetPrimaryScreenSize();
        using var full = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(full))
        {
            g.CopyFromScreen(0, 0, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
        }

        Directory.CreateDirectory(AppPaths.ScreenshotsDir);
        var path = System.IO.Path.Combine(AppPaths.ScreenshotsDir, $"shot_{DateTime.Now:yyyyMMdd_HHmmss_fff}.jpg");
        using (var fs = File.Create(path))
            SaveJpeg(full, fs, 90L);

        double scale = Math.Min(1.0, 1600.0 / Math.Max(w, h));
        int iw = Math.Max(1, (int)Math.Round(w * scale));
        int ih = Math.Max(1, (int)Math.Round(h * scale));
        using var small = new Bitmap(iw, ih, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(small))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(full, 0, 0, iw, ih);
        }
        using var ms = new MemoryStream();
        SaveJpeg(small, ms, 82L);

        return new Shot
        {
            Path = path,
            ScreenWidth = w,
            ScreenHeight = h,
            ImageWidth = iw,
            ImageHeight = ih,
            DataUrl = "data:image/jpeg;base64," + Convert.ToBase64String(ms.ToArray())
        };
    }

    private static void SaveJpeg(Image image, Stream stream, long quality)
    {
        var encoder = GetEncoder(ImageFormat.Jpeg);
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
        image.Save(stream, encoder, parameters);
    }

    private static ImageCodecInfo GetEncoder(ImageFormat format)
    {
        foreach (var codec in ImageCodecInfo.GetImageDecoders())
            if (codec.FormatID == format.Guid) return codec;
        throw new InvalidOperationException("找不到 JPEG 编码器");
    }
}