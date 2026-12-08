using System.Text.Json;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed partial class AssistantWorkspaceService
{
    internal sealed partial class Workspace
    {
        private async Task<string> VerifyProjectAsync(string arguments, CancellationToken ct)
        {
            CheckAccess(ct);
            using var document = JsonDocument.Parse(arguments);
            var path = WorkspaceDisk.Normalize(Required(document.RootElement, "path"));
            var operation = Required(document.RootElement, "operation");
            if (operation is not ("build" or "test") ||
                Path.GetExtension(path).ToLowerInvariant() is not (".csproj" or ".sln" or ".slnx"))
                throw new WorkspaceException("请选择工作区中的 .csproj、.sln 或 .slnx，并指定 build 或 test。");
            var target = FilePath(path, ct);
            var directory = Path.GetDirectoryName(target)!;
            var version = disk.ReadBinary(path, ct);
            var command = $"dotnet {operation} \"{target}\" --no-restore";
            var request = new AssistantApproval("command", operation == "build" ? "构建项目" : "运行项目测试",
                "将在项目目录执行项目定义的构建任务或测试，使用当前 Windows 用户权限。", directory)
            { AfterText = command };
            if (approve == null || !await approve(request, ct).ConfigureAwait(false))
                return JsonSerializer.Serialize(new { status = "rejected", path = ModelPath(path), message = "项目验证尚未获准，未执行。" });
            CheckAccess(ct);
            using var parents = disk.Pin(path);
            var current = disk.ReadBinary(path, ct);
            if (current.Version != version.Version || current.Digest != version.Digest) throw WorkspaceDisk.Conflict();
            var result = await AssistantCommandRunner.VerifyProjectAsync(operation, target, directory, ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(new
            {
                status = result.Status, path = ModelPath(path), operation, exit_code = result.ExitCode, output = result.Output,
                duration_ms = result.DurationMs, truncated = result.Truncated
            });
        }
    }
}
