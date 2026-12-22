using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Bast.Connectors.Runway;

public static class RunwayServiceCollectionExtensions
{
    /// <summary>Runway (vídeo por IA) pela pasta 00 - RUNWAY. Sem chave conectada, nada é enviado.</summary>
    public static IServiceCollection AddRunway(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<RunwayOptions>(configuration.GetSection(RunwayOptions.SectionName));
        // Sem log de pedidos HTTP: o cabeçalho com a chave nunca chega aos logs. O prazo é controlado por pedido.
        services.AddHttpClient(RunwayClient.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan).RemoveAllLoggers();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<RunwayClient>();
        services.AddSingleton<RunwayAuth>();
        services.AddSingleton<RunwayStudio>();
        return services;
    }
}
