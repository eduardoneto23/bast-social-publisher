using System.Globalization;
using System.Text;

namespace Bast.Connectors.Runway;

public enum RunwayMode
{
    /// <summary>Clipe gerado a partir de um quadro do vídeo, colocado antes dele.</summary>
    Gancho,
    /// <summary>Clipe avulso (de uma imagem ou só do texto).</summary>
    Broll,
    /// <summary>Edição por instrução de texto de um trecho de até 30 s (video_to_video).</summary>
    Editar,
}

/// <summary>Conteúdo do pedido.txt.</summary>
public sealed record RunwayOrder(
    RunwayMode Mode,
    string Prompt,
    int? Duration,
    bool? Vertical,
    bool HighQuality,
    double? FrameAt,
    double? RangeStart,
    double? RangeEnd,
    bool Splice)
{
    public const string FileName = "pedido.txt";

    /// <summary>Lê o pedido. Linhas "chave: valor"; linhas sem chave depois do prompt continuam o prompt; "#" comenta.</summary>
    public static (RunwayOrder? Order, string? Error) Parse(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? last = null;
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var colon = line.IndexOf(':');
            var key = colon > 0 ? Normalize(line[..colon]) : null;
            if (key is not null && Keys.Contains(key))
            {
                var value = line[(colon + 1)..].Trim();
                if (key != "prompt")
                {
                    var comment = value.IndexOf(" #", StringComparison.Ordinal);
                    if (comment >= 0) value = value[..comment].Trim();
                }

                values[key] = value;
                last = key;
            }
            else if (last == "prompt")
            {
                values["prompt"] = (values["prompt"] + " " + line).Trim();
            }
            else
            {
                return (null, $"linha sem chave conhecida: \"{(line.Length > 60 ? line[..60] + "…" : line)}\". Use modo, prompt, duracao, formato, qualidade, quadro, trecho ou substituir.");
            }
        }

        if (!values.TryGetValue("modo", out var modeText)) return (null, "falta a linha \"modo:\" (gancho, broll ou editar).");
        RunwayMode mode;
        switch (Normalize(modeText))
        {
            case "gancho": mode = RunwayMode.Gancho; break;
            case "broll" or "b-roll": mode = RunwayMode.Broll; break;
            case "editar" or "edicao": mode = RunwayMode.Editar; break;
            default: return (null, $"modo \"{modeText}\" desconhecido: use gancho, broll ou editar.");
        }

        var prompt = values.GetValueOrDefault("prompt")?.Trim() ?? "";
        if (prompt.Length == 0) return (null, "falta a linha \"prompt:\" com a descrição do que o Runway deve fazer.");
        if (prompt.Length > 1000) return (null, $"o prompt tem {prompt.Length} caracteres; o máximo é 1000.");

        int? duration = null;
        if (values.TryGetValue("duracao", out var durationText))
        {
            if (!int.TryParse(durationText.TrimEnd('s', 'S').Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) || d < 2 || d > 10)
            {
                return (null, "duracao deve ser um número inteiro de 2 a 10 (segundos).");
            }

            if (mode == RunwayMode.Editar) return (null, "no modo editar a duração é a do trecho: use \"trecho:\" em vez de \"duracao:\".");
            duration = d;
        }

        bool? vertical = null;
        if (values.TryGetValue("formato", out var format))
        {
            vertical = Normalize(format) switch
            {
                "vertical" or "9:16" => true,
                "horizontal" or "16:9" => false,
                _ => null,
            };
            if (vertical is null) return (null, "formato deve ser vertical ou horizontal.");
        }

        var high = false;
        if (values.TryGetValue("qualidade", out var quality))
        {
            switch (Normalize(quality))
            {
                case "rapida" or "normal": break;
                case "alta": high = true; break;
                default: return (null, "qualidade deve ser rapida ou alta.");
            }
        }

        double? frame = null;
        if (values.TryGetValue("quadro", out var frameText))
        {
            if (mode != RunwayMode.Gancho) return (null, "\"quadro:\" só vale no modo gancho.");
            if (ParseTime(frameText) is not { } f) return (null, "quadro deve ser o segundo do vídeo (ex.: 4.5 ou 00:04).");
            frame = f;
        }

        double? start = null, end = null;
        if (values.TryGetValue("trecho", out var range))
        {
            if (mode != RunwayMode.Editar) return (null, "\"trecho:\" só vale no modo editar.");
            var parts = range.Split('-', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || ParseTime(parts[0]) is not { } a || ParseTime(parts[1]) is not { } b || b <= a)
            {
                return (null, "trecho deve ser início-fim em segundos ou mm:ss (ex.: 12-30 ou 00:12-00:30).");
            }

            if (b - a < 2 || b - a > 30) return (null, $"o trecho tem {b - a:0.#} s; o Runway edita de 2 a 30 s.");
            (start, end) = (a, b);
        }

        var splice = start is not null;
        if (values.TryGetValue("substituir", out var spliceText))
        {
            switch (Normalize(spliceText))
            {
                case "sim" or "s": splice = true; break;
                case "nao" or "n": splice = false; break;
                default: return (null, "substituir deve ser sim ou nao.");
            }

            if (mode != RunwayMode.Editar) return (null, "\"substituir:\" só vale no modo editar.");
            if (splice && start is null) return (null, "\"substituir: sim\" precisa de um \"trecho:\".");
        }

        return (new RunwayOrder(mode, prompt, duration, vertical, high, frame, start, end, splice), null);
    }

    private static readonly HashSet<string> Keys = ["modo", "prompt", "duracao", "formato", "qualidade", "quadro", "trecho", "substituir"];

    /// <summary>Segundos em "12", "12.5", "12,5", "00:12" ou "1:02:03".</summary>
    internal static double? ParseTime(string text)
    {
        text = text.Trim().TrimEnd('s', 'S').Replace(',', '.');
        var parts = text.Split(':');
        if (parts.Length > 3) return null;
        double total = 0;
        foreach (var part in parts)
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || v < 0) return null;
            total = total * 60 + v;
        }

        return total;
    }

    private static string Normalize(string text)
    {
        var decomposed = text.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        return new string(decomposed.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray());
    }
}

