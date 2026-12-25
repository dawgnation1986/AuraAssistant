using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace AuraAssistant.Services;

/// <summary>按需下载离线 ASR 模型（约 160MB），支持断点续传与国内镜像回退。</summary>
public sealed class ModelDownloadService
{
    public sealed record ModelFile(string Name, long Size);

    public static readonly ModelFile[] AsrFiles =
    {
        new("encoder.int8.onnx", 161141793),
        new("decoder.onnx", 5165083),
        new("joiner.int8.onnx", 1033416),
        new("tokens.txt", 20628)
    };

    public static readonly string[] AsrBaseUrls =
    {
        "https://hf-mirror.com/csukuangfj/sherpa-onnx-streaming-zipformer-zh-int8-2025-06-30/resolve/main/",
        "https://huggingface.co/csukuangfj/sherpa-onnx-streaming-zipformer-zh-int8-2025-06-30/resolve/main/"
    };

    private readonly HttpClient _http;

    public ModelDownloadService()
    {
        _http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("AuraAssistant/1.0");
    }

    public static long TotalBytes()
    {
        long sum = 0;
        foreach (var f in AsrFiles) sum += f.Size;
        return sum;
    }

    public static bool IsInstalled(string dir)
    {
        foreach (var f in AsrFiles)
        {
            var p = Path.Combine(dir, f.Name);
            if (!File.Exists(p)) return false;
            var len = new FileInfo(p).Length;
            if (f.Size > 0 && len != f.Size) return false;
        }
        return true;
    }

    /// <summary>progress: (当前文件名, 已下载字节(总体), 总字节(总体))</summary>
    public async Task DownloadAllAsync(string targetDir, IProgress<(string FileName, long Done, long Total)>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(targetDir);
        long total = TotalBytes();
        long completed = 0;

        foreach (var file in AsrFiles)
        {
            ct.ThrowIfCancellationRequested();
            var final = Path.Combine(targetDir, file.Name);
            if (File.Exists(final) && (file.Size <= 0 || new FileInfo(final).Length == file.Size))
            {
                completed += file.Size;
                progress?.Report((file.Name, completed, total));
                continue;
            }

            Exception? last = null;
            foreach (var baseUrl in AsrBaseUrls)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await DownloadOneAsync(baseUrl + file.Name, final, file, completed, total, progress, ct).ConfigureAwait(false);
                    last = null;
                    break;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    last = ex;
                    AppLog.Warn($"ASR model download from {baseUrl} failed: {ex.Message}");
                }
            }
            if (last != null)
                throw new InvalidOperationException($"下载 {file.Name} 失败：{last.Message}。已下载的部分会保留，网络恢复后点击重试即可续传。", last);

            var len = File.Exists(final) ? new FileInfo(final).Length : 0;
            if (file.Size > 0 && len != file.Size)
                throw new InvalidOperationException($"{file.Name} 大小校验失败（{len} / {file.Size}），请重试。");
            completed += file.Size;
            progress?.Report((file.Name, completed, total));
        }
    }

    private async Task DownloadOneAsync(string url, string finalPath, ModelFile file, long completedBase, long total, IProgress<(string, long, long)>? progress, CancellationToken ct)
    {
        var part = finalPath + ".part";
        long existing = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (file.Size > 0 && existing > file.Size) { existing = 0; }

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (existing > 0) req.Headers.Range = new RangeHeaderValue(existing, null);
        using var perFileCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        perFileCts.CancelAfter(TimeSpan.FromMinutes(20));
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, perFileCts.Token).ConfigureAwait(false);

        bool append;
        if (resp.StatusCode == HttpStatusCode.PartialContent) append = true;
        else if (resp.IsSuccessStatusCode) { append = false; existing = 0; }
        else if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            try { File.Delete(part); } catch { }
            throw new InvalidOperationException("续传位置无效，已清理临时文件，请重试");
        }
        else throw new InvalidOperationException($"服务器返回 {(int)resp.StatusCode}");

        await using (var fs = new FileStream(part, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        using (var net = await resp.Content.ReadAsStreamAsync(perFileCts.Token).ConfigureAwait(false))
        {
            var buffer = new byte[81920];
            long done = existing;
            long lastReport = 0;
            while (true)
            {
                int read = await net.ReadAsync(buffer, perFileCts.Token).ConfigureAwait(false);
                if (read <= 0) break;
                await fs.WriteAsync(buffer.AsMemory(0, read), perFileCts.Token).ConfigureAwait(false);
                done += read;
                if (done - lastReport >= 512 * 1024 || done >= file.Size)
                {
                    lastReport = done;
                    progress?.Report((file.Name, completedBase + Math.Min(done, file.Size), total));
                }
            }
        }

        var finalLen = new FileInfo(part).Length;
        if (file.Size > 0 && finalLen != file.Size)
            throw new InvalidOperationException($"下载不完整（{finalLen} / {file.Size}）");
        File.Move(part, finalPath, overwrite: true);
    }
}