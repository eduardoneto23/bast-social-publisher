using System.Text;
using System.Text.Json;
using Bast.Application;
using Bast.Application.Import;
using Bast.Application.Persistence;
using Bast.Application.Runway;
using Bast.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bast.Connectors.Runway;

/// <summary>
/// Pedidos ao Runway pela pasta "00 - RUNWAY": cada subpasta com um pedido.txt (e, conforme o modo, um vídeo ou uma
/// imagem) é um pedido. O andamento fica no runway.json da própria pasta, e o resultado em "resultado".
///
/// Regras de dinheiro: nada vai ao Runway sem pedido.txt; um pedido acima do teto por pedido é recusado antes do envio;
/// acima do teto do dia, espera o dia seguinte. A intenção é gravada antes de criar a tarefa: se a conexão cair sem
/// resposta, o pedido vira erro "incerto" e nunca é repetido sozinho (para não pagar duas vezes).
/// </summary>
public sealed class RunwayStudio(
    Workspace workspace,
    RunwayAuth auth,
    RunwayClient client,
    IRunwayMedia media,
    IVideoAnalyzer analyzer,
    IDbContextFactory<BastDbContext> factory,
    BastOptions bast,
    IOptions<RunwayOptions> options,
    TimeProvider time,
    ILogger<RunwayStudio> logger)
{
    public const string FolderName = "00 - RUNWAY";
    public const string StateFile = "runway.json";
    public const string OkFile = "RUNWAY-OK.txt";
    public const string ErrorFile = "RUNWAY-ERRO.txt";
    public const string ResultFolder = "resultado";
    public const string WorkFolder = "trabalho";
    private const string ReadMe = "LEIA-ME.txt";
    private const int MaxTransientAttempts = 6;

    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".webp"];
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private RunwayOptions Options => options.Value;
    private DateTime Now => time.GetUtcNow().UtcDateTime;
    public string Root => Path.Combine(workspace.Root, FolderName);
    private string LedgerPath => Path.Combine(workspace.SystemPath, "runway", "gastos.json");

    public void EnsureFolder()
    {
        Directory.CreateDirectory(Root);
        var readMe = Path.Combine(Root, ReadMe);
        if (!File.Exists(readMe)) File.WriteAllText(readMe, ReadMeText, Encoding.UTF8);
    }

    /// <summary>Um ciclo: avança cada pedido um passo. Devolve verdadeiro se algum pedido andou.</summary>
    public async Task<bool> RunCycleAsync(CancellationToken ct)
    {
        EnsureFolder();
        if (!auth.IsConfigured) return false;
        var worked = false;
        foreach (var folder in Directory.EnumerateDirectories(Root).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            if (Path.GetFileName(folder).StartsWith('_')) continue;
            try
            {
                worked |= await ProcessAsync(folder, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Runway: falha no pedido {Folder}; nova tentativa no próximo ciclo.", Path.GetFileName(folder));
            }
        }

        return worked;
    }

    public sealed record RequestView(string Folder, string State, string? Message, int? Credits, double? Charged, double? Progress, string? Model);

    public sealed record Overview(bool Connected, string Folder, int SpentToday, int DailyCredits, int MaxCreditsPerRequest, IReadOnlyList<RequestView> Requests);

    public Overview GetOverview()
    {
        var requests = new List<RequestView>();
        if (Directory.Exists(Root))
        {
            foreach (var folder in Directory.EnumerateDirectories(Root).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                if (Path.GetFileName(folder).StartsWith('_') || !File.Exists(Path.Combine(folder, RunwayOrder.FileName))) continue;
                var s = Load(folder);
                requests.Add(new RequestView(Path.GetFileName(folder), s?.Estado ?? "novo", s?.Mensagem, s?.CreditosPrevistos, s?.CreditosCobrados,
                    s?.Progresso, s?.Modelo));
            }
        }

        return new Overview(auth.IsConfigured, Root, SpentToday(), Options.DailyCredits, Options.MaxCreditsPerRequest, requests);
    }

    private async Task<bool> ProcessAsync(string folder, CancellationToken ct)
    {
        if (!File.Exists(Path.Combine(folder, RunwayOrder.FileName))) return false;
        var state = Load(folder);
        switch (state?.Estado)
        {
            case null:
                return await StartAsync(folder, null, ct);
            case States.Invalid when LatestUserWrite(folder) > state.ErroEmUtc:
                return await StartAsync(folder, null, ct);
            case States.Waiting when state.TentarDepoisUtc is null || Now >= state.TentarDepoisUtc:
                return await StartAsync(folder, state, ct);
            case States.Sending:
                // Caiu entre gravar a intenção e receber a resposta: a tarefa pode existir (e cobrar). Nunca repete sozinho.
                Fail(folder, state, "O serviço parou no meio do envio ao Runway e não se sabe se a tarefa foi criada. Confira em " +
                                    "dev.runwayml.com antes de pedir de novo.", States.Error);
                await NotifyAsync($"runway:{Path.GetFileName(folder)}:{state.CriadoEmUtc:yyyyMMddHHmmss}:incerto",
                    $"⚠️ Runway: o pedido \"{Path.GetFileName(folder)}\" ficou com resultado incerto. Confira no portal do Runway antes de refazer.", ct);
                return true;
            case States.Processing:
                return await PollAsync(folder, state, ct);
            default:
                return false;
        }
    }

    private async Task<bool> StartAsync(string folder, RunwayState? previous, CancellationToken ct)
    {
        // Pasta ainda sendo copiada ou o pedido.txt sendo escrito: espera ficar parada.
        if (LatestUserWrite(folder) > Now - TimeSpan.FromSeconds(Math.Max(1, bast.StabilitySeconds))) return false;
        var name = Path.GetFileName(folder);
        File.Delete(Path.Combine(folder, ErrorFile));

        var (order, error) = RunwayOrder.Parse(await File.ReadAllTextAsync(Path.Combine(folder, RunwayOrder.FileName), ct));
        if (order is null) return Invalid(folder, $"pedido.txt: {error}");

        var files = Directory.EnumerateFiles(folder).ToList();
        var videos = files.Where(f => bast.VideoExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)).ToList();
        var images = files.Where(f => ImageExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)).ToList();
        if (videos.Count > 1) return Invalid(folder, "há mais de um vídeo na pasta: deixe só o vídeo do pedido.");
        if (images.Count > 1) return Invalid(folder, "há mais de uma imagem na pasta: deixe só a imagem do pedido.");
        var video = videos.FirstOrDefault();
        var image = images.FirstOrDefault();
        if (order.Mode is RunwayMode.Gancho or RunwayMode.Editar && video is null)
        {
            return Invalid(folder, $"o modo {order.Mode.ToString().ToLowerInvariant()} precisa do vídeo na pasta.");
        }

        VideoAnalysis? info = null;
        if (video is not null && order.Mode != RunwayMode.Broll)
        {
            var analysis = await analyzer.AnalyzeAsync(video, ct);
            if (analysis.Analysis is null) return Invalid(folder, $"não foi possível ler o vídeo ({analysis.Error}).");
            info = analysis.Analysis;
        }

        var vertical = info is not null ? info.Height >= info.Width : order.Vertical ?? true;
        double? clipSeconds = null;
        if (order.Mode == RunwayMode.Gancho && order.FrameAt >= info!.DurationSeconds)
        {
            return Invalid(folder, $"quadro {order.FrameAt:0.#} s passa do fim do vídeo ({info.DurationSeconds:0.#} s).");
        }

        if (order.Mode == RunwayMode.Editar)
        {
            if (order.RangeEnd is { } end && end > info!.DurationSeconds + 0.05)
            {
                return Invalid(folder, $"o trecho termina em {end:0.#} s, mas o vídeo tem {info.DurationSeconds:0.#} s.");
            }

            clipSeconds = order.RangeStart is { } s && order.RangeEnd is { } e ? e - s : info!.DurationSeconds;
            if (clipSeconds is < 2 or > 30)
            {
                return Invalid(folder, $"o vídeo tem {clipSeconds:0.#} s; o Runway edita de 2 a 30 s. Use \"trecho: início-fim\".");
            }
        }

        var plan = RunwayPlan.For(order, image is not null, vertical, clipSeconds);
        if (Options.DailyCredits <= 0) return Invalid(folder, "o Runway está desligado (Runway:DailyCredits = 0).");
        if (plan.Credits > Options.MaxCreditsPerRequest)
        {
            return Invalid(folder, $"o pedido custaria cerca de {plan.Credits} créditos (US$ {plan.Credits / 100.0:0.00}), acima do teto de " +
                                   $"{Options.MaxCreditsPerRequest} por pedido. Diminua a duração ou suba Runway:MaxCreditsPerRequest.");
        }

        var spent = SpentToday();
        if (spent + plan.Credits > Options.DailyCredits)
        {
            var tomorrow = time.GetLocalNow().Date.AddDays(1);
            var resume = new DateTimeOffset(tomorrow, time.GetLocalNow().Offset).UtcDateTime;
            Save(folder, new RunwayState
            {
                Estado = States.Waiting,
                TentarDepoisUtc = resume,
                CreditosPrevistos = plan.Credits,
                Modelo = plan.Model,
                Mensagem = $"Teto do dia atingido ({spent} de {Options.DailyCredits} créditos). O pedido sai sozinho amanhã.",
            });
            return false;
        }

        // Mídia de entrada: quadro do vídeo (gancho), cópia leve do trecho (editar) ou a imagem como está (broll).
        string? input = null;
        var work = Path.Combine(folder, WorkFolder);
        if (order.Mode == RunwayMode.Gancho)
        {
            input = Path.Combine(work, "quadro.jpg");
            if (await media.ExtractFrameAsync(video!, order.FrameAt ?? 0, input, ct) is { } mediaError) return Invalid(folder, mediaError);
        }
        else if (order.Mode == RunwayMode.Editar)
        {
            input = Path.Combine(work, "entrada.mp4");
            if (await media.PrepareClipAsync(video!, order.RangeStart, order.RangeEnd, input, ct) is { } mediaError) return Invalid(folder, mediaError);
        }
        else if (image is not null)
        {
            input = image;
        }

        var attempts = (previous?.Tentativas ?? 0) + 1;
        var key = auth.Key!;
        string? uri = null;
        try
        {
            if (input is not null) uri = await client.UploadAsync(key, input, ct);
        }
        catch (RunwayException ex)
        {
            return await TransientAsync(folder, plan, attempts, ex, ct);
        }

        var state = new RunwayState
        {
            Estado = States.Sending,
            Modo = order.Mode.ToString().ToLowerInvariant(),
            Modelo = plan.Model,
            Endpoint = plan.Endpoint,
            CreditosPrevistos = plan.Credits,
            CriadoEmUtc = Now,
            Video = video is null ? null : Path.GetFileName(video),
            TrechoInicio = order.RangeStart,
            TrechoFim = order.RangeEnd,
            Substituir = order.Splice,
            Tentativas = attempts,
            Mensagem = "Enviando ao Runway.",
        };
        Save(folder, state);

        try
        {
            var created = await client.CreateTaskAsync(key, plan.Endpoint, plan.Body(order.Prompt, uri), ct);
            state.Estado = States.Processing;
            state.Tarefa = created.Id;
            if (created.EstimatedCredits is { } estimate) state.CreditosPrevistos = (int)Math.Ceiling(estimate);
            state.Mensagem = "Na fila do Runway.";
            Save(folder, state);
            Spend(created.Id, name, state.CreditosPrevistos);
            logger.LogInformation("Runway: pedido {Folder} criado ({Model}, ~{Credits} créditos).", name, plan.Model, state.CreditosPrevistos);
            return true;
        }
        catch (RunwayException ex) when (!ex.Reached)
        {
            // Sem resposta: a tarefa pode ter sido criada. Conta o gasto previsto e não repete.
            Spend("incerto-" + name + "-" + Now.Ticks, name, plan.Credits);
            Fail(folder, state, $"O Runway não respondeu ao pedido ({ex.Message}) e não se sabe se a tarefa foi criada. Confira em " +
                                "dev.runwayml.com antes de pedir de novo.", States.Error);
            await NotifyAsync($"runway:{name}:{Now:yyyyMMddHHmmss}:incerto",
                $"⚠️ Runway: o pedido \"{name}\" ficou com resultado incerto. Confira no portal do Runway antes de refazer.", ct);
            return true;
        }
        catch (RunwayException ex)
        {
            return await TransientAsync(folder, plan, attempts, ex, ct);
        }
    }

    /// <summary>Recusa com resposta do Runway (nada foi criado): espera e tenta de novo, ou vira erro se não adianta.</summary>
    private async Task<bool> TransientAsync(string folder, RunwayPlan plan, int attempts, RunwayException ex, CancellationToken ct)
    {
        var name = Path.GetFileName(folder);
        if (ex is RunwayAuthException)
        {
            Save(folder, new RunwayState
            {
                Estado = States.Waiting, TentarDepoisUtc = Now.AddMinutes(30), CreditosPrevistos = plan.Credits, Modelo = plan.Model,
                Tentativas = attempts - 1, Mensagem = "O Runway recusou a chave: conecte de novo com scripts\\connect-runway.ps1.",
            });
            await NotifyAsync($"runway:chave:{Now:yyyyMMdd}", "🔑 Runway: a chave da API foi recusada. Rode scripts\\connect-runway.ps1.", ct);
            return false;
        }

        if (!ex.Retryable || attempts >= MaxTransientAttempts)
        {
            var state = new RunwayState { CreditosPrevistos = plan.Credits, Modelo = plan.Model, Tentativas = attempts };
            Fail(folder, state, $"O Runway recusou o pedido: {ex.Message}.", States.Error);
            await NotifyAsync($"runway:{name}:{Now:yyyyMMddHHmm}:recusado", $"❌ Runway: o pedido \"{name}\" foi recusado ({ex.Message}).", ct);
            return true;
        }

        Save(folder, new RunwayState
        {
            Estado = States.Waiting, TentarDepoisUtc = Now.AddMinutes(5 * attempts), CreditosPrevistos = plan.Credits, Modelo = plan.Model,
            Tentativas = attempts, Mensagem = $"Tentativa {attempts} sem sucesso ({ex.Message}). Nova tentativa em {5 * attempts} min.",
        });
        return false;
    }

    private async Task<bool> PollAsync(string folder, RunwayState state, CancellationToken ct)
    {
        var poll = TimeSpan.FromSeconds(Math.Max(5, Options.PollSeconds));
        if (state.UltimaConsultaUtc is { } lastPoll && Now - lastPoll < poll) return false;
        var name = Path.GetFileName(folder);

        RunwayTask task;
        try
        {
            task = await client.GetTaskAsync(auth.Key!, state.Tarefa!, ct);
        }
        catch (RunwayException ex)
        {
            state.UltimaConsultaUtc = Now;
            state.Mensagem = $"Sem notícia do Runway agora ({ex.Message}); consulta de novo em instantes.";
            Save(folder, state);
            return false;
        }

        state.UltimaConsultaUtc = Now;
        state.Progresso = task.Progress;
        if (!task.Finished)
        {
            if (Now - state.CriadoEmUtc > TimeSpan.FromMinutes(Options.TaskTimeoutMinutes))
            {
                Fail(folder, state, $"A tarefa passou de {Options.TaskTimeoutMinutes} min sem terminar (último estado: {task.Status}).", States.Error);
                await NotifyAsync($"runway:{state.Tarefa}:prazo", $"⏱️ Runway: o pedido \"{name}\" passou do prazo sem terminar.", ct);
                return true;
            }

            state.Mensagem = task.Status switch
            {
                "THROTTLED" => "Na fila do Runway (limite de tarefas simultâneas da conta).",
                "RUNNING" => task.Progress is { } p ? $"Gerando no Runway ({p:P0})." : "Gerando no Runway.",
                _ => "Na fila do Runway.",
            };
            Save(folder, state);
            return false;
        }

        if (task.Cost is { } cost)
        {
            state.CreditosCobrados = cost;
            Spend(state.Tarefa!, name, (int)Math.Ceiling(cost));
        }

        if (task.Status != "SUCCEEDED" || task.Output.Count == 0)
        {
            var reason = task.Status == "CANCELLED" ? "A tarefa foi cancelada no Runway." : FailureText(task.FailureCode, task.Failure);
            Fail(folder, state, reason, States.Error);
            await NotifyAsync($"runway:{state.Tarefa}:falhou", $"❌ Runway: o pedido \"{name}\" falhou. {reason}", ct);
            return true;
        }

        // Resultado: o clipe do Runway e, conforme o modo, o vídeo já montado.
        var stem = state.Video is { } v ? Path.GetFileNameWithoutExtension(v) : name;
        var results = Path.Combine(folder, ResultFolder);
        var clip = Path.Combine(results, $"{Sanitize(stem)} - runway {state.Modo}.mp4");
        try
        {
            await client.DownloadAsync(task.Output[0], clip, ct);
        }
        catch (RunwayException ex)
        {
            state.Mensagem = $"Pronto no Runway, mas o download falhou ({ex.Message}); nova tentativa em instantes.";
            Save(folder, state);
            return false;
        }

        state.Arquivos = [Path.GetRelativePath(folder, clip)];
        string? warning = null;
        var source = state.Video is null ? null : Path.Combine(folder, state.Video);
        if (state.Modo == "gancho" && source is not null)
        {
            var final = Path.Combine(results, $"{Sanitize(stem)} - com gancho.mp4");
            warning = await media.PrependAsync(clip, source, final, ct);
            if (warning is null) state.Arquivos.Add(Path.GetRelativePath(folder, final));
        }
        else if (state.Modo == "editar" && state.Substituir && source is not null && state.TrechoInicio is { } a && state.TrechoFim is { } b)
        {
            var final = Path.Combine(results, $"{Sanitize(stem)} - editado.mp4");
            warning = await media.SpliceAsync(source, clip, a, b, final, ct);
            if (warning is null) state.Arquivos.Add(Path.GetRelativePath(folder, final));
        }

        state.Estado = States.Done;
        state.Mensagem = warning is null
            ? "Pronto."
            : $"Pronto, mas a montagem do vídeo final falhou ({warning}). O clipe do Runway está em \"{ResultFolder}\".";
        Save(folder, state);
        await File.WriteAllTextAsync(Path.Combine(folder, OkFile),
            $"Pedido concluído em {time.GetLocalNow():dd/MM/yyyy HH:mm}.\r\n" +
            $"Modelo: {state.Modelo}. Créditos cobrados: {(state.CreditosCobrados is { } c ? c.ToString("0") : "não informado")}.\r\n\r\n" +
            "Arquivos:\r\n" + string.Join("\r\n", state.Arquivos.Select(f => "  " + f)) + "\r\n" +
            (warning is null ? "" : $"\r\nAviso: {state.Mensagem}\r\n") +
            "\r\nConfira o resultado antes de usar. Para publicar, coloque o vídeo final numa pasta nova em 00 - THUMB VERTICAL\r\n" +
            "(ou 00 - THUMB) com a legenda.txt, como qualquer vídeo aprovado.\r\n", Encoding.UTF8, ct);
        await NotifyAsync($"runway:{state.Tarefa}:pronto",
            $"🎬 Runway: o pedido \"{name}\" está pronto ({state.CreditosCobrados?.ToString("0") ?? "?"} créditos). Confira em {FolderName}\\{name}\\{ResultFolder}." +
            (warning is null ? "" : " A montagem do vídeo final falhou; o clipe está lá."), ct);
        logger.LogInformation("Runway: pedido {Folder} pronto.", name);
        return true;
    }

    /// <summary>Texto do motivo da falha (códigos documentados pelo Runway).</summary>
    internal static string FailureText(string? code, string? failure)
    {
        var detail = string.IsNullOrWhiteSpace(failure) ? "" : $" ({failure})";
        if (code is null) return "O Runway não informou o motivo" + detail + ". Pode pedir de novo.";
        if (code.StartsWith("SAFETY", StringComparison.Ordinal) || code == "INPUT_PREPROCESSING.SAFETY.TEXT")
        {
            return "A moderação do Runway recusou o pedido (texto, imagem ou vídeo). Mude o prompt ou a mídia; repetir igual não adianta.";
        }

        if (code.StartsWith("INTERNAL.BAD_OUTPUT", StringComparison.Ordinal))
        {
            return "O Runway não conseguiu um resultado bom. Simplifique o prompt e evite logos, marcas d'água ou texto na imagem.";
        }

        if (code == "ASSET.INVALID") return "O Runway não aceitou a mídia (tamanho, duração ou formato)" + detail + ".";
        if (code == "THIRD_PARTY.UNAVAILABLE") return "O modelo estava indisponível no Runway. Peça de novo mais tarde.";
        return $"O Runway falhou ({code}){detail}. Pode pedir de novo.";
    }

    private bool Invalid(string folder, string message)
    {
        Fail(folder, new RunwayState(), message, States.Invalid);
        return false;
    }

    private void Fail(string folder, RunwayState state, string message, string estado)
    {
        state.Estado = estado;
        state.Mensagem = message;
        state.ErroEmUtc = Now;
        Save(folder, state);
        var how = estado == States.Invalid
            ? "Corrija o pedido.txt (ou os arquivos) e salve: o sistema tenta de novo sozinho, sem gastar créditos até lá."
            : "Para pedir de novo (gasta créditos de novo), apague o runway.json e este arquivo.";
        File.WriteAllText(Path.Combine(folder, ErrorFile), $"{message}\r\n\r\n{how}\r\n", Encoding.UTF8);
    }

    private async Task NotifyAsync(string dedupKey, string text, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await NotificationOutbox.AddAsync(db, NotificationKind.RunwayAlert, dedupKey.Length > 100 ? dedupKey[..100] : dedupKey, text, Now, ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Última alteração feita pelo usuário na pasta (ignora o que o próprio sistema grava).</summary>
    private static DateTime LatestUserWrite(string folder) =>
        Directory.EnumerateFiles(folder)
            .Where(f => Path.GetFileName(f) is not (StateFile or OkFile or ErrorFile) && !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            .Select(File.GetLastWriteTimeUtc)
            .DefaultIfEmpty(DateTime.MinValue)
            .Max();

    private static string Sanitize(string name) =>
        string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();

    // ---- runway.json ----

    internal static class States
    {
        public const string Invalid = "pedido-invalido";
        public const string Waiting = "aguardando";
        public const string Sending = "enviando";
        public const string Processing = "processando";
        public const string Done = "pronto";
        public const string Error = "erro";
    }

    internal sealed class RunwayState
    {
        public string Estado { get; set; } = "";
        public string? Mensagem { get; set; }
        public string? Modo { get; set; }
        public string? Modelo { get; set; }
        public string? Endpoint { get; set; }
        public string? Tarefa { get; set; }
        public int CreditosPrevistos { get; set; }
        public double? CreditosCobrados { get; set; }
        public double? Progresso { get; set; }
        public int Tentativas { get; set; }
        public string? Video { get; set; }
        public double? TrechoInicio { get; set; }
        public double? TrechoFim { get; set; }
        public bool Substituir { get; set; }
        public DateTime? CriadoEmUtc { get; set; }
        public DateTime? UltimaConsultaUtc { get; set; }
        public DateTime? TentarDepoisUtc { get; set; }
        public DateTime? ErroEmUtc { get; set; }
        public List<string> Arquivos { get; set; } = [];
    }

    internal static RunwayState? Load(string folder)
    {
        var path = Path.Combine(folder, StateFile);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<RunwayState>(File.ReadAllText(path), Json);
        }
        catch (JsonException)
        {
            // Arquivo estragado (editado à mão): tratado como erro, nunca como pedido novo, para não pagar de novo.
            return new RunwayState { Estado = States.Error, Mensagem = "runway.json ilegível. Apague-o para pedir de novo." };
        }
    }

    private static void Save(string folder, RunwayState state)
    {
        var path = Path.Combine(folder, StateFile);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(state, Json));
        File.Move(tmp, path, overwrite: true);
    }

    // ---- gastos do dia (SYSTEM\runway\gastos.json) ----

    private sealed record LedgerEntry(string Data, string Tarefa, string Pedido, int Creditos);

    private int SpentToday()
    {
        var today = time.GetLocalNow().ToString("yyyy-MM-dd");
        return LoadLedger().Where(e => e.Data == today).Sum(e => e.Creditos);
    }

    /// <summary>Registra (ou corrige, pela tarefa) o gasto de um pedido.</summary>
    private void Spend(string task, string request, int credits)
    {
        var ledger = LoadLedger();
        var existing = ledger.FindIndex(e => e.Tarefa == task);
        var entry = new LedgerEntry(existing >= 0 ? ledger[existing].Data : time.GetLocalNow().ToString("yyyy-MM-dd"), task, request, credits);
        if (existing >= 0) ledger[existing] = entry;
        else ledger.Add(entry);

        // Só os últimos 90 dias.
        var cutoff = time.GetLocalNow().AddDays(-90).ToString("yyyy-MM-dd");
        ledger.RemoveAll(e => string.CompareOrdinal(e.Data, cutoff) < 0);
        Directory.CreateDirectory(Path.GetDirectoryName(LedgerPath)!);
        var tmp = LedgerPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(ledger, Json));
        File.Move(tmp, LedgerPath, overwrite: true);
    }

    private List<LedgerEntry> LoadLedger()
    {
        if (!File.Exists(LedgerPath)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<LedgerEntry>>(File.ReadAllText(LedgerPath), Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private const string ReadMeText =
        "PEDIDOS AO RUNWAY (vídeo por IA, pago por créditos)\r\n" +
        "\r\n" +
        "Cada pedido é uma pasta aqui dentro com um arquivo pedido.txt. Nada vai ao Runway sem ele.\r\n" +
        "\r\n" +
        "MODOS\r\n" +
        "  gancho  Coloque o vídeo (ex.: o corte vertical) na pasta. O Runway anima um quadro dele e o clipe gerado\r\n" +
        "          entra ANTES do vídeo. Resultado: \"<vídeo> - com gancho.mp4\".\r\n" +
        "  broll   Clipe avulso. Com uma imagem na pasta, ele parte da imagem; sem imagem, só do texto.\r\n" +
        "  editar  Coloque o vídeo na pasta. O Runway altera o trecho (até 30 s) conforme o prompt. Com \"trecho:\",\r\n" +
        "          o trecho editado volta para dentro do vídeo inteiro (\"<vídeo> - editado.mp4\"), com o som original.\r\n" +
        "\r\n" +
        "EXEMPLO DE pedido.txt\r\n" +
        "  modo: gancho\r\n" +
        "  prompt: câmera lenta cinematográfica, explosão ao fundo, a câmera se aproxima do personagem\r\n" +
        "  duracao: 3          (2 a 10 s; gancho e broll)\r\n" +
        "  qualidade: rapida   (rapida = 5 créditos/s; alta = 12 créditos/s)\r\n" +
        "  quadro: 4.5         (gancho: segundo do vídeo usado como partida; padrão 0)\r\n" +
        "  formato: vertical   (broll: vertical ou horizontal)\r\n" +
        "  trecho: 12-30       (editar: início-fim em segundos)\r\n" +
        "  substituir: sim     (editar: devolver o trecho editado ao vídeo; padrão sim quando há trecho)\r\n" +
        "\r\n" +
        "CUSTO (1 crédito = US$ 0,01)\r\n" +
        "  gancho/broll com imagem: rapida 5/s, alta 12/s. broll só com texto: 12/s. editar: 28/s (mínimo 56).\r\n" +
        "  Os tetos por pedido e por dia ficam na configuração (Runway:MaxCreditsPerRequest e Runway:DailyCredits).\r\n" +
        "\r\n" +
        "ANDAMENTO\r\n" +
        "  runway.json mostra o estado. RUNWAY-OK.txt aparece quando termina; RUNWAY-ERRO.txt explica um erro.\r\n" +
        "  Pedido inválido: corrija o pedido.txt e salve, ele é refeito sozinho. Erro depois do envio: apague\r\n" +
        "  runway.json e RUNWAY-ERRO.txt para pedir de novo (gasta créditos de novo).\r\n" +
        "  Nada daqui é publicado sozinho: confira o resultado e leve para 00 - THUMB VERTICAL (ou 00 - THUMB).\r\n" +
        "  Pastas que começam com \"_\" são ignoradas.\r\n";
}
