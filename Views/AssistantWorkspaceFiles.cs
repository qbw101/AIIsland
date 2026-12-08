using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using ClassIsland.AISmartClass.Services.Assistant;

namespace ClassIsland.AISmartClass.Views;

internal static class AssistantWorkspaceFiles
{
    internal static async Task<string?> PickDestinationAsync(Window owner, string path)
    {
        var extension = Path.GetExtension(path);
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "另存为",
            SuggestedFileName = Path.GetFileName(path),
            DefaultExtension = extension.TrimStart('.'),
            ShowOverwritePrompt = false,
            FileTypeChoices = extension.Length == 0 ? [FilePickerFileTypes.All] :
                [new FilePickerFileType(extension) { Patterns = ["*" + extension] }]
        });
        if (file == null) return null;
        using (file) return file.TryGetLocalPath() ?? throw new WorkspaceException("请选择本机保存位置。");
    }

    internal static async Task OpenAsync(Window owner, string path)
    {
        using var file = await owner.StorageProvider.TryGetFileFromPathAsync(new Uri(path));
        if (file == null || !await owner.Launcher.LaunchFileAsync(file))
            throw new WorkspaceException("Windows 无法打开该文件。仍可在文件资源管理器中定位。");
    }

    internal static void Locate(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new WorkspaceException("文件定位需要 Windows 文件资源管理器。");
        var initialized = CoInitializeEx(IntPtr.Zero, 2);
        if (initialized < 0) throw new WorkspaceException("无法初始化 Windows 文件资源管理器。");
        try
        {
            var result = SHParseDisplayName(path, IntPtr.Zero, out var item, 0, out _);
            if (result < 0 || item == IntPtr.Zero) throw new WorkspaceException("无法在文件资源管理器中找到此文件。");
            try
            {
                if (SHOpenFolderAndSelectItems(item, 0, IntPtr.Zero, 0) < 0)
                    throw new WorkspaceException("无法在文件资源管理器中选中此文件。");
            }
            finally { Marshal.FreeCoTaskMem(item); }
        }
        finally { CoUninitialize(); }
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint concurrency);
    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string name, IntPtr context, out IntPtr item, uint mask, out uint attributes);
    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHOpenFolderAndSelectItems(IntPtr folder, uint count, IntPtr children, uint flags);
}
