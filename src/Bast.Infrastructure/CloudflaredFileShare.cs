using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Bast.Application;
using Bast.Application.Publishing;
using Microsoft.Extensions.Logging;

namespace Bast.Infrastructure;

/// <summary>
/// Servidor HTTP local que entrega um único arquivo, num caminho aleatório, só em 127.0.0.1.
/// Qualquer outro caminho responde 404. Não lista pastas e não aceita envio. Atende pedidos parciais
/// (<c>Range: bytes=início-fim</c>, resposta 206), que plataformas usam para baixar vídeo em pedaços ou retomar.
/// Cada pedido é contado (bytes, tempo, completo ou interrompido) para o diagnóstico de busca do vídeo.
/// </summary>
public sealed class SingleFileServer : IDisposable
{
    private readonly HttpListener _listener;
    private readonly string _filePath;
    private readonly string _contentType;
    private readonly CancellationTokenSource _stop = new();
    private readonly Action<string>? _log;
    private int _downloads;
    private int _requests;
    private int _aborted;
    private long _bytesSent;

    private SingleFileServer(HttpListener listener, int port, string filePath, Action<string>? log)
    {
        _log = log;
        _listener = listener;
        _filePath = filePath;
        Port = port;
        PathAndName = "/" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant() + Path.GetExtension(filePath).ToLowerInvariant();
        _contentType = Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".mov" => "video/quicktime",
            ".webm" => "video/webm",
            _ => "video/mp4",
        };
        _ = Task.Run(LoopAsync);
    }

    public int Port { get; }

    /// <summary>Caminho secreto do arquivo, com a barra inicial.</summary>
    public string PathAndName { get; }

    /// <summary>Quantas vezes o arquivo (ou o trecho pedido) foi entregue por completo.</summary>
    public int Downloads => Volatile.Read(ref _downloads);

    /// <summary>Pedidos ao caminho do arquivo (GET e HEAD).</summary>
    public int Requests => Volatile.Read(ref _requests);

    /// <summary>Entregas interrompidas no meio (quem baixava desistiu ou a conexão caiu).</summary>
    public int Aborted => Volatile.Read(ref _aborted);

    /// <summary>Total de bytes entregues.</summary>
    public long BytesSent => Interlocked.Read(ref _bytesSent);

    /// <param name="log">Recebe uma linha por pedido (sem o endereço).</param>
    public static SingleFileServer Start(string filePath, Action<string>? log = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
                return new SingleFileServer(listener, port, filePath, log);
            }
            catch (HttpListenerException) when (attempt < 5)
            {
                listener.Close(); // a porta foi tomada entre a escolha e o uso: tenta outra
            }
        }
    }

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception) when (_stop.IsCancellationRequested || !_listener.IsListening)
            {
                return;
            }
            catch (HttpListenerException)
            {
                continue;
            }

            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var response = context.Response;
        var method = context.Request.HttpMethod;
        var started = Stopwatch.GetTimestamp();
        long sent = 0, expected = 0;
        var status = 0;
        string? range = null;
        var completed = false;
        var counted = false;
        try
        {
            if (context.Request.Url?.AbsolutePath != PathAndName || method is not ("GET" or "HEAD"))
            {
                response.StatusCode = 404;
                return;
            }

            counted = true;
            Interlocked.Increment(ref _requests);
            await using var file = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
            var length = file.Length;
            response.ContentType = _contentType;
            response.AddHeader("Accept-Ranges", "bytes");

            long from = 0, to = length - 1;
            range = context.Request.Headers["Range"];
            if (range is not null)
            {
                if (!TryParseRange(range, length, out from, out to))
                {
                    status = response.StatusCode = 416;
                    response.AddHeader("Content-Range", $"bytes */{length}");
                    return;
                }

                status = response.StatusCode = 206;
                response.AddHeader("Content-Range", $"bytes {from}-{to}/{length}");
            }
            else
            {
                status = response.StatusCode = 200;
            }

            expected = to - from + 1;
            response.ContentLength64 = expected;
            if (method == "GET")
            {
                file.Position = from;
                var buffer = new byte[1 << 16];
                while (sent < expected)
                {
                    var read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, expected - sent)), _stop.Token);
                    if (read == 0) break;
                    await response.OutputStream.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
                    sent += read;
                }

                completed = sent == expected;
                if (completed) Interlocked.Increment(ref _downloads);
            }
            else
            {
                completed = true;
            }
        }
        catch (Exception)
        {
            // Quem pediu desistiu no meio, ou o servidor foi fechado: registrado abaixo como interrompido.
        }
        finally
        {
            try { response.Close(); } catch (Exception) { }
            if (counted)
            {
                Interlocked.Add(ref _bytesSent, sent);
                if (!completed) Interlocked.Increment(ref _aborted);
                var seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
                var agent = context.Request.UserAgent is { Length: > 0 } ua ? (ua.Length > 80 ? ua[..80] : ua) : "sem user-agent";
                var part = range is null ? "inteiro" : "trecho " + range;
                var end = completed ? "completo" : "INTERROMPIDO";
                _log?.Invoke(string.Create(CultureInfo.InvariantCulture,
                    $"{method} {status} {part} · {sent / 1048576.0:0.0} de {expected / 1048576.0:0.0} MB em {seconds:0.0} s · {end} · {agent}"));
            }
        }
    }

    /// <summary>Um único intervalo: "bytes=a-b", "bytes=a-" ou "bytes=-n" (últimos n bytes).</summary>
    public static bool TryParseRange(string header, long length, out long from, out long to)
    {
        from = 0;
        to = length - 1;
        if (length <= 0 || !header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return false;
        var spec = header[6..].Trim();
        if (spec.Contains(',')) return false; // vários intervalos: não atendido
        var dash = spec.IndexOf('-');
        if (dash < 0) return false;
        var left = spec[..dash].Trim();
        var right = spec[(dash + 1)..].Trim();
        if (left.Length == 0)
        {
            if (!long.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out var suffix) || suffix <= 0) return false;
            from = Math.Max(0, length - suffix);
            return true;
        }

        if (!long.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out from) || from >= length) return false;
        if (right.Length == 0) return true;
        if (!long.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out to) || to < from) return false;
        to = Math.Min(to, length - 1);
        return true;
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _listener.Close(); } catch (Exception) { }
        _stop.Dispose();
    }
}

