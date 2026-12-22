using System.Diagnostics;
using Bast.Application;
using Bast.Infrastructure.Media;
using Microsoft.Extensions.Options;

namespace Bast.Tests;

/// <summary>
/// ffmpeg real dos pedidos ao Runway, em vídeos sintéticos gerados na hora (sem Runway). Sem ffmpeg na máquina, o
/// teste não tem o que conferir e passa sem rodar.
/// </summary>
public sealed class RunwayMediaTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "bast-runway-media", Guid.NewGuid().ToString("N"));
    private readonly MediaTools _tools = new(Options.Create(new BastOptions()));

    [Fact]
    public async Task Frame_clip_hook_and_splice_produce_videos_with_the_expected_length()
    {
        if (_tools.Ffmpeg is null || _tools.Ffprobe is null) return;
        Directory.CreateDirectory(_folder);
        var media = new FfmpegRunwayMedia(_tools, new FfprobeVideoAnalyzer(_tools));
        var analyzer = new FfprobeVideoAnalyzer(_tools);

        // Corte vertical de 6 s com som; clipe "do Runway" de 3 s, sem som, em outra proporção e 24 qps.
        var video = Path.Combine(_folder, "corte.mp4");
        var clip = Path.Combine(_folder, "clipe.mp4");
        Ffmpeg("-f", "lavfi", "-i", "testsrc2=size=360x640:rate=60:duration=6", "-f", "lavfi", "-i", "sine=frequency=440:duration=6",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", video);
        Ffmpeg("-f", "lavfi", "-i", "testsrc=size=480x640:rate=24:duration=3", "-c:v", "libx264", "-pix_fmt", "yuv420p", clip);

        var frame = Path.Combine(_folder, "quadro.jpg");
        Assert.Null(await media.ExtractFrameAsync(video, 2.5, frame, CancellationToken.None));
        Assert.True(new FileInfo(frame).Length > 0);

        var prepared = Path.Combine(_folder, "entrada.mp4");
        Assert.Null(await media.PrepareClipAsync(video, 1, 4, prepared, CancellationToken.None));
        var p = (await analyzer.AnalyzeAsync(prepared, CancellationToken.None)).Analysis!;
        Assert.InRange(p.DurationSeconds, 2.8, 3.2);
        Assert.True(p.FrameRate <= 30.01);

        var hooked = Path.Combine(_folder, "com gancho.mp4");
        Assert.Null(await media.PrependAsync(clip, video, hooked, CancellationToken.None));
        var h = (await analyzer.AnalyzeAsync(hooked, CancellationToken.None)).Analysis!;
        Assert.InRange(h.DurationSeconds, 8.7, 9.3);
        Assert.Equal((360, 640), (h.Width, h.Height));
        Assert.NotNull(h.AudioCodec);

        var spliced = Path.Combine(_folder, "editado.mp4");
        Assert.Null(await media.SpliceAsync(video, clip, 2, 4, spliced, CancellationToken.None));
        var s = (await analyzer.AnalyzeAsync(spliced, CancellationToken.None)).Analysis!;
        Assert.InRange(s.DurationSeconds, 5.8, 6.2);
        Assert.Equal((360, 640), (s.Width, s.Height));
        Assert.NotNull(s.AudioCodec);

        // Trecho que começa no zero e termina no fim do vídeo (segmentos vazios ficam de fora).
        var whole = Path.Combine(_folder, "inteiro.mp4");
        Assert.Null(await media.SpliceAsync(video, clip, 0, 6, whole, CancellationToken.None));
        Assert.InRange((await analyzer.AnalyzeAsync(whole, CancellationToken.None)).Analysis!.DurationSeconds, 5.8, 6.2);
    }

    private void Ffmpeg(params string[] args)
    {
        var start = new ProcessStartInfo(_tools.Ffmpeg!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-y" }.Concat(args)) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
