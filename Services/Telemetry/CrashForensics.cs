using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace ClassIsland.AISmartClass.Services.Telemetry;

internal static class CrashForensics
{
    private const int TailBytes = 256 * 1024;
    private static readonly string[] LogTimestamps =
        ["yyyy/M/d H:mm:ss", "yyyy/M/d H:mm:ss.FFFFFFF", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF"];
    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    internal sealed record Evidence(DateTimeOffset OccurredAt, string? EventLog, string? Dumps);

    internal static (DateTimeOffset From, DateTimeOffset Until) RecoveryWindow(
        DateTimeOffset started, DateTimeOffset lastHeartbeat, DateTimeOffset nextProcessStarted)
    {
        var from = lastHeartbeat.AddSeconds(-5);
        if (from < started) from = started;
        var until = lastHeartbeat.AddMinutes(3);
        if (until >= nextProcessStarted) until = nextProcessStarted.AddTicks(-1);
        return (from, until);
    }

    internal static Evidence? Collect(DateTimeOffset from, DateTimeOffset until, int processId)
    {
        if (from > until || processId <= 0) return null;
        var events = ReadApplicationErrors(from, until, processId);
        var dumps = ReadCrashDumps(from, until, processId);
        if (events.Count == 0 && dumps.Count == 0) return null;

        // Windows can write the dump after Event 1000/1026. Prefer the event time when available.
        var time = events.Count > 0 ? events.Min(item => item.At) : dumps.Min(item => item.At);
        return new Evidence(time, events.Count == 0 ? null : string.Join("\n\n", events.Select(item => item.Text)),
            dumps.Count == 0 ? null : string.Join('\n', dumps.Select(item => item.Text)));
    }

    internal static string? ReadLogTail(string pluginConfigDirectory, DateTimeOffset from, DateTimeOffset until)
    {
        if (from > until) return null;
        var config = Directory.GetParent(pluginConfigDirectory)?.Parent;
        var portableRoot = string.Equals(config?.Name, "Config", StringComparison.OrdinalIgnoreCase)
            ? config?.Parent?.FullName : null;
        var locations = new[]
        {
            portableRoot == null ? null : Path.Combine(portableRoot, "Logs"),
            Path.Combine(AppContext.BaseDirectory, "data", "Logs"),
            Path.Combine(AppContext.BaseDirectory, "Logs"),
            Path.Combine(LocalAppData, "ClassIsland", "Logs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClassIsland", "Logs")
        };
        var files = locations.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(FindLogFiles)
            .Where(file => file.LastWriteTimeUtc >= from.UtcDateTime)
            .OrderBy(file => file.LastWriteTimeUtc > until.UtcDateTime)
            .ThenBy(file => (file.LastWriteTimeUtc - until.UtcDateTime).Duration())
            .Take(6);
        foreach (var file in files)
        {
            try
            {
                using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var archive = file.Extension.Equals(".gz", StringComparison.OrdinalIgnoreCase);
                var partial = !archive && stream.Length > TailBytes;
                if (partial) stream.Seek(-TailBytes, SeekOrigin.End);
                using var decompressed = archive ? new GZipStream(stream, CompressionMode.Decompress) : null;
                using var reader = new StreamReader((Stream?)decompressed ?? stream, Encoding.UTF8);
                if (partial) reader.ReadLine();
                var text = FilterLog(reader, from, until);
                if (text != null) return $"// {file.Name}\n{text}";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // A rotation or inaccessible file can leave another candidate readable.
            }
        }
        return null;
    }

    private static IEnumerable<FileInfo> FindLogFiles(string directory)
    {
        FileInfo[] files;
        try
        {
            var folder = new DirectoryInfo(directory);
            if (!folder.Exists) return [];
            var datedFolders = folder.GetDirectories().OrderByDescending(item => item.Name).Take(8);
            files = new[] { folder }.Concat(datedFolders)
                .SelectMany(item => item.GetFiles("*.log*"))
                .Where(file => file.Name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
                    || file.Name.EndsWith(".log.gz", StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
        return files;
    }

    internal static string? FilterLog(TextReader reader, DateTimeOffset from, DateTimeOffset until)
    {
        var entries = new Queue<string>();
        var current = new StringBuilder();
        var fromPlugin = false;
        var collect = false;
        var read = 0;
        while (reader.ReadLine() is { } line)
        {
            read += line.Length + 1;
            if (read > 16 * 1024 * 1024) return null;

            var parts = line.Split('|', 4);
            if (parts.Length == 4 && DateTimeOffset.TryParseExact(parts[0], LogTimestamps, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal, out var time))
            {
                SaveEntry();
                collect = time >= from && time <= until &&
                    parts[1] is "Error" or "Fatal" or "Critical" or "ERROR" or "FATAL" or "CRITICAL";
                fromPlugin = parts[2] == "ClassIsland.AISmartClass" || TelemetryException.IsPluginFrame(parts[2]);
            }

            if (collect && current.Length < 1800)
            {
                var length = Math.Min(line.Length, 1800 - current.Length);
                current.Append(line, 0, length).Append('\n');
            }
        }
        SaveEntry();
        return entries.Count == 0 ? null : string.Join('\n', entries);

        void SaveEntry()
        {
            if (current.Length == 0) return;
            var text = current.ToString().TrimEnd();
            if (fromPlugin || TelemetryException.FindOrigin(text).Plugin != null)
            {
                if (entries.Count == 6) entries.Dequeue();
                entries.Enqueue(text);
            }
            current.Clear();
        }
    }

    private static List<(DateTimeOffset At, string Text)> ReadApplicationErrors(
        DateTimeOffset from, DateTimeOffset until, int processId)
    {
        var events = new List<(DateTimeOffset, string)>();
        if (!OperatingSystem.IsWindows()) return events;
        try
        {
            var startUtc = from.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
            var endUtc = until.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
            var query = "*[System[((Provider[@Name='Application Error'] and EventID=1000) or " +
                        "(Provider[@Name='.NET Runtime'] and EventID=1026)) and " +
                        $"TimeCreated[@SystemTime >= '{startUtc}' and @SystemTime <= '{endUtc}']]]";
            using var reader = new EventLogReader(new EventLogQuery("Application", PathType.LogName, query)
            {
                ReverseDirection = true
            });
            for (var i = 0; i < 150 && events.Count < 3; i++)
            {
                using var record = reader.ReadEvent();
                if (record == null) break;
                if (record.TimeCreated is not { } created) continue;
                var time = new DateTimeOffset(created);
                if (time < from) break;
                if (time > until) continue;
                var provider = record.ProviderName;
                var text = MatchApplicationEvent(provider, record.Id, record.ProcessId, record.ToXml(), processId);
                if (text != null) events.Add((time, $"[{time:O}] {provider} (ID {record.Id})\n{text}"));
            }
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException or System.Xml.XmlException or IOException)
        {
            // Event log access is optional and dump metadata can still be available.
        }
        return events;
    }

    internal static string? MatchApplicationEvent(string? provider, int eventId, int? executionPid, string xml, int expectedPid)
    {
        var eventData = XDocument.Parse(xml).Root?.Elements().FirstOrDefault(element => element.Name.LocalName == "EventData");
        if (eventData == null) return null;
        string? Field(string name) => eventData.Elements()
            .FirstOrDefault(element => (string?)element.Attribute("Name") == name)?.Value;

        if (provider == "Application Error" && eventId == 1000)
        {
            var name = Field("AppName");
            if (!IsClassIslandExecutable(name) ||
                !TryReadPid(Field("ProcessId"), out var pid) || pid != expectedPid)
                return null;
            return $"{name} · {Field("ModuleName")} · {Field("ExceptionCode")}";
        }

        if (provider != ".NET Runtime" || eventId != 1026 || executionPid != expectedPid) return null;
        var details = eventData.Elements().FirstOrDefault()?.Value;
        if (string.IsNullOrWhiteSpace(details)) return null;
        using var reader = new StringReader(details);
        var application = reader.ReadLine() ?? "";
        var separator = application.IndexOfAny([':', '：']);
        if (separator < 0 || !IsClassIslandExecutable(application[(separator + 1)..].Trim()))
            return null;
        return details.Length <= 3000 ? details : details[..3000];
    }

    private static bool TryReadPid(string? value, out int pid)
    {
        if (value?.StartsWith("0x", StringComparison.OrdinalIgnoreCase) == true)
            return int.TryParse(value.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out pid);
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out pid);
    }

    private static List<(DateTimeOffset At, string Text)> ReadCrashDumps(
        DateTimeOffset from, DateTimeOffset until, int processId)
    {
        try
        {
            var dir = new DirectoryInfo(Path.Combine(LocalAppData, "CrashDumps"));
            if (!dir.Exists) return [];
            return dir.EnumerateFiles("ClassIsland*.dmp")
                .Where(file => IsProcessDump(file.Name, processId)
                    && file.LastWriteTimeUtc >= from.UtcDateTime && file.LastWriteTimeUtc <= until.UtcDateTime)
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Take(3)
                .Select(file => (new DateTimeOffset(file.LastWriteTimeUtc), $"{file.Name}（{file.Length / 1024 / 1024} MB）"))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool IsClassIslandExecutable(string? name) =>
        string.Equals(name, "ClassIsland.exe", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "ClassIsland.Desktop.exe", StringComparison.OrdinalIgnoreCase);

    internal static bool IsProcessDump(string name, int pid)
    {
        var suffix = $".{pid}.dmp";
        if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return false;
        var processName = name[..^suffix.Length];
        return IsClassIslandExecutable(processName) || IsClassIslandExecutable(processName + ".exe");
    }
}
