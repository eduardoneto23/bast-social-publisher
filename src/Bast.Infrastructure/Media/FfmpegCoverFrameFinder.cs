using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using Bast.Application.Publishing;
using Microsoft.Extensions.Logging;

namespace Bast.Infrastructure.Media;

/// <summary>
/// Procura a imagem no vídeo em miniatura (72x128, tons de cinza, 4 quadros por segundo) e devolve o momento do quadro
/// mais parecido (<see cref="CoverFrame.BestFrame"/>). Um vídeo de 30 s leva poucos segundos. Capa que não se parece com
/// nenhum quadro = nulo (capa automática). O resultado fica guardado enquanto o vídeo e a imagem não mudam.
/// </summary>
public sealed class FfmpegCoverFrameFinder(MediaTools tools, ILogger<FfmpegCoverFrameFinder> logger) : ICoverFrameFinder
{
    private const int Width = 72;
    private const int Height = 128;
    private const int FramesPerSecond = 4;
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);
    private static readonly string Scale = $"scale={Width}:{Height}:flags=area,format=gray";

    private readonly ConcurrentDictionary<string, TimeSpan?> _cache = new();

    public async Task<TimeSpan?> FindAsync(string videoPath, string imagePath, CancellationToken ct)
    {
        var ffmpeg = tools.Ffmpeg;
        var video = new FileInfo(videoPath);
        var image = new FileInfo(imagePath);
        if (ffmpeg is null || !video.Exists || !image.Exists) return null;

        var key = $"{video.FullName}|{video.Length}|{video.LastWriteTimeUtc.Ticks}|{image.FullName}|{image.Length}|{image.LastWriteTimeUtc.Ticks}";
        if (_cache.TryGetValue(key, out var cached)) return cached;

        try
        {
            var picture = await RunAsync(ffmpeg, ["-i", image.FullName, "-frames:v", "1", "-vf", Scale], ct);
            if (picture is null || picture.Length != Width * Height) return null;

            var frames = await RunAsync(ffmpeg, ["-i", video.FullName, "-an", "-vf", $"fps={FramesPerSecond},{Scale}"], ct);
            if (frames is null) return null;

            var best = await Task.Run(() => CoverFrame.BestFrame(frames, picture, Width, Height), ct);
            TimeSpan? offset = best is { Confident: true } b ? TimeSpan.FromMilliseconds(b.Index * 1000 / FramesPerSecond) : null;
            logger.LogInformation("{File}: quadro da capa {Offset} (semelhança {Score:N2}, típica {Typical:N2}).", video.Name,
                offset is null ? "não achado" : $"em {offset.Value.TotalSeconds:N2} s", best?.Score, best?.Typical);
            _cache[key] = offset;
            return offset;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            logger.LogWarning(ex, "{File}: não foi possível achar o quadro da capa; vai a capa automática.", video.Name);
            return null;
        }
    }

    private async Task<byte[]?> RunAsync(string ffmpeg, string[] input, CancellationToken ct)
    {
        var start = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in (string[])["-nostdin", "-hide_banner", "-loglevel", "error", .. input, "-f", "rawvideo", "-pix_fmt", "gray", "pipe:1"])
        {
            start.ArgumentList.Add(arg);
        }

        using var process = Process.Start(start)!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        using var output = new MemoryStream();
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (ct.IsCancellationRequested) throw;
            logger.LogWarning("Quadro da capa: ffmpeg passou de {Minutes} min e foi abandonado.", Timeout.TotalMinutes);
            return null;
        }

        if (process.ExitCode != 0)
        {
            logger.LogWarning("Quadro da capa: ffmpeg falhou ({Error}).", (await errors).Trim());
            return null;
        }

        return output.ToArray();
    }
}