/// <summary>Como o pedido vai ao Runway: endpoint, modelo, proporção, duração e custo previsto.</summary>
public sealed record RunwayPlan(string Endpoint, string Model, string? Ratio, int Seconds, int Credits)
{
    /// <summary>Créditos por segundo de cada modelo (tabela de preços do Runway, dez/2026).</summary>
    public static int CreditsPerSecond(string model) => model switch
    {
        "gen4_turbo" => 5,
        "gen4.5" => 12,
        "aleph2" => 28,
        _ => throw new ArgumentOutOfRangeException(nameof(model), model, null),
    };

    public static int Estimate(string model, double seconds)
    {
        var credits = (int)Math.Ceiling(CreditsPerSecond(model) * Math.Ceiling(seconds));
        return model == "aleph2" ? Math.Max(56, credits) : credits;
    }

    /// <summary>
    /// Gancho e broll com imagem: image_to_video (rápida = gen4_turbo, alta = gen4.5). Broll só com texto: text_to_video
    /// (só o gen4.5 aceita). Editar: video_to_video com o aleph2.
    /// </summary>
    public static RunwayPlan For(RunwayOrder order, bool hasImage, bool vertical, double? clipSeconds)
    {
        var ratio = vertical ? "720:1280" : "1280:720";
        switch (order.Mode)
        {
            case RunwayMode.Editar:
            {
                var seconds = (int)Math.Ceiling(clipSeconds ?? 0);
                return new RunwayPlan("video_to_video", "aleph2", null, seconds, Estimate("aleph2", seconds));
            }
            case RunwayMode.Gancho:
            case RunwayMode.Broll when hasImage:
            {
                var model = order.HighQuality ? "gen4.5" : "gen4_turbo";
                var seconds = order.Duration ?? (order.Mode == RunwayMode.Gancho ? 3 : 5);
                return new RunwayPlan("image_to_video", model, ratio, seconds, Estimate(model, seconds));
            }
            default:
            {
                var seconds = order.Duration ?? 5;
                return new RunwayPlan("text_to_video", "gen4.5", ratio, seconds, Estimate("gen4.5", seconds));
            }
        }
    }

    public object Body(string prompt, string? mediaUri) => Endpoint switch
    {
        "video_to_video" => new { model = Model, videoUri = mediaUri, promptText = prompt },
        "image_to_video" => new { model = Model, promptImage = mediaUri, promptText = prompt, ratio = Ratio, duration = Seconds },
        _ => (object)new { model = Model, promptText = prompt, ratio = Ratio, duration = Seconds },
    };
}
