using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Bast.Application.Import;
using Bast.Application.Runway;

namespace Bast.Infrastructure.Media;

/// <summary>
/// ffmpeg dos pedidos ao Runway: quadro de partida, cópia leve para envio, gancho na frente do vídeo e troca de trecho.
/// Tudo é gravado primeiro num ".part" e só então renomeado, para um arquivo pela metade nunca parecer pronto.
/// </summary>
public sealed class FfmpegRunwayMedia(MediaTools tools, IVideoAnalyzer analyzer) : IRunwayMedia
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(30);
    private const string Encode = "-c:v libx264 -preset medium -crf 18 -pix_fmt yuv420p -movflags +faststart";

    public Task<string?> ExtractFrameAsync(string video, double seconds, string output, CancellationToken ct) =>
        RunAsync(output, ["-ss", Num(Math.Max(0, seconds)), "-i", video, "-frames:v", "1", "-q:v", "2"], ct);

    public Task<string?> PrepareClipAsync(string video, double? start, double? end, string output, CancellationToken ct)
    {
        var args = new List<string>();
        if (start is { } s) args.AddRange(["-ss", Num(s)]);
        if (start is { } a && end is { } b) args.AddRange(["-t", Num(b - a)]);
        args.AddRange(["-i", video, "-map", "0:v:0", "-map", "0:a:0?",
            "-vf", "fps=30,scale='min(1920,iw)':'min(1920,ih)':force_original_aspect_ratio=decrease,scale=trunc(iw/2)*2:trunc(ih/2)*2,setsar=1"]);
        args.AddRange(Encode.Split(' '));
        args.AddRange(["-c:a", "aac", "-b:a", "128k"]);
        return RunAsync(output, args, ct);
    }

    public async Task<string?> PrependAsync(string clip, string video, string output, CancellationToken ct)
    {
        var (main, error) = await ProbeAsync(video, ct);
        if (main is null) return error;
        var (generated, clipError) = await ProbeAsync(clip, ct);
        if (generated is null) return clipError;

        var fit = Fit(main);
        var args = new List<string> { "-i", clip, "-i", video };
        string filter;
        if (main.AudioCodec is null)
        {
            filter = $"[0:v]{fit}[g];[1:v]{Same(main)}[v];[g][v]concat=n=2:v=1:a=0[outv]";
            args.AddRange(["-filter_complex", filter, "-map", "[outv]"]);
        }
        else
        {
            args.AddRange(["-f", "lavfi", "-t", Num(generated.DurationSeconds), "-i", "anullsrc=channel_layout=stereo:sample_rate=48000"]);
            filter = $"[0:v]{fit}[g];[1:v]{Same(main)}[v];[1:a:0]aresample=48000,aformat=channel_layouts=stereo[va];" +
                     "[g][2:a][v][va]concat=n=2:v=1:a=1[outv][outa]";
            args.AddRange(["-filter_complex", filter, "-map", "[outv]", "-map", "[outa]", "-c:a", "aac", "-b:a", "192k"]);
        }

        args.AddRange(Encode.Split(' '));
        return await RunAsync(output, args, ct);
    }

    public async Task<string?> SpliceAsync(string video, string edited, double start, double end, string output, CancellationToken ct)
    {
        var (main, error) = await ProbeAsync(video, ct);
        if (main is null) return error;

        // Trechos de menos de 0,05 s nas pontas ficam de fora (o filtro não aceita segmento vazio).
        var length = end - start;
        var parts = new List<string>();
        var filter = new List<string>();
        if (start > 0.05)
        {
            filter.Add($"[0:v]trim=0:{Num(start)},setpts=PTS-STARTPTS,{Same(main)}[p1]");
            parts.Add("[p1]");
        }

        // O clipe editado é esticado (último quadro repetido) e cortado na duração exata do trecho: o som não sai de sincronia.
        filter.Add($"[1:v]{Fit(main)},tpad=stop_mode=clone:stop_duration={Num(length)},trim=0:{Num(length)},setpts=PTS-STARTPTS[p2]");
        parts.Add("[p2]");
        if (end < main.DurationSeconds - 0.05)
        {
            filter.Add($"[0:v]trim=start={Num(end)},setpts=PTS-STARTPTS,{Same(main)}[p3]");
            parts.Add("[p3]");
        }

        filter.Add($"{string.Concat(parts)}concat=n={parts.Count}:v=1:a=0[outv]");
        var args = new List<string> { "-i", video, "-i", edited, "-filter_complex", string.Join(";", filter), "-map", "[outv]" };
        if (main.AudioCodec is not null) args.AddRange(["-map", "0:a:0", "-c:a", "aac", "-b:a", "192k"]);
        args.AddRange(Encode.Split(' '));
        return await RunAsync(output, args, ct);
    }

    private static double Fps(Bast.Application.Import.VideoAnalysis v) => v.FrameRate is > 1 and < 121 ? v.FrameRate : 30;

    /// <summary>Clipe gerado no quadro do vídeo: preenche e corta o excesso (sem barras pretas).</summary>
    private static string Fit(Bast.Application.Import.VideoAnalysis v) =>
        $"scale={v.Width}:{v.Height}:force_original_aspect_ratio=increase,crop={v.Width}:{v.Height},fps={Num(Fps(v))},setsar=1,format=yuv420p";

    private static string Same(Bast.Application.Import.VideoAnalysis v) => $"fps={Num(Fps(v))},setsar=1,format=yuv420p";

    private async Task<(Bast.Application.Import.VideoAnalysis? Analysis, string? Error)> ProbeAsync(string path, CancellationToken ct)
    {
        var result = await analyzer.AnalyzeAsync(path, ct);
        return result.Analysis is { } analysis
            ? (analysis, null)
            : (null, $"{Path.GetFileName(path)}: não foi possível ler o vídeo ({result.Error}).");
    }

    private static string Num(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private async Task<string?> RunAsync(string output, IReadOnlyList<string> args, CancellationToken ct)
    {
        if (tools.Ffmpeg is not { } ffmpeg) return "ffmpeg não encontrado: configure Bast:FfmpegPath.";
        var partial = Path.Combine(Path.GetDirectoryName(output)!, Path.GetFileNameWithoutExtension(output) + ".part" + Path.GetExtension(output));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.Delete(partial);
            var start = new ProcessStartInfo(ffmpeg)
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-y" }.Concat(args).Append(partial))
            {
                start.ArgumentList.Add(arg);
            }

            using var process = Process.Start(start)!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            _ = process.StandardOutput.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                File.Delete(partial);
                if (ct.IsCancellationRequested) throw;
                return $"o ffmpeg passou de {Timeout.TotalMinutes:0} minutos e foi interrompido.";
            }

            if (process.ExitCode != 0 || !File.Exists(partial))
            {
                File.Delete(partial);
                var text = (await errors).Trim();
                return "o ffmpeg falhou" + (text.Length > 0 ? $": {(text.Length > 300 ? text[..300] : text)}" : ".");
            }

            File.Move(partial, output, overwrite: true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            try { File.Delete(partial); } catch (IOException) { }
            return $"não foi possível gravar {Path.GetFileName(output)} ({ex.GetType().Name}).";
        }
    }
}
