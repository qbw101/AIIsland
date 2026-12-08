using System.Text.RegularExpressions;

namespace ClassIsland.AISmartClass.Services.Assistant;

/// <summary>
/// 命令风险判定：删除整个目录、改注册表、改系统服务、关机重启、强制推送等
/// 会二次确认；其余命令仍要一次确认。判定只用于提升提示级别，不代替用户决定。
/// </summary>
internal static class AssistantCommandRisk
{
    private sealed record Rule(Regex Pattern, string Reason);

    private static readonly Rule[] Rules =
    [
        new(new(@"(^|\s)format(\.com)?\s+[a-z]:", RegexOptions.IgnoreCase), "格式化磁盘分区"),
        new(new(@"(^|\s)(diskpart|bcdedit|vssadmin|wbadmin|fsutil|mountvol|cipher\s+/w)(\s|$)", RegexOptions.IgnoreCase), "修改磁盘或系统引导"),
        new(new(@"(^|\s)(shutdown|logoff|Restart-Computer|Stop-Computer)(\s|$)", RegexOptions.IgnoreCase), "关机、注销或重启电脑"),
        new(new(@"(^|\s)reg(\.exe)?\s+(add|delete|import|restore)(\s|$)", RegexOptions.IgnoreCase), "修改注册表"),
        new(new(@"(^|\s)(sc(\.exe)?\s+(delete|stop|config)|net\s+(user|localgroup))(\s|$)", RegexOptions.IgnoreCase), "修改系统服务或账户"),
        new(new(@"(^|\s)netsh\s+(advfirewall|interface|winhttp)", RegexOptions.IgnoreCase), "修改防火墙或网络配置"),
        new(new(@"(^|\s)(schtasks(\.exe)?\s+/create|taskschd)", RegexOptions.IgnoreCase), "创建计划任务"),
        new(new(@"(^|\s)(runas|takeown|icacls)(\s|$)", RegexOptions.IgnoreCase), "提升权限或改文件权限"),
        new(new(@"powershell(\.exe)?\s+.*(-enc|-encodedcommand|set-executionpolicy)", RegexOptions.IgnoreCase), "执行编码后的 PowerShell 或改执行策略"),
        new(new(@"(^|\s)(del|erase)\s+.*(/s|/f|/q)", RegexOptions.IgnoreCase), "批量删除文件"),
        new(new(@"(^|\s)(rd|rmdir)\s+.*\/s", RegexOptions.IgnoreCase), "递归删除目录"),
        new(new(@"(^|\s)rm\s+-[a-z]*[rf]", RegexOptions.IgnoreCase), "递归强制删除"),
        new(new(@"(Remove-Item|(^|\s)ri)\s+.*(-recurse|\s-r\b)", RegexOptions.IgnoreCase), "递归删除"),
        new(new(@"git\s+(reset\s+--hard|clean\s+-[a-z]*f|push\s+.*(--force|-f\b))", RegexOptions.IgnoreCase), "丢弃本地改动或强制推送"),
        new(new(@"(^|\s)(wmic\s+.*delete|taskkill\s+/f|chkdsk\s+/f)", RegexOptions.IgnoreCase), "强制结束进程或修复磁盘"),
        new(new(@"(^|\s)(dd\s+if=|mkfs)", RegexOptions.IgnoreCase), "直接写入磁盘")
    ];

    /// <summary>返回危险原因；不是危险命令时返回空串。</summary>
    internal static string Describe(string command)
    {
        var text = (command ?? "").Trim();
        if (text.Length == 0) return "";
        foreach (var rule in Rules)
            if (rule.Pattern.IsMatch(text)) return rule.Reason;
        return "";
    }
}
