namespace Bast.Application.Publishing;

/// <summary>
/// Acha o momento do vídeo mais parecido com uma imagem (a capa feita para o vídeo ou a "referencia.png").
/// Serve para redes que só deixam escolher a capa entre os quadros do próprio vídeo (Buffer: <c>thumbnailOffset</c>).
/// </summary>
public interface ICoverFrameFinder
{
    /// <returns>Momento do quadro mais parecido, ou nulo quando não deu para calcular (aí vai a capa automática).</returns>
    Task<TimeSpan?> FindAsync(string videoPath, string imagePath, CancellationToken ct);
}

/// <summary>Resultado da busca: o quadro, a nota dele e a nota típica (mediana) dos quadros do vídeo.</summary>
public sealed record CoverMatch(int Index, double Score, double Typical)
{
    /// <summary>
    /// A capa se parece de fato com aquele quadro: nota boa e bem acima da típica. Sem isso (arte que não sai de uma cena
    /// do vídeo), escolher um quadro "menos diferente" seria aleatório: melhor a capa automática.
    /// </summary>
    public bool Confident => Score >= CoverFrame.MinimumScore && Score - Typical >= CoverFrame.MinimumLead;
}

public static class CoverFrame
{
    /// <summary>"referencia.png" (ou .jpg) indica o momento do vídeo usado na capa: é um quadro exato, melhor que a arte final.</summary>
    public static readonly string[] ReferenceNames = ["referencia.png", "referencia.jpg", "referencia.jpeg", "referência.png", "referência.jpg"];

    /// <summary>Imagem usada para achar o quadro: a referência da pasta do vídeo, se houver; senão a thumbnail.</summary>
    public static string? ImageFor(string videoPath, string? thumbnailPath)
    {
        var folder = Path.GetDirectoryName(videoPath);
        if (folder is not null)
        {
            foreach (var name in ReferenceNames)
            {
                var reference = Path.Combine(folder, name);
                if (File.Exists(reference)) return reference;
            }
        }

        return thumbnailPath is not null && File.Exists(thumbnailPath) ? thumbnailPath : null;
    }

    /// <summary>Nota mínima do quadro escolhido.</summary>
    public const double MinimumScore = 0.5;

    /// <summary>Quanto o quadro escolhido precisa se destacar da nota típica (mediana) dos quadros do vídeo.</summary>
    public const double MinimumLead = 0.1;

    /// <summary>
    /// Quadro do vídeo mais parecido com a capa, pela correlação normalizada (não liga para brilho/contraste do tratamento).
    /// Duas formas de procurar: a capa inteira contra o quadro inteiro (capa = quadro do vídeo, como a "referencia.png") e a
    /// faixa central da capa (25% a 75% da altura, fora o texto de cima e de baixo) dentro do quadro, em vários tamanhos
    /// (a capa do vertical costuma ser um recorte ampliado da cena do jogo, que no vídeo ocupa só a faixa do meio).
    /// </summary>
    /// <param name="frames">Quadros em sequência, cada um <paramref name="width"/> x <paramref name="height"/>, tons de cinza (1 byte por pixel).</param>
    /// <param name="cover">A capa já reduzida para o mesmo tamanho de um quadro.</param>
    /// <returns>Índice do quadro, a nota dele (-1 a 1) e a nota típica dos quadros; nulo se não houver quadro inteiro.</returns>
    public static CoverMatch? BestFrame(ReadOnlySpan<byte> frames, ReadOnlySpan<byte> cover, int width, int height)
    {
        var size = width * height;
        if (size == 0 || cover.Length != size || frames.Length < size) return null;

        var templates = new List<Template>();
        if (Template.From(cover.ToArray(), width, height) is { } whole) templates.Add(whole);
        int top = height / 4, stripHeight = height / 2;
        var strip = cover.Slice(top * width, stripHeight * width).ToArray();
        foreach (var fraction in (double[])[1.0, 0.85, 0.72, 0.61, 0.52, 0.44])
        {
            var h = (int)Math.Round(stripHeight * fraction);
            var w = (int)Math.Round(width * fraction);
            if (w >= 8 && h >= 8 && Template.From(Resize(strip, width, stripHeight, w, h), w, h) is { } t) templates.Add(t);
        }

        if (templates.Count == 0) return null;
        var count = frames.Length / size;
        var scores = new double[count];
        for (var i = 0; i < count; i++) scores[i] = Score(frames.Slice(i * size, size), width, height, templates);

        var index = Array.IndexOf(scores, scores.Max());
        var sorted = scores.Order().ToArray();
        return new CoverMatch(index, scores[index], sorted[sorted.Length / 2]);
    }

