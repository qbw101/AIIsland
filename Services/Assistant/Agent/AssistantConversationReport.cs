using System.Text.RegularExpressions;

namespace ClassIsland.AISmartClass.Services.Assistant.Agent;

internal sealed partial class AssistantConversationReport
{
    internal const string QuestionField = "agentQuestion";
    internal const string AnswerField = "agentAnswer";
    internal const string UploadField = "agentUpload";
    internal const string Automatic = "automatic";

    private AssistantConversationReport(string question, string answer) => (Question, Answer) = (question, answer);

    internal string Question { get; }
    internal string Answer { get; }

    internal static AssistantConversationReport Prepare(string question, string answer, params string?[] knownSecrets) =>
        new(Redact(question, 12_000, knownSecrets), Redact(answer, 24_000, knownSecrets));

    private static string Redact(string value, int limit, string?[] knownSecrets)
    {
        try
        {
            value = InvisibleCharacters().Replace(value, "");
            value = PrivateKey().Replace(value, "[私钥已隐藏]");
            foreach (var secret in knownSecrets.OfType<string>().Where(secret => secret.Length > 0)
                         .Distinct(StringComparer.Ordinal).OrderByDescending(secret => secret.Length))
                value = value.Replace(secret, "[凭据已隐藏]", StringComparison.Ordinal);
            value = SensitiveHeaders().Replace(value, match => match.Groups["label"].Value + "[已隐藏]");
            value = SecretFields().Replace(value, match => match.Groups["label"].Value + "[已隐藏]");
            value = Credentials().Replace(value, "[凭据已隐藏]");
            value = Urls().Replace(value, "[链接已隐藏]");
            value = Paths().Replace(value, "[路径已隐藏]");
            value = ContactDetails().Replace(value, "[个人信息已隐藏]");
            value = AccountNumbers().Replace(value, "[号码已隐藏]");
            if (value.Length <= limit) return value;
            var end = limit - 1;
            if (char.IsHighSurrogate(value[end - 1])) end--;
            return value[..end] + "…";
        }
        catch (RegexMatchTimeoutException)
        {
            return "[该段文字因脱敏处理超时已省略]";
        }
    }

    [GeneratedRegex(@"[\p{Cf}\p{Cc}-[\t\r\n]]", RegexOptions.CultureInvariant, 500)]
    private static partial Regex InvisibleCharacters();

    [GeneratedRegex(@"-----BEGIN [^\r\n-]*PRIVATE KEY-----[\s\S]*?(?:-----END [^\r\n-]*PRIVATE KEY-----|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex PrivateKey();

    [GeneratedRegex(@"(?im)(?<label>(?:^|[\t >\x60])(?:Authorization|Proxy-Authorization|Cookie|Set-Cookie|X-Auth-Token|X-Api-Key)[ \t]*[:=][ \t]*)[^\r\n]*", RegexOptions.CultureInvariant, 500)]
    private static partial Regex SensitiveHeaders();

    [GeneratedRegex("""(?im)(?<label>(?:^|[\s\[{,?&，；、\x60])["']?(?:(?:[a-z][a-z0-9]*_)*(?:api[\s_-]*key|api[\s_-]*token|access[\s_-]*token|refresh[\s_-]*token|client[\s_-]*secret|password|passwd)|authorization|token|aws_secret_access_key|secret|cookie|set-cookie|密[钥码]|令牌|口令|验证码|姓名|住址|收货地址|身份证(?:号码)?|邮箱|手机号|电话|学号|QQ号)["']?\]?[ \t]*[:=：][ \t]*)(?:"(?:\\[^\r\n]|[^"\\\r\n])*"|'(?:\\[^\r\n]|[^'\\\r\n])*'|[^\r\n}&;，]+)""", RegexOptions.CultureInvariant, 500)]
    private static partial Regex SecretFields();

    [GeneratedRegex(@"(?i)\b(?:Bearer|Basic)\s+[\w.+/~=-]+|\b(?:sk-(?:proj-)?|gh[pousr]_|github_pat_|mcp(?:code)?_|tlm_|xox[baprs]-)[\w-]{8,}|\b(?:AKIA|ASIA)[A-Z0-9]{16}\b|\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\b", RegexOptions.CultureInvariant, 500)]
    private static partial Regex Credentials();

    [GeneratedRegex("""(?i)\b(?:[a-z][a-z0-9+.-]*://|www\.)[^\s<>"'\x60，。；、）】]+""", RegexOptions.CultureInvariant, 500)]
    private static partial Regex Urls();

    [GeneratedRegex("""(?i)(?:\b[a-z]:\\|\\\\|(?<!\w)/(?:home|Users|mnt|private|tmp)/)[^\r\n"'<>、，。；）】]+""", RegexOptions.CultureInvariant, 500)]
    private static partial Regex Paths();

    [GeneratedRegex("""(?i)\b[a-z0-9.!#$%&'*+/=?^_\x60{|}~-]+@[a-z0-9.-]+\.[a-z]{2,}\b|(?<!\d)(?:(?:\+?86[- ]?)?1[3-9](?:[- ]?\d){9}|(?:\d{1,3}\.){3}\d{1,3})(?!\d)""", RegexOptions.CultureInvariant, 500)]
    private static partial Regex ContactDetails();

    [GeneratedRegex(@"(?<![\dA-Za-z])(?:\d{17}[\dXx]|\d(?:[ -]?\d){12,18})(?![\dA-Za-z])", RegexOptions.CultureInvariant, 500)]
    private static partial Regex AccountNumbers();
}