/// <summary>
/// Endereço público temporário pelo túnel rápido do Cloudflare (cloudflared, sem conta). Cada
/// compartilhamento abre um túnel próprio com nome aleatório, que só alcança o <see cref="SingleFileServer"/>
/// daquele arquivo, e é fechado quando a plataforma termina de buscar ou após 30 minutos.
/// O endereço nunca vai para os logs.
/// </summary>
public sealed partial class CloudflaredFileShare(BastOptions options, Workspace workspace, ILogger<CloudflaredFileShare> logger)
    : IPublicFileShare, IAsyncDisposable
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReachTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(10);
    private static readonly HttpClient Probe = new() { Timeout = TimeSpan.FromSeconds(10) };

    private sealed class Share(Process process, SingleFileServer server, string filePath, string url, CancellationTokenSource expiry)
    {
        public Process Process { get; } = process;
        public SingleFileServer Server { get; } = server;
        public string FilePath { get; } = filePath;
        public string Url { get; } = url;
        public CancellationTokenSource Expiry { get; } = expiry;
        public bool Alive => !Process.HasExited;
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Guid, Share> _shares = [];

    public string ExecutablePath => string.IsNullOrWhiteSpace(options.CloudflaredPath)
        ? Path.Combine(workspace.SystemPath, "tools", "cloudflared.exe")
        : options.CloudflaredPath;

    public async Task<PublicFileShareResult> ShareAsync(Guid key, string filePath, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_shares.TryGetValue(key, out var existing))
            {
                if (existing.Alive && existing.FilePath == filePath) return PublicFileShareResult.Opened(existing.Url);
                Close(key, existing);
            }

            var exe = ExecutablePath;
            if (!File.Exists(exe))
            {
                return PublicFileShareResult.NotInstalled(
                    $"O cloudflared não foi encontrado em {exe}. Ele é necessário para o Threads buscar o vídeo; veja docs/CONECTAR-THREADS.md.");
            }

            if (!File.Exists(filePath)) return PublicFileShareResult.Failed("O arquivo do vídeo não foi encontrado.");

            var name = Path.GetFileName(filePath);
            var server = SingleFileServer.Start(filePath, line => logger.LogInformation("Link temporário ({File}): {Request}", name, line));
            var (process, publicHost, problem) = await StartTunnelAsync(exe, server.Port, ct);
            if (process is null)
            {
                server.Dispose();
                return PublicFileShareResult.Failed(problem!);
            }

            var expiry = new CancellationTokenSource(Lifetime);
            var share = new Share(process, server, filePath, publicHost + server.PathAndName, expiry);
            _shares[key] = share;
            expiry.Token.Register(() => _ = StopAsync(key));
            var reachable = await WaitReachableAsync(share.Url, ct);
            logger.LogInformation("Link temporário do vídeo aberto pelo túnel do Cloudflare ({State}).",
                reachable is { } after ? $"respondendo pela internet em {after.TotalSeconds:0} s" : "ainda sem resposta pela internet");
            return PublicFileShareResult.Opened(share.Url);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(Guid key)
    {
        await _gate.WaitAsync();
        try
        {
            if (_shares.TryGetValue(key, out var share)) Close(key, share);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Close(Guid key, Share share)
    {
        _shares.Remove(key);
        try { if (!share.Process.HasExited) share.Process.Kill(entireProcessTree: true); } catch (Exception) { }
        share.Process.Dispose();
        var server = share.Server;
        server.Dispose();
        share.Expiry.Dispose();
        logger.LogInformation("Link temporário do vídeo fechado: {Requests} pedido(s), {Downloads} completo(s), {Aborted} interrompido(s), {Mb:0.0} MB entregues.",
            server.Requests, server.Downloads, server.Aborted, server.BytesSent / 1048576.0);
    }

    /// <summary>
    /// O túnel registrado ainda pode levar alguns segundos para responder em todas as regiões do Cloudflare; o Buffer
    /// busca o vídeo no mesmo instante em que recebe o link (primeira falha real: "Video could not be read from its URL"
    /// um segundo depois do registro). Espera o endereço responder por fora e mais uma folga antes de entregá-lo.
    /// </summary>
    private static async Task<TimeSpan?> WaitReachableAsync(string url, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < ReachTimeout)
        {
            try
            {
                using var head = new HttpRequestMessage(HttpMethod.Head, url);
                using var response = await Probe.SendAsync(head, ct);
                if (response.IsSuccessStatusCode)
                {
                    var after = Stopwatch.GetElapsedTime(started);
                    await Task.Delay(Settle, ct);
                    return after;
                }
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { }

            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }

        return null;
    }

    private async Task<(Process? Process, string? PublicHost, string? Problem)> StartTunnelAsync(string exe, int port, CancellationToken ct)
    {
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var arg in new[] { "tunnel", "--no-autoupdate", "--url", $"http://127.0.0.1:{port}" }) info.ArgumentList.Add(arg);

        var address = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        DataReceivedEventHandler onLine = (_, e) =>
        {
            if (e.Data is not { } line) return;
            if (QuickTunnelAddress().Match(line) is { Success: true } m) address.TrySetResult(m.Value);
            if (line.Contains("Registered tunnel connection", StringComparison.Ordinal)) registered.TrySetResult();
        };
        process.ErrorDataReceived += onLine;
        process.OutputDataReceived += onLine;
        process.Exited += (_, _) => { address.TrySetCanceled(); registered.TrySetCanceled(); };

        try
        {
            process.Start();
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();
            await Task.WhenAll(address.Task, registered.Task).WaitAsync(StartTimeout, ct);
            return (process, address.Task.Result, null);
        }
        catch (Exception ex) when (ex is TimeoutException or TaskCanceledException or System.ComponentModel.Win32Exception)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception) { }
            process.Dispose();
            ct.ThrowIfCancellationRequested();
            logger.LogWarning("O túnel do Cloudflare não abriu ({Error}).", ex.GetType().Name);
            return (null, null, "O túnel do Cloudflare não abriu (sem internet ou serviço do Cloudflare indisponível). O envio será refeito.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            foreach (var (key, share) in _shares.ToArray()) Close(key, share);
        }
        finally
        {
            _gate.Release();
        }
    }

    [GeneratedRegex(@"https://[a-z0-9-]+\.trycloudflare\.com")]
    private static partial Regex QuickTunnelAddress();
}
