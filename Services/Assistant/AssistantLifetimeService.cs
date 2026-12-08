using Microsoft.Extensions.Hosting;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed class AssistantLifetimeService(IslandAssistantService assistant) : IHostedService
{
    private readonly CancellationTokenSource _stopping = new();

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = Task.Run(() =>
        {
            try { Plugin.AssistantSkills.MigrateLegacyRoots(_stopping.Token); }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
            catch (Exception ex) { Logger.Warn($"启动 Skill 迁移失败：{ex.GetType().Name}"); }
        }, cancellationToken);
        _ = Task.Run(async () =>
        {
            try { await Plugin.AssistantMcp.StartAsync().ConfigureAwait(false); }
            catch (Exception ex) { Logger.Warn($"启动 MCP 连接失败：{ex.GetType().Name}"); }
        }, cancellationToken);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.WhenAll(
        _stopping.CancelAsync(), assistant.ShutdownAsync(cancellationToken), Plugin.AssistantMcp.StopAsync().WaitAsync(cancellationToken));
}
