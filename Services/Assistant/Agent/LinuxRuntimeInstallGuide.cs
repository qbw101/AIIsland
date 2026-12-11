using System.Runtime.InteropServices;

namespace ClassIsland.AISmartClass.Services.Assistant.Agent;

internal sealed record LinuxRuntimeInstallStep(string Title, string Command);

internal sealed record LinuxRuntimeInstallGuide(string Title, string Detail, string Documentation,
    IReadOnlyList<LinuxRuntimeInstallStep> Steps, bool CanInstall = true)
{
    private const string UbuntuDocumentation = "https://learn.microsoft.com/dotnet/core/install/linux-ubuntu-install";
    private const string AptRefresh = "sudo apt update";
    private const string AptInstall = "sudo apt install dotnet-runtime-8.0";

    internal static LinuxRuntimeInstallGuide InUserDirectory { get; } = new(
        "安装到当前用户目录",
        "使用微软脚本安装到 ~/.dotnet。需要 curl 和 Bash。缺少系统依赖时，可查阅对应发行版的安装文档。",
        "https://learn.microsoft.com/dotnet/core/install/linux",
        [
            new("下载安装脚本", "curl --fail --show-error --location https://dot.net/v1/dotnet-install.sh --output dotnet-install.sh"),
            new("安装 .NET 运行时",
                """bash ./dotnet-install.sh --channel 8.0 --runtime dotnet --install-dir "$HOME/.dotnet" --no-path --verbose"""),
            new("验证安装", "\"$HOME/.dotnet/dotnet\" --list-runtimes")
        ]);

    internal static (string Distribution, LinuxRuntimeInstallGuide Guide) Detect()
    {
        foreach (var path in new[] { "/etc/os-release", "/usr/lib/os-release" })
        {
            try { return Select(File.ReadAllText(path), RuntimeInformation.OSArchitecture); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return ("Linux", InUserDirectory);
    }

    internal static (string Distribution, LinuxRuntimeInstallGuide Guide) Select(string osRelease, Architecture architecture)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in osRelease.Split('\n'))
        {
            var entry = line.Trim();
            if (entry.Length == 0 || entry.StartsWith('#')) continue;
            var equal = entry.IndexOf('=');
            if (equal <= 0) continue;
            var value = entry[(equal + 1)..].Trim();
            if (value.Length >= 2 && (value[0] is '"' or '\'') && value[^1] == value[0])
                value = value[1..^1];
            values[entry[..equal]] = value;
        }

        var id = values.GetValueOrDefault("ID", "").ToLowerInvariant();
        var version = values.GetValueOrDefault("VERSION_ID", "");
        var majorVersion = version.Split('.', 2)[0];
        var distribution = values.GetValueOrDefault("PRETTY_NAME");
        if (string.IsNullOrWhiteSpace(distribution))
            distribution = string.IsNullOrWhiteSpace(id) ? "Linux" : $"{id} {version}".TrimEnd();

        if (id is "uos" or "uniontech" || distribution.Contains("UnionTech OS", StringComparison.OrdinalIgnoreCase) ||
            distribution.Contains("统信", StringComparison.Ordinal))
            return (distribution, ForUos(architecture));

        var ubuntuVersion = id == "ubuntu" ? version : values.GetValueOrDefault("UBUNTU_CODENAME") switch
        {
            "jammy" => "22.04",
            "noble" => "24.04",
            _ => ""
        };
        var mainArchitecture = architecture is Architecture.X64 or Architecture.Arm64;
        var guide = (id, version) switch
        {
            ("ubuntu" or "linuxmint" or "pop" or "zorin", _) when mainArchitecture && (ubuntuVersion is "22.04" or "24.04") =>
                Packages("使用 Ubuntu 软件源", UbuntuDocumentation,
                    new("刷新软件源", AptRefresh), new("安装 .NET 运行时", AptInstall)),
            ("ubuntu", "26.04") when mainArchitecture =>
                Packages("使用 Ubuntu .NET Backports", UbuntuDocumentation,
                    new("准备软件源工具", "sudo apt update && sudo apt install software-properties-common"),
                    new("添加 Ubuntu .NET Backports", "sudo add-apt-repository ppa:dotnet/backports"),
                    new("刷新软件源", AptRefresh), new("安装 .NET 运行时", AptInstall)),
            ("debian", "12" or "13") when architecture == Architecture.X64 =>
                Packages("使用微软 Debian 软件源", "https://learn.microsoft.com/dotnet/core/install/linux-debian",
                    new("下载微软软件源配置",
                        $"curl --fail --show-error --location https://packages.microsoft.com/config/debian/{version}/packages-microsoft-prod.deb --output packages-microsoft-prod.deb"),
                    new("添加微软软件源", "sudo dpkg -i ./packages-microsoft-prod.deb"),
                    new("刷新软件源", AptRefresh), new("安装 .NET 运行时", AptInstall)),
            ("fedora", "43" or "44") when mainArchitecture =>
                Packages("使用 Fedora 软件源", "https://learn.microsoft.com/dotnet/core/install/linux-fedora",
                    new LinuxRuntimeInstallStep("安装 .NET 运行时", "sudo dnf install dotnet-runtime-8.0")),
            ("rhel" or "rocky" or "almalinux" or "centos", _) when mainArchitecture &&
                (majorVersion == "9" || (id != "centos" && majorVersion == "8")) =>
                Packages("使用 AppStream 软件源", "https://learn.microsoft.com/dotnet/core/install/linux-rhel",
                    new LinuxRuntimeInstallStep("安装 .NET 运行时", "sudo dnf install dotnet-runtime-8.0")),
            ("arch", _) when architecture == Architecture.X64 =>
                Packages("使用 Arch Linux Extra 软件源", "https://wiki.archlinux.org/title/.NET",
                    new LinuxRuntimeInstallStep("安装 .NET 运行时", "sudo pacman -S dotnet-runtime-8.0")),
            ("alpine", _) when mainArchitecture && Version.TryParse(version, out var alpine) && alpine is { Major: 3, Minor: >= 21 and <= 23 } =>
                new("使用 Alpine Community 软件源",
                    "请确认已启用 Community 软件源，并以 root 身份执行刷新和安装命令，也可以在命令前加上 doas。",
                    "https://learn.microsoft.com/dotnet/core/install/linux-alpine",
                    [new("刷新软件源", "apk update"), new("安装 .NET 运行时", "apk add dotnet8-runtime"),
                     new("验证安装", "dotnet --list-runtimes")]),
            _ => InUserDirectory
        };
        return (distribution, guide);
    }

    private static LinuxRuntimeInstallGuide Packages(string title, string documentation, params LinuxRuntimeInstallStep[] steps) =>
        new(title, "安装命令需要管理员权限。如果软件源里找不到 .NET 8，可以切换到用户目录安装。", documentation,
            [.. steps, new("验证安装", "dotnet --list-runtimes")]);

    private static LinuxRuntimeInstallGuide ForUos(Architecture architecture)
    {
        const string documentation = "https://learn.microsoft.com/dotnet/core/install/linux-scripted-manual";
        // The final .NET 8 archives and SHA-512 values come from Microsoft's release metadata.
        const string version = "8.0.34";
        var (rid, sha512) = architecture switch
        {
            Architecture.X64 => ("linux-x64", "3949c533b04b0f2b8ed7f6a595409806857891de07eca5ff2795c3ffecc5c373c8977ce296ea1124cef0890f8afeb3365a3bb8514d11a91ba79adb5c47c27ddb"),
            Architecture.Arm64 => ("linux-arm64", "55a87aaf098481bc73082422a6bbbea0f796347076cfb74c8992685cb75d9a1d334313c9b013d726886086c22be11a234596edc43ecbb5057f585042acbc621d"),
            _ => (null, null)
        };
        if (rid == null)
            return new("核对 UOS 的 CPU 架构",
                "当前架构没有适用的微软 .NET 8 下载包。请确认 CPU 架构，并查看统信软件源是否提供兼容的运行时。",
                documentation, [new("查看 CPU 架构", "uname -m")], CanInstall: false);

        var archive = $"dotnet-runtime-{version}-{rid}.tar.gz";
        var installDirectory = $"$HOME/.dotnet/{AgentHostRuntime.UosRuntimeDirectoryName}";
        const string curl = "curl --fail --location --progress-bar --show-error --connect-timeout 15 --speed-limit 1024 --speed-time 30 --max-time 600";
        var download = $"""
            {curl} --output {archive} \
              https://builds.dotnet.microsoft.com/dotnet/Runtime/{version}/{archive} ||
            {curl} --output {archive} \
              https://dotnetcli.blob.core.windows.net/dotnet/Runtime/{version}/{archive}
            """;
        var install = $"""
            printf '%s  %s\n' '{sha512}' '{archive}' | sha512sum --check --strict &&
            mkdir -p "{installDirectory}" &&
            tar -xzf "{archive}" -C "{installDirectory}"
            """;
        return new("在 UOS 中手动安装运行时",
            "直接下载微软发布的运行时压缩包，终端会显示下载进度。请在同一目录按顺序运行命令，无需 sudo。",
            documentation,
            [
                new("检查终端工具", "command -v curl && command -v sha512sum && command -v tar"),
                new("下载 .NET 运行时", download),
                new("校验并解压", install),
                new("验证安装", $"\"{installDirectory}/dotnet\" --list-runtimes")
            ]);
    }
}
