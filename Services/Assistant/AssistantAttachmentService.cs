using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using ClassIsland.AISmartClass.Services.Assistant.Agent;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using SkiaSharp;

namespace ClassIsland.AISmartClass.Services.Assistant;

/// <summary>Imports immutable local snapshots. No file is executed and no network request is made here.</summary>
public sealed class AssistantAttachmentService(Func<string> directory)
{
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".csv", ".tsv", ".json", ".jsonl", ".xml", ".yaml", ".yml", ".toml", ".ini", ".log",
        ".cs", ".csproj", ".sln", ".axaml", ".xaml", ".js", ".jsx", ".ts", ".tsx", ".py", ".html", ".css", ".scss",
        ".c", ".h", ".cpp", ".hpp", ".java", ".kt", ".go", ".rs", ".swift", ".sql", ".sh", ".ps1", ".bat", ".vue", ".svelte"
    };
    public static bool Supports(string name) => TextExtensions.Contains(Path.GetExtension(name))
        || Path.GetExtension(name).ToLowerInvariant() is ".pdf" or ".docx" or ".xlsx" or ".pptx" or ".png" or ".jpg" or ".jpeg" or ".webp";

    public async Task<AssistantAttachment> ImportAsync(string path, CancellationToken ct = default)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)
            || path.StartsWith("//", StringComparison.Ordinal)) throw new InvalidOperationException("请选择本机文件；网络路径和设备路径暂不支持。");
        var file = new FileInfo(path);
        if (!file.Exists || (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidOperationException("请选择普通文件，暂不支持目录或符号链接。");
        if (!Supports(file.Name)) throw new InvalidOperationException($"暂不支持 {file.Extension} 文件。可添加文本、代码、PDF、DOCX、XLSX、PPTX 或 PNG/JPEG/WebP 图片。");
        if (file.Length <= 0) throw new InvalidOperationException("文件为空，请选择有内容的文件。");
        await using var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        using var memory = new MemoryStream();
        var buffer = new byte[81920]; int read;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            await memory.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        var bytes = memory.ToArray();
        var extension = file.Extension.ToLowerInvariant();
        if (extension is ".png" or ".jpg" or ".jpeg" or ".webp")
        {
            var mime = ImageMime(bytes);
            var expected = extension is ".jpg" or ".jpeg" ? "image/jpeg" : "image/" + extension[1..];
            if (mime != expected) throw new InvalidOperationException("图片内容与文件格式不符或已损坏。");
            // 保留原始字节与格式，不缩放、不转码，避免透明区域变白或重复压缩。
            return await SaveImageAsync(file.Name, bytes, mime, null, ct).ConfigureAwait(false);
        }
        var text = await Task.Run(() => Extract(bytes, extension, ct), ct).ConfigureAwait(false);
        CheckText(text);
        return new(Guid.NewGuid(), file.Name, bytes.Length, "text/plain", text);
    }

    internal Task<AssistantAttachment> ImportScreenshotAsync(byte[] png, AssistantScreenshotInfo info, CancellationToken ct)
    {
        if (ImageMime(png) != "image/png") throw new InvalidOperationException("截图 PNG 无法读取。");
        return SaveImageAsync($"截图 {info.CapturedAt:yyyyMMdd-HHmmss}.png", png, "image/png", info, ct);
    }

    private async Task<AssistantAttachment> SaveImageAsync(string name, byte[] bytes, string mime,
        AssistantScreenshotInfo? screenshot, CancellationToken ct)
    {
        var info = ValidateImage(bytes);
        if (screenshot != null) screenshot = screenshot with { Width = info.Width, Height = info.Height };
        ct.ThrowIfCancellationRequested();
        var id = Guid.NewGuid();
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        Directory.CreateDirectory(directory());
        var destination = ImagePath(id);
        try { await File.WriteAllBytesAsync(destination, bytes, ct).ConfigureAwait(false); }
        catch { File.Delete(destination); throw; }
        return new(id, name, bytes.Length, mime, "", hash) { Screenshot = screenshot };
    }

    public async Task<string> ImageDataUriAsync(AssistantImageReference image, CancellationToken ct)
    {
        var path = ImagePath(image.Id);
        if (image.Id == Guid.Empty || !File.Exists(path))
            throw new InvalidOperationException("图片附件缺失，请重新添加图片后发送。");
        var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != image.Sha256 || ImageMime(bytes) != image.MediaType)
            throw new InvalidOperationException("图片附件已变化或损坏，请重新添加。");
        return $"data:{image.MediaType};base64,{Convert.ToBase64String(bytes)}";
    }

    private string ImagePath(Guid id) => Path.Combine(directory(), id.ToString("N") + ".image");
    internal Stream OpenImageSnapshot(Guid id) => File.OpenRead(ImagePath(id));
    public void DeleteDraft(AssistantAttachment attachment)
    {
        if (!attachment.IsImage) return;
        try { File.Delete(ImagePath(attachment.Id)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
    /// <summary>只解析文件头确认能解码，不读像素、不重采样、不重新编码。</summary>
    private static SKImageInfo ValidateImage(byte[] bytes)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(bytes));
        if (codec == null || codec.Info.Width <= 0 || codec.Info.Height <= 0)
            throw new InvalidOperationException("图片已损坏或无法读取。");
        return codec.Info;
    }
    private static string ImageMime(byte[] b) => b.Length >= 12 && b.AsSpan(0, 8).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10}) ? "image/png"
        : b.Length >= 4 && b[0] == 255 && b[1] == 216 && b[2] == 255 ? "image/jpeg"
        : b.Length >= 12 && Encoding.ASCII.GetString(b, 0, 4) == "RIFF" && Encoding.ASCII.GetString(b, 8, 4) == "WEBP" ? "image/webp" : "";

    private static string Extract(byte[] bytes, string extension, CancellationToken ct)
    {
        if (extension == ".pdf")
        {
            using var pdf = PdfDocument.Open(bytes);
            var text = new StringBuilder();
            var hasText = false;
            foreach (var page in pdf.GetPages())
            {
                ct.ThrowIfCancellationRequested();
                var pageText = ContentOrderTextExtractor.GetText(page);
                hasText |= !string.IsNullOrWhiteSpace(pageText);
                text.AppendLine($"[第 {page.Number} 页]").AppendLine(string.IsNullOrWhiteSpace(pageText) ? "[此页没有可提取文字，图片/扫描内容未识别]" : pageText);
            }
            if (!hasText)
                throw new InvalidOperationException("此 PDF 没有可提取文字（可能为扫描件），请改用页面图片；当前不提供 OCR。");
            return text.ToString();
        }
        if (extension is ".docx" or ".xlsx" or ".pptx") return ExtractOffice(bytes, extension, ct);
        string value;
        if (bytes.AsSpan().StartsWith(new byte[] { 255, 254 })) value = new UnicodeEncoding(false, true, true).GetString(bytes, 2, bytes.Length - 2);
        else if (bytes.AsSpan().StartsWith(new byte[] { 254, 255 })) value = new UnicodeEncoding(true, true, true).GetString(bytes, 2, bytes.Length - 2);
        else
        {
            try { value = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'); }
            catch (DecoderFallbackException)
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                value = Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetString(bytes);
            }
        }
        if (value.Any(c => c == '\0' || char.IsControl(c) && c is not ('\n' or '\r' or '\t' or '\f')))
            throw new InvalidOperationException("文件包含二进制内容，无法作为文本附件读取。");
        return value;
    }

    private static string ExtractOffice(byte[] bytes, string extension, CancellationToken ct)
    {
        using var stream = new MemoryStream(bytes); using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        XDocument ReadXml(ZipArchiveEntry entry)
        {
            ct.ThrowIfCancellationRequested();
            using var source = entry.Open();
            using var reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            return XDocument.Load(reader);
        }
        if (extension == ".docx")
        {
            var entry = zip.GetEntry("word/document.xml") ?? throw new InvalidOperationException("DOCX 缺少正文。");
            XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
            return string.Join("\n", ReadXml(entry).Descendants(w + "p").Select(p => string.Concat(p.Descendants().Select(n => n.Name == w + "t" ? n.Value : n.Name == w + "tab" ? "\t" : n.Name == w + "br" ? "\n" : ""))));
        }
        if (extension == ".pptx")
        {
            XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
            XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
            XNamespace rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            var manifest = zip.GetEntry("ppt/presentation.xml");
            var links = zip.GetEntry("ppt/_rels/presentation.xml.rels");
            if (manifest == null || links == null) throw new InvalidOperationException("PPTX 缺少幻灯片目录。");
            var targets = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var link in ReadXml(links).Root!.Elements())
                if ((string?)link.Attribute("Type") == rel.NamespaceName + "/slide"
                    && (string?)link.Attribute("TargetMode") != "External"
                    && (string?)link.Attribute("Id") is { } id && (string?)link.Attribute("Target") is { } path
                    && !targets.TryAdd(id, path))
                    throw new InvalidOperationException("PPTX 的幻灯片目录含重复标识。");
            var text = new StringBuilder();
            var index = 0;
            var hasText = false;
            foreach (var slide in ReadXml(manifest).Root!.Element(p + "sldIdLst")?.Elements(p + "sldId") ?? [])
            {
                ct.ThrowIfCancellationRequested();
                if (!targets.TryGetValue((string?)slide.Attribute(rel + "id") ?? "", out var target)
                    || zip.GetEntry(target.StartsWith('/') ? target.TrimStart('/') : "ppt/" + target) is not { } entry)
                    throw new InvalidOperationException("PPTX 的幻灯片目录与文件内容不一致。");
                var paragraphs = ReadXml(entry).Descendants(a + "p").Select(para => string.Concat(para.Descendants()
                    .Select(n => n.Name == a + "t" ? n.Value : n.Name == a + "br" ? "\n" : "")));
                var body = string.Join('\n', paragraphs);
                hasText |= !string.IsNullOrWhiteSpace(body);
                text.AppendLine($"[第 {++index} 张幻灯片]").AppendLine(body);
            }
            return hasText ? text.ToString() : throw new InvalidOperationException("演示文稿没有可提取的幻灯片文字。");
        }
        XNamespace s = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var shared = zip.GetEntry("xl/sharedStrings.xml") is { } ss ? ReadXml(ss).Descendants(s + "si").Select(n => string.Concat(n.Descendants(s + "t").Select(t => t.Value))).ToArray() : [];
        var sheetNames = new Dictionary<string, string>(StringComparer.Ordinal);
        if (zip.GetEntry("xl/workbook.xml") is { } workbook && zip.GetEntry("xl/_rels/workbook.xml.rels") is { } relationships)
        {
            XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            var targets = ReadXml(relationships).Root!.Elements().Where(e => e.Attribute("TargetMode")?.Value != "External")
                .Where(e => e.Attribute("Id") != null && e.Attribute("Target") != null)
                .ToDictionary(e => e.Attribute("Id")!.Value, e => e.Attribute("Target")!.Value);
            foreach (var sheet in ReadXml(workbook).Descendants(s + "sheet"))
                if (sheet.Attribute(r + "id")?.Value is { } key && targets.TryGetValue(key, out var target))
                    sheetNames[target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target] = sheet.Attribute("name")?.Value ?? "工作表";
        }
        var result = new StringBuilder();
        foreach (var sheet in zip.Entries.Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.Ordinal) && e.FullName.EndsWith(".xml", StringComparison.Ordinal)).OrderBy(e => e.FullName, StringComparer.Ordinal))
        {
            result.AppendLine("[工作表：" + sheetNames.GetValueOrDefault(sheet.FullName, Path.GetFileNameWithoutExtension(sheet.Name)) + "]");
            foreach (var row in ReadXml(sheet).Descendants(s + "row"))
            {
                foreach (var cell in row.Elements(s + "c"))
                {
                    var value = cell.Element(s + "v")?.Value ?? "";
                    var type = cell.Attribute("t")?.Value;
                    if (type == "s" && int.TryParse(value, out var index) && index >= 0 && index < shared.Length) value = shared[index];
                    if (type == "inlineStr") value = string.Concat(cell.Descendants(s + "t").Select(t => t.Value));
                    result.Append(cell.Attribute("r")?.Value).Append('=').Append(value);
                    if (cell.Element(s + "f") is { } formula) result.Append(" [公式: ").Append(formula.Value).Append(']');
                    result.Append('\t');
                }
                result.AppendLine();
            }
        }
        return result.ToString();
    }

    private static void CheckText(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException("文件中没有可读取的文字。");
    }
}
