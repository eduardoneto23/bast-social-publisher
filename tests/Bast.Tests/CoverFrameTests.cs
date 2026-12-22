using System.Diagnostics;
using Bast.Application;
using Bast.Infrastructure.Media;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Bast.Tests;

/// <summary>Busca do quadro da capa com ffmpeg real. Exige o ffmpeg no PATH (como os testes de vídeo).</summary>
public class CoverFrameTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bast-tests", "cover-" + Guid.NewGuid().ToString("N"));
    private readonly MediaTools _tools = new(Options.Create(new BastOptions()));

    public CoverFrameTests()
    {
        Directory.CreateDirectory(_dir);
        Assert.True(_tools.Ffmpeg is not null, "ffmpeg precisa estar no PATH para estes testes.");
    }

    [Fact]
    public async Task Finds_the_moment_of_the_frame_used_as_reference()
    {
        var video = Path.Combine(_dir, "video.mp4");
        Ffmpeg("-f", "lavfi", "-i", Scenes("540x960", 8), "-r", "30", "-c:v", "libx264", "-pix_fmt", "yuv420p", video);
        var reference = Path.Combine(_dir, "referencia.png");
        Ffmpeg("-ss", "5.6", "-i", video, "-frames:v", "1", "-s", "1080x1920", reference);
        var finder = new FfmpegCoverFrameFinder(_tools, NullLogger<FfmpegCoverFrameFinder>.Instance);

        var offset = await finder.FindAsync(video, reference, default);

        Assert.NotNull(offset);
        Assert.InRange(offset.Value.TotalMilliseconds, 5250, 5750);
    }

    [Fact]
    public async Task Finds_the_moment_of_a_cover_that_is_a_zoomed_crop_of_the_middle_band()
    {
        // Vertical como o do canal: cena só na faixa do meio; a capa é um recorte 9:16 dessa faixa ampliado, com texto por cima.
        var video = Path.Combine(_dir, "vertical.mp4");
        Ffmpeg("-f", "lavfi", "-i", Scenes("540x480", 10),
            "-vf", "pad=540:960:0:240:color=black", "-r", "30", "-c:v", "libx264", "-pix_fmt", "yuv420p", video);
        var cover = Path.Combine(_dir, "thumbnail.jpg");
        Ffmpeg("-ss", "6.35", "-i", video, "-frames:v", "1",
            "-vf", "crop=270:480:135:240,scale=1080:1920,drawbox=x=100:y=1500:w=880:h=260:color=yellow:t=fill", cover);
        var finder = new FfmpegCoverFrameFinder(_tools, NullLogger<FfmpegCoverFrameFinder>.Instance);

        var offset = await finder.FindAsync(video, cover, default);

        Assert.NotNull(offset);
        Assert.InRange(offset.Value.TotalMilliseconds, 6000, 6500);
    }

    [Fact]
    public async Task Missing_or_unreadable_files_give_no_frame()
    {
        var finder = new FfmpegCoverFrameFinder(_tools, NullLogger<FfmpegCoverFrameFinder>.Instance);
        var broken = Path.Combine(_dir, "quebrado.mp4");
        await File.WriteAllTextAsync(broken, "não é vídeo");

        Assert.Null(await finder.FindAsync(Path.Combine(_dir, "nao-existe.mp4"), broken, default));
        Assert.Null(await finder.FindAsync(broken, broken, default));
    }

    /// <summary>Cenas sem padrão que se repete: manchas aleatórias que mudam 4 vezes por segundo.</summary>
    private static string Scenes(string size, int seconds)
    {
        var (w, h) = (int.Parse(size.Split('x')[0]) / 20, int.Parse(size.Split('x')[1]) / 20);
        return $"nullsrc=size={w}x{h}:rate=4:duration={seconds},geq=lum='random(1)*255':cb=128:cr=128,scale={size}:flags=bicubic";
    }

    private void Ffmpeg(params string[] args)
    {
        var psi = new ProcessStartInfo(_tools.Ffmpeg!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var arg in (string[])["-nostdin", "-v", "error", "-y", .. args]) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
