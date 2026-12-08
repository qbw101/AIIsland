using System.IO.Compression;
using System.Text.Json;
using ClassIsland.AISmartClass.Models;

namespace ClassIsland.AISmartClass.Services;

internal static class OpenSourceNotices
{
    // 随程序集分发，查看清单不依赖网络或用户目录中的外部文件。
    // 清单以 gzip 存储：原始 JSON 约 4 MB，压缩后约 0.7 MB，避免插件 DLL 被许可原文撑大。
    private const string ResourceName = "ClassIsland.AISmartClass.ThirdParty.OpenSourceNotices.json.gz";

    private static readonly Lazy<IReadOnlyList<OpenSourceLibrary>> Catalog = new(() =>
    {
        using var resource = typeof(OpenSourceNotices).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("未找到随插件分发的开源许可清单。");
        using var gzip = new GZipStream(resource, CompressionMode.Decompress);
        var libraries = JsonSerializer.Deserialize<OpenSourceLibrary[]>(gzip)
            ?? throw new InvalidOperationException("开源许可清单格式无效。");
        using var hostResource = typeof(OpenSourceNotices).Assembly.GetManifestResourceStream(
            "ClassIsland.AISmartClass.ThirdParty.AgentHostNotices.json.gz")
            ?? throw new InvalidOperationException("未找到 AgentHost 许可清单。");
        using var hostGzip = new GZipStream(hostResource, CompressionMode.Decompress);
        var hostLibraries = JsonSerializer.Deserialize<OpenSourceLibrary[]>(hostGzip)
            ?? throw new InvalidOperationException("AgentHost 许可清单格式无效。");
        using var speechResource = typeof(OpenSourceNotices).Assembly.GetManifestResourceStream(
            "ClassIsland.AISmartClass.ThirdParty.SenseVoice-NOTICES.txt")
            ?? throw new InvalidOperationException("未找到 SenseVoice 许可声明。");
        using var reader = new System.IO.StreamReader(speechResource);
        var speech = new OpenSourceLibrary("SenseVoice Small / sherpa-onnx", "INT8 / 1.12.14",
            "FunASR Model License / Apache-2.0 / MIT", "https://github.com/k2-fsa/sherpa-onnx",
            "https://github.com/modelscope/FunASR/blob/main/MODEL_LICENSE", "", reader.ReadToEnd(), true);
        using var iconResource = typeof(OpenSourceNotices).Assembly.GetManifestResourceStream(
            "ClassIsland.AISmartClass.ThirdParty.Microsoft-Fluent-System-Icons-LICENSE.txt")
            ?? throw new InvalidOperationException("未找到 Microsoft Fluent 图标许可声明。");
        using var iconReader = new System.IO.StreamReader(iconResource);
        var icons = new OpenSourceLibrary("Microsoft Fluent UI System Icons", "1.1.346", "MIT",
            "https://github.com/microsoft/fluentui-system-icons",
            "https://github.com/microsoft/fluentui-system-icons/blob/main/LICENSE", "", iconReader.ReadToEnd(), true);
        using var highlightResource = typeof(OpenSourceNotices).Assembly.GetManifestResourceStream(
            "ClassIsland.AISmartClass.ThirdParty.highlight.js-LICENSE.txt")!;
        using var highlightReader = new System.IO.StreamReader(highlightResource);
        var highlight = new OpenSourceLibrary("highlight.js", "11.11.1", "BSD-3-Clause", "https://github.com/highlightjs/highlight.js",
            "https://github.com/highlightjs/highlight.js/blob/11.11.1/LICENSE", "", highlightReader.ReadToEnd(), true);
        const string officeUrl = "https://github.com/iOfficeAI/OfficeCLI";
        using var officeNotice = new System.IO.StreamReader(typeof(OpenSourceNotices).Assembly.GetManifestResourceStream(
            "ClassIsland.AISmartClass.ThirdParty.OfficeCLI-NOTICE.txt")!);
        using var officeLicense = new System.IO.StreamReader(typeof(OpenSourceNotices).Assembly.GetManifestResourceStream(
            "ClassIsland.AISmartClass.ThirdParty.OfficeCLI-LICENSE.txt")!);
        var office = new OpenSourceLibrary("OfficeCLI", Assistant.OfficeCliRuntime.Version, "Apache-2.0", officeUrl,
            $"{officeUrl}/blob/v{Assistant.OfficeCliRuntime.Version}/LICENSE", "",
            officeNotice.ReadToEnd() + "\n" + officeLicense.ReadToEnd(), true);
        return Array.AsReadOnly(libraries.Concat(hostLibraries).Append(speech).Append(icons).Append(highlight).Append(office)
            .DistinctBy(library => (library.Name, library.Version)).ToArray());
    });

    internal static IReadOnlyList<OpenSourceLibrary> Libraries => Catalog.Value;
}