    /// <summary>Melhor correlação da capa (em qualquer dos tamanhos e posições) dentro do quadro.</summary>
    private static double Score(ReadOnlySpan<byte> frame, int width, int height, List<Template> templates)
    {
        // Somas acumuladas: média e variância de qualquer janela em tempo constante.
        var stride = width + 1;
        var sum = new long[stride * (height + 1)];
        var sq = new long[stride * (height + 1)];
        for (var y = 0; y < height; y++)
        {
            long row = 0, rowSq = 0;
            for (var x = 0; x < width; x++)
            {
                int v = frame[y * width + x];
                row += v;
                rowSq += v * v;
                sum[(y + 1) * stride + x + 1] = sum[y * stride + x + 1] + row;
                sq[(y + 1) * stride + x + 1] = sq[y * stride + x + 1] + rowSq;
            }
        }

        var best = -1.0;
        foreach (var t in templates)
        {
            var n = t.Width * t.Height;
            var step = t.Width >= width ? 1 : 2;
            for (var oy = 0; oy + t.Height <= height; oy += step)
            {
                for (var ox = 0; ox + t.Width <= width; ox += step)
                {
                    int a = oy * stride + ox, b = oy * stride + ox + t.Width, c = (oy + t.Height) * stride + ox, d = (oy + t.Height) * stride + ox + t.Width;
                    double s = sum[d] - sum[b] - sum[c] + sum[a];
                    double s2 = sq[d] - sq[b] - sq[c] + sq[a];
                    var variance = s2 - s * s / n;
                    if (variance < n) continue; // janela lisa (tela preta, faixa): não diz nada

                    double cross = 0;
                    for (var y = 0; y < t.Height; y++)
                    {
                        var line = frame.Slice((oy + y) * width + ox, t.Width);
                        var tl = t.Values.AsSpan(y * t.Width, t.Width);
                        for (var x = 0; x < t.Width; x++) cross += tl[x] * line[x];
                    }

                    var score = cross / (t.Norm * Math.Sqrt(variance));
                    if (score > best) best = score;
                }
            }
        }

        return best;
    }

    /// <summary>Redução por média de área.</summary>
    private static byte[] Resize(ReadOnlySpan<byte> source, int width, int height, int w, int h)
    {
        var result = new byte[w * h];
        for (var y = 0; y < h; y++)
        {
            int y0 = y * height / h, y1 = Math.Max(y0 + 1, (y + 1) * height / h);
            for (var x = 0; x < w; x++)
            {
                int x0 = x * width / w, x1 = Math.Max(x0 + 1, (x + 1) * width / w);
                int total = 0, count = 0;
                for (var yy = y0; yy < y1; yy++)
                for (var xx = x0; xx < x1; xx++)
                {
                    total += source[yy * width + xx];
                    count++;
                }

                result[y * w + x] = (byte)(total / count);
            }
        }

        return result;
    }

    /// <summary>Capa num tamanho, sem a média (correlação normalizada).</summary>
    private sealed record Template(double[] Values, double Norm, int Width, int Height)
    {
        public static Template? From(byte[] pixels, int width, int height)
        {
            var mean = pixels.Average(p => (double)p);
            var values = pixels.Select(p => p - mean).ToArray();
            var norm = Math.Sqrt(values.Sum(v => v * v));
            return norm < 1 ? null : new Template(values, norm, width, height);
        }
    }
}
