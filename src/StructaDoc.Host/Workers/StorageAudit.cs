using StructaDoc.Adapters.Resources;

namespace StructaDoc.Host.Workers;

public sealed class StorageAudit(IServiceScopeFactory scopes, IConfiguration config,
    ILogger<StorageAudit> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var mode = config["Cleanup:Mode"] ?? "Audit";
        if (mode == "Off") return;
        await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromDays(1));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                limit.CancelAfter(TimeSpan.FromMinutes(10));
                await scope.ServiceProvider.GetRequiredService<ResourceInventory>()
                    .RunAsync(mode == "Automatic", limit.Token);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning("Storage inventory incomplete ({Reason})", error.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
