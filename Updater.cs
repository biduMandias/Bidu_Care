using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BiduCare;

/// <summary>
/// Atualização automática (v1.2.1): consulta a Release mais recente do
/// GitHub biduMandias/Bidu_Care e, só com clique do usuário, baixa o
/// instalador oficial da release, confere tamanho/SHA-256 e roda o
/// instalador por cima. É a única conexão de rede do app: sem conta,
/// sem telemetria, e dá pra desligar a verificação automática em
/// Configurações. Falha de rede nunca trava o app.
/// Sem dependência de WPF, pra ser testável fora do Windows.
/// </summary>
public static class UpdaterEngine
{
    public const string LatestReleaseApi =
        "https://api.github.com/repos/biduMandias/Bidu_Care/releases/latest";
    public const string ReleasesPage =
        "https://github.com/biduMandias/Bidu_Care/releases";

    public record ReleaseAsset(string Name, string DownloadUrl, long Size,
                               string? Sha256);

    public record ReleaseInfo(Version Version, string Tag, string Title,
                              string Notes, string PageUrl,
                              ReleaseAsset? Setup);

    public enum CheckOutcome { UpToDate, UpdateAvailable, Error }

    public record CheckResult(CheckOutcome Outcome, ReleaseInfo? Release,
                              string Message);

    // ---------------- Lógica pura (testável) ----------------

