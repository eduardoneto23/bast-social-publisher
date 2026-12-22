namespace Bast.Application.Runway;

/// <summary>
/// Operações de mídia (ffmpeg) dos pedidos ao Runway. Cada método devolve nulo quando deu certo e, quando não deu,
/// o motivo em uma frase para o usuário.
/// </summary>
public interface IRunwayMedia
{
    /// <summary>Quadro do vídeo no segundo pedido, em JPEG (imagem de partida do gancho).</summary>
    Task<string?> ExtractFrameAsync(string video, double seconds, string output, CancellationToken ct);

    /// <summary>
    /// Cópia pronta para o Runway: só o trecho pedido (ou o vídeo todo), no máximo 30 quadros por segundo e 1080p.
    /// </summary>
    Task<string?> PrepareClipAsync(string video, double? start, double? end, string output, CancellationToken ct);

    /// <summary>Junta o clipe gerado antes do vídeo, no tamanho e na cadência do vídeo; o clipe entra sem som.</summary>
    Task<string?> PrependAsync(string clip, string video, string output, CancellationToken ct);

    /// <summary>
    /// Troca a imagem do trecho [start, end] do vídeo pelo clipe editado. O som do vídeo original fica inteiro, então a
    /// duração e a sincronia não mudam.
    /// </summary>
    Task<string?> SpliceAsync(string video, string edited, double start, double end, string output, CancellationToken ct);
}