    /// <summary>"v1.2.1" / "1.2.1" / "v1.2" → Version. Null se inválida.</summary>
    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string t = text.Trim().TrimStart('v', 'V');
        int dash = t.IndexOf('-');
        if (dash > 0) t = t[..dash];
        var parts = t.Split('.');
        if (parts.Length is < 2 or > 4) return null;
        var nums = new int[4];
        for (int i = 0; i < parts.Length; i++)
            if (!int.TryParse(parts[i], out nums[i]) || nums[i] < 0)
                return null;
        return new Version(nums[0], nums[1], nums[2], nums[3]);
    }

    public static bool IsNewer(Version candidate, Version current) =>
        Normalize(candidate) > Normalize(current);

    private static Version Normalize(Version v) =>
        new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));

    private static readonly Regex SetupName = new(
        @"^BiduCare-Setup-(\d+\.\d+\.\d+)\.exe$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Escolhe o asset do instalador da release. Prefere o que
    /// casa com a versão da tag; nunca pega o zip portátil nem o
    /// código-fonte.</summary>
    public static ReleaseAsset? PickSetupAsset(
        IEnumerable<ReleaseAsset> assets, Version releaseVersion)
    {
        ReleaseAsset? fallback = null;
        foreach (var asset in assets)
        {
            var m = SetupName.Match(asset.Name);
            if (!m.Success) continue;
            if (ParseVersion(m.Groups[1].Value) is { } v &&
                Normalize(v) == Normalize(releaseVersion))
                return asset;
            fallback ??= asset;
        }
        return fallback;
    }

    /// <summary>SHA-256 publicado nas notas da release, na linha que
    /// cita o nome do arquivo. Null quando não publicado.</summary>
    public static string? Sha256FromNotes(string? notes, string assetName)
    {
        if (string.IsNullOrEmpty(notes)) return null;
        foreach (string line in notes.Split('\n'))
        {
            if (!line.Contains(assetName, StringComparison.OrdinalIgnoreCase))
                continue;
            var m = Regex.Match(line, @"\b[0-9a-fA-F]{64}\b");
            if (m.Success) return m.Value.ToLowerInvariant();
        }
        return null;
    }

    /// <summary>Limpa marcação markdown de uma linha: negrito/itálico,
    /// código, links, títulos e HTML cru (ex.: &lt;fabricante&gt;).</summary>
    public static string CleanMarkdown(string line)
    {
        line = Regex.Replace(line, @"\[([^\]]+)\]\([^)]*\)", "$1");
        // <fabricante> é texto da nota; tag HTML de verdade some.
        line = Regex.Replace(line, @"</?(?:br|p|b|i|em|strong|code|a|span|div)[^>]*>",
                             "", RegexOptions.IgnoreCase);
        line = Regex.Replace(line, @"<([^>]+)>", "$1");
        line = line.Replace("**", "").Replace("__", "")
                   .Replace("`", "").Replace("*", "");
        return Regex.Replace(line, @"\s+", " ").Trim();
    }

    /// <summary>Resume as notas markdown pra janela de atualização:
    /// sem marcação crua, linhas quebradas do markdown rejuntadas,
    /// bullets com •, corta antes de Arquivos/SHA-256.</summary>
    public static string SummarizeNotes(string? notes, int maxLines = 10)
    {
        if (string.IsNullOrWhiteSpace(notes)) return "";
        var lines = new List<string>();
        foreach (string raw in notes.Split('\n'))
        {
            string trimmed = raw.Trim();
            if (trimmed.Length == 0) continue;
            bool bullet = trimmed.StartsWith("- ") ||
                          trimmed.StartsWith("* ") ||
                          trimmed.StartsWith("• ");
            bool heading = trimmed.StartsWith('#') ||
                (trimmed.StartsWith("**") && trimmed.EndsWith("**") &&
                 trimmed.Length > 4);
            string line = CleanMarkdown(
                trimmed.TrimStart('#', '-', '*', '•', ' '));
            if (line.Length == 0) continue;
            if (line.StartsWith("SHA-256", StringComparison.OrdinalIgnoreCase) ||
                line.Equals("Arquivos", StringComparison.OrdinalIgnoreCase))
                break;
            if (heading)
            {
                lines.Add(line);
            }
            else if (bullet)
            {
                lines.Add("• " + line);
            }
            else if (lines.Count > 0 && raw.StartsWith("  "))
            {
                // Continuação de bullet quebrado no markdown: rejunta.
                lines[^1] += " " + line;
                continue;
            }
            else
            {
                lines.Add(line);
            }
            if (lines.Count >= maxLines) break;
        }
        string text = string.Join("\n", lines);
        return text.Length > 900 ? text[..900].TrimEnd() + "…" : text;
    }

    /// <summary>Parse da resposta da API de releases do GitHub.</summary>
    public static ReleaseInfo? ParseRelease(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("draft", out var draft) &&
                draft.ValueKind == JsonValueKind.True)
                return null;
            string tag = GetString(root, "tag_name");
            var version = ParseVersion(tag);
            if (version == null) return null;
            string notes = GetString(root, "body");
            var assets = new List<ReleaseAsset>();
            if (root.TryGetProperty("assets", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arr.EnumerateArray())
                {
                    string name = GetString(a, "name");
                    string url = GetString(a, "browser_download_url");
                    if (name.Length == 0 || url.Length == 0) continue;
                    long size = a.TryGetProperty("size", out var s) &&
                                s.TryGetInt64(out long sv) ? sv : 0;
                    string? sha = null;
                    string digest = GetString(a, "digest");
                    if (digest.StartsWith("sha256:",
                            StringComparison.OrdinalIgnoreCase) &&
                        digest.Length == 7 + 64)
                        sha = digest[7..].ToLowerInvariant();
                    sha ??= Sha256FromNotes(notes, name);
                    assets.Add(new ReleaseAsset(name, url, size, sha));
                }
            }
            return new ReleaseInfo(
                version, tag,
                GetString(root, "name") is { Length: > 0 } n
                    ? n : $"Bidu Care {tag}",
                notes,
                GetString(root, "html_url") is { Length: > 0 } u
                    ? u : ReleasesPage,
                PickSetupAsset(assets, version));
        }
        catch { return null; }
    }

    private static string GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";

    // ---------------- Rede ----------------

    private static HttpClient NewClient(Version current)
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"BiduCare/{current.Major}.{current.Minor}.{Math.Max(current.Build, 0)}");
        client.DefaultRequestHeaders.Accept.ParseAdd(
            "application/vnd.github+json");
        return client;
    }

    public static async Task<CheckResult> CheckAsync(
        Version current, CancellationToken ct = default)
    {
        try
        {
            using var client = NewClient(current);
            string json = await client.GetStringAsync(LatestReleaseApi, ct);
            var release = ParseRelease(json);
            if (release == null)
                return new CheckResult(CheckOutcome.Error, null,
                    "Não consegui entender a resposta do GitHub.");
            if (!IsNewer(release.Version, current))
                return new CheckResult(CheckOutcome.UpToDate, release,
                    $"Tu já estás na versão mais recente (v{Format(current)}).");
            if (release.Setup == null)
                return new CheckResult(CheckOutcome.Error, release,
                    $"Saiu a v{Format(release.Version)}, mas o instalador " +
                    "não está anexado na release. Dá pra baixar pela " +
                    "página do GitHub.");
            return new CheckResult(CheckOutcome.UpdateAvailable, release,
                $"Versão nova disponível: v{Format(release.Version)}.");
        }
        catch (OperationCanceledException)
        {
            return new CheckResult(CheckOutcome.Error, null,
                "Verificação cancelada.");
        }
        catch (Exception ex)
        {
            return new CheckResult(CheckOutcome.Error, null,
                "Não consegui verificar agora (sem internet ou GitHub " +
                $"fora do ar). Detalhe: {ex.Message}");
        }
    }

    public static string Format(Version v) =>
        $"{v.Major}.{v.Minor}.{Math.Max(v.Build, 0)}";

    public static string UpdatesDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BiduCare", "Updates");

    /// <summary>Baixa o instalador pra %LOCALAPPDATA%\BiduCare\Updates,
    /// confere tamanho e SHA-256 (quando publicado) e retorna o caminho.
    /// Lança com mensagem em português em qualquer falha; arquivo
    /// parcial/inválido é apagado.</summary>
    public static async Task<string> DownloadSetupAsync(
        ReleaseInfo release, Version current,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var asset = release.Setup
            ?? throw new InvalidOperationException(
                "A release não tem instalador anexado.");
        Directory.CreateDirectory(UpdatesDir);
        string dest = Path.Combine(UpdatesDir, asset.Name);
        string tmp = dest + ".part";
        try
        {
            using var client = NewClient(current);
            client.Timeout = TimeSpan.FromMinutes(10);
            using var response = await client.GetAsync(
                asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            long total = asset.Size > 0
                ? asset.Size
                : response.Content.Headers.ContentLength ?? 0;
            await using (var input = await response.Content
                             .ReadAsStreamAsync(ct))
            await using (var output = File.Create(tmp))
            {
                var buffer = new byte[81920];
                long done = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, ct)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    done += read;
                    if (total > 0)
                        progress?.Report(Math.Min(1.0, (double)done / total));
                }
            }
            var info = new FileInfo(tmp);
            if (asset.Size > 0 && info.Length != asset.Size)
                throw new InvalidOperationException(
                    $"O download veio incompleto ({info.Length} de " +
                    $"{asset.Size} bytes). Nada foi instalado.");
            if (asset.Sha256 != null)
            {
                string hash;
                await using (var stream = File.OpenRead(tmp))
                    hash = Convert.ToHexString(
                        await SHA256.HashDataAsync(stream, ct))
                        .ToLowerInvariant();
                if (hash != asset.Sha256)
                    throw new InvalidOperationException(
                        "O SHA-256 do instalador baixado não bate com o " +
                        "publicado na release. Nada foi instalado.");
            }
            File.Move(tmp, dest, overwrite: true);
            progress?.Report(1.0);
            return dest;
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }
}
