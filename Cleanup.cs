using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BiduCare;

/// <summary>
/// Motor de limpeza do marco 2: varredura com prévia, quarentena com
/// manifesto, restauração (Desfazer) e histórico. Sem dependência de WPF,
/// pra poder ser testado fora do Windows.
///
/// Regras de segurança (obrigatórias):
/// - Allowlist estrita: só as pastas/arquivos exatos de cada categoria
///   são tocados. Todo caminho é revalidado antes de mover/apagar.
/// - Reparse points (junctions/symlinks) nunca são seguidos nem movidos.
/// - Arquivo em uso/bloqueado é pulado e contado, nunca forçado.
/// - Temporários modificados nas últimas 24h são pulados.
/// - Quarentena move (não copia) e guarda manifesto JSON; restaurar
///   nunca sobrescreve arquivo que já exista no destino.
/// </summary>
public sealed class CleanupEngine
{
    public string DataRoot { get; }
    public string QuarantineRoot => Path.Combine(DataRoot, "Quarantine");
    public string HistoryPath => Path.Combine(DataRoot, "history.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public CleanupEngine(string dataRoot) => DataRoot = dataRoot;

    public static CleanupEngine Default() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BiduCare"));

    // ---------------- Categorias (allowlist) ----------------

    public sealed record CategoryDef(
        string Id,
        string Title,
        bool IsPrivacy,
        bool DefaultChecked,
        string[] Roots,
        string[] ExactFiles,
        TimeSpan MinAge,
        string[] BrowserProcesses);

    public sealed record CleanItem(string Path, long Size, DateTime ModifiedAt);

    public sealed record CategoryScan(
        CategoryDef Category,
        List<CleanItem> Items,
        long TotalBytes,
        int RecentSkipped,
        long RecentSkippedBytes,
        int InaccessibleSkipped)
    {
        public int Count => Items.Count;
    }

    private static string LocalAppData =>
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static string AppData =>
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    /// <summary>Perfis Chromium (Default + Profile N) de um navegador.</summary>
    private static List<string> ChromiumProfiles(string userDataDir)
    {
        var profiles = new List<string>();
        try
        {
            if (!Directory.Exists(userDataDir)) return profiles;
            foreach (var dir in Directory.EnumerateDirectories(userDataDir))
            {
                string name = Path.GetFileName(dir);
                if (name.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Guest Profile", StringComparison.OrdinalIgnoreCase))
                    profiles.Add(dir);
            }
        }
        catch { }
        return profiles;
    }

    private static List<string> FirefoxProfiles()
    {
        var profiles = new List<string>();
        try
        {
            var root = Path.Combine(AppData, @"Mozilla\Firefox\Profiles");
            if (Directory.Exists(root))
                profiles.AddRange(Directory.EnumerateDirectories(root));
        }
        catch { }
        return profiles;
    }

    /// <summary>
    /// Categorias do marco 2. Só %TEMP% do usuário e pastas de cache /
    /// arquivos de privacidade conhecidos dos navegadores. Senhas
    /// (Login Data, key4.db, logins.json) e favoritos (Bookmarks,
    /// places.sqlite do Firefox, que mistura histórico e favoritos)
    /// nunca entram.
    /// </summary>
    public static List<CategoryDef> DefaultCategories()
    {
        var chromeProfiles = ChromiumProfiles(
            Path.Combine(LocalAppData, @"Google\Chrome\User Data"));
        var edgeProfiles = ChromiumProfiles(
            Path.Combine(LocalAppData, @"Microsoft\Edge\User Data"));
        var firefoxProfiles = FirefoxProfiles();

        string[] CacheRoots(List<string> profiles, params string[] subdirs) =>
            profiles.SelectMany(p => subdirs.Select(s => Path.Combine(p, s))).ToArray();
        string[] ExactIn(List<string> profiles, params string[] names) =>
            profiles.SelectMany(p => names.Select(n => Path.Combine(p, n))).ToArray();

        var categories = new List<CategoryDef>
        {
            new("temp", "Arquivos temporários", false, true,
                new[] { Path.GetTempPath() }, Array.Empty<string>(),
                TimeSpan.FromHours(24), Array.Empty<string>()),
            new("cache-chrome", "Cache do Chrome", false, true,
                CacheRoots(chromeProfiles, "Cache", "Code Cache", "GPUCache"),
                Array.Empty<string>(), TimeSpan.Zero, new[] { "chrome" }),
            new("cache-edge", "Cache do Edge", false, true,
                CacheRoots(edgeProfiles, "Cache", "Code Cache", "GPUCache"),
                Array.Empty<string>(), TimeSpan.Zero, new[] { "msedge" }),
            new("cache-firefox", "Cache do Firefox", false, true,
                CacheRoots(firefoxProfiles, "cache2", "startupCache"),
                Array.Empty<string>(), TimeSpan.Zero, new[] { "firefox" }),
            new("priv-cookies", "Cookies e sessões", true, false,
                CacheRoots(chromeProfiles, "Sessions", "Session Storage")
                    .Concat(CacheRoots(edgeProfiles, "Sessions", "Session Storage"))
                    .ToArray(),
                ExactIn(chromeProfiles, @"Network\Cookies", @"Network\Cookies-journal")
                    .Concat(ExactIn(edgeProfiles, @"Network\Cookies", @"Network\Cookies-journal"))
                    .Concat(ExactIn(firefoxProfiles,
                        "cookies.sqlite", "cookies.sqlite-wal", "cookies.sqlite-shm",
                        "sessionstore.jsonlz4", "sessionstore.bak"))
                    .ToArray(),
                TimeSpan.Zero, new[] { "chrome", "msedge", "firefox" }),
            new("priv-history", "Histórico de navegação", true, false,
                Array.Empty<string>(),
                ExactIn(chromeProfiles, "History", "History-journal")
                    .Concat(ExactIn(edgeProfiles, "History", "History-journal"))
                    .ToArray(),
                TimeSpan.Zero, new[] { "chrome", "msedge" }),
        };
        return categories;
    }

    // ---------------- Varredura (prévia) ----------------

    public CategoryScan Scan(CategoryDef category, CancellationToken ct)
    {
        var items = new List<CleanItem>();
        int recentSkipped = 0, inaccessible = 0;
        long recentBytes = 0;
        DateTime cutoff = DateTime.Now - category.MinAge;

        void Consider(FileInfo file)
        {
            try
            {
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0) return;
                if (category.MinAge > TimeSpan.Zero && file.LastWriteTime > cutoff)
                {
                    recentSkipped++;
                    recentBytes += file.Length;
                    return;
                }
                items.Add(new CleanItem(file.FullName, file.Length, file.LastWriteTime));
            }
            catch { inaccessible++; }
        }

        foreach (var exact in category.ExactFiles)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var file = new FileInfo(exact);
                if (file.Exists) Consider(file);
            }
            catch { inaccessible++; }
        }

        foreach (var root in category.Roots)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(root)) continue;
            var stack = new Stack<string>();
            try
            {
                var rootInfo = new DirectoryInfo(root);
                if (!rootInfo.Exists) continue;
                if ((rootInfo.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                stack.Push(rootInfo.FullName);
            }
            catch { inaccessible++; continue; }

            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                string dir = stack.Pop();
                IEnumerable<FileSystemInfo> entries;
                try { entries = new DirectoryInfo(dir).EnumerateFileSystemInfos(); }
                catch { inaccessible++; continue; }
                try
                {
                    foreach (var entry in entries)
                    {
                        try
                        {
                            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                                continue; // nunca seguir junction/symlink
                            if (entry is DirectoryInfo sub) stack.Push(sub.FullName);
                            else if (entry is FileInfo file) Consider(file);
                        }
                        catch { inaccessible++; }
                    }
                }
                catch { inaccessible++; }
            }
        }

        items.Sort((a, b) => b.Size.CompareTo(a.Size));
        return new CategoryScan(category, items, items.Sum(i => i.Size),
            recentSkipped, recentBytes, inaccessible);
    }

    /// <summary>Um caminho só pode ser tocado se estiver dentro de uma
    /// pasta da allowlist da categoria ou for um dos arquivos exatos.</summary>
    public static bool IsAllowed(CategoryDef category, string path)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch { return false; }
        foreach (var exact in category.ExactFiles)
        {
            try
            {
                if (string.Equals(Path.GetFullPath(exact), full,
                        StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch { }
        }
        foreach (var root in category.Roots)
        {
            try
            {
                string rootFull = Path.GetFullPath(root);
                if (!rootFull.EndsWith(Path.DirectorySeparatorChar))
                    rootFull += Path.DirectorySeparatorChar;
                if (full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch { }
        }
        return false;
    }

    // ---------------- Quarentena / manifesto ----------------

    public enum ItemStatus { Planned, Moved, Skipped, Deleted, Restored, Conflict, Missing }

    public sealed class ManifestItem
    {
        public string Original { get; set; } = "";
        public string Stored { get; set; } = ""; // relativo à pasta da operação
        public long Size { get; set; }
        public DateTime ModifiedAt { get; set; }
        public ItemStatus Status { get; set; } = ItemStatus.Planned;
        // Marco 4 (sobras de desinstalação): tipo do item, pasta inteira
        // e payload pra restaurar registro/inicialização. Itens de
        // limpeza antigos não têm esses campos: Kind vazio = arquivo.
        public string Kind { get; set; } = "";
        public bool IsDirectory { get; set; }
        public string Extra { get; set; } = "";
    }

    public sealed class Manifest
    {
        public string Id { get; set; } = "";
        public DateTime CreatedAt { get; set; }
        public DateTime ExpiresAt { get; set; }
        public List<string> Categories { get; set; } = new();
        public List<ManifestItem> Items { get; set; } = new();

        [JsonIgnore]
        // Conflict também continua guardado: pode restaurar depois que
        // o arquivo que ocupa o destino sair do caminho.
        public long StoredBytes => Items
            .Where(i => i.Status is ItemStatus.Moved or ItemStatus.Conflict)
            .Sum(i => i.Size);
        [JsonIgnore]
        public int StoredCount => Items.Count(
            i => i.Status is ItemStatus.Moved or ItemStatus.Conflict);
        [JsonIgnore]
        public bool Expired => DateTime.Now > ExpiresAt;
    }

    public sealed record CleanResult(
        string? OperationId,
        int MovedOrDeleted,
        long BytesFreed,
        int Skipped,
        long SkippedBytes,
        bool UsedQuarantine);

    public sealed record RestoreResult(
        int Restored, long BytesRestored, int Conflicts, int Missing, int Failed);

    private string OperationDir(string id) => Path.Combine(QuarantineRoot, id);

    /// <summary>Caminho da pasta de uma operação da quarentena.</summary>
    public string OperationPath(string id) => OperationDir(id);

    /// <summary>Cria uma operação de quarentena vazia (marco 4: sobras).
    /// O manifesto é gravado já na criação e a cada mudança de status.</summary>
    public Manifest BeginOperation(string label)
    {
        string id = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" +
                    Guid.NewGuid().ToString("N")[..6];
        var manifest = new Manifest
        {
            Id = id,
            CreatedAt = DateTime.Now,
            ExpiresAt = DateTime.Now.AddDays(7),
            Categories = new List<string> { label },
        };
        WriteManifest(manifest);
        return manifest;
    }

    public void SaveManifest(Manifest manifest) => WriteManifest(manifest);

    private void WriteManifest(Manifest manifest)
    {
        string dir = OperationDir(manifest.Id);
        Directory.CreateDirectory(dir);
        WriteJsonAtomic(Path.Combine(dir, "manifest.json"),
            JsonSerializer.Serialize(manifest, JsonOpts));
    }

    public Manifest? ReadManifest(string id)
    {
        try
        {
            string path = Path.Combine(OperationDir(id), "manifest.json");
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<Manifest>(
                File.ReadAllText(path), JsonOpts);
        }
        catch { return null; }
    }

    public List<Manifest> ListQuarantine()
    {
        var result = new List<Manifest>();
        try
        {
            if (!Directory.Exists(QuarantineRoot)) return result;
            foreach (var dir in Directory.EnumerateDirectories(QuarantineRoot))
            {
                var manifest = ReadManifest(Path.GetFileName(dir));
                if (manifest != null && manifest.StoredCount > 0)
                    result.Add(manifest);
            }
        }
        catch { }
        result.Sort((a, b) => b.CreatedAt.CompareTo(a.CreatedAt));
        return result;
    }

    // ---------------- Limpeza ----------------

    /// <summary>
    /// Move os itens selecionados pra quarentena (ou apaga de vez, se
    /// <paramref name="useQuarantine"/> for falso — decisão explícita do
    /// usuário, com confirmação extra na interface). Cada caminho é
    /// revalidado contra a allowlist da sua categoria antes de tocar.
    /// </summary>
    public CleanResult Clean(
        IReadOnlyList<CategoryScan> selected,
        bool useQuarantine,
        IProgress<(int Done, int Total)>? progress,
        CancellationToken ct)
    {
        var plan = new List<(CategoryDef Category, CleanItem Item)>();
        foreach (var scan in selected)
            foreach (var item in scan.Items)
                plan.Add((scan.Category, item));

        string? operationId = null;
        Manifest? manifest = null;
        if (useQuarantine)
        {
            operationId = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" +
                          Guid.NewGuid().ToString("N")[..6];
            manifest = new Manifest
            {
                Id = operationId,
                CreatedAt = DateTime.Now,
                ExpiresAt = DateTime.Now.AddDays(7),
                Categories = selected.Select(s => s.Category.Title).Distinct().ToList(),
            };
            int seq = 0;
            foreach (var (_, item) in plan)
            {
                seq++;
                manifest.Items.Add(new ManifestItem
                {
                    Original = item.Path,
                    Stored = Path.Combine("files",
                        seq.ToString("D6") + Path.GetExtension(item.Path)),
                    Size = item.Size,
                    ModifiedAt = item.ModifiedAt,
                    Status = ItemStatus.Planned,
                });
            }
            // Manifesto gravado ANTES de mover: se algo cair no meio,
            // fica o registro do que foi planejado e de onde veio.
            WriteManifest(manifest);
            Directory.CreateDirectory(Path.Combine(OperationDir(operationId), "files"));
        }

        int done = 0, skipped = 0;
        long freed = 0, skippedBytes = 0;
        DateTime now = DateTime.Now;

        for (int i = 0; i < plan.Count; i++)
        {
            if (ct.IsCancellationRequested) break;
            var (category, item) = plan[i];
            var manifestItem = manifest?.Items[i];
            bool ok = false;
            try
            {
                // Revalidação completa no momento de tocar no arquivo.
                if (!IsAllowed(category, item.Path))
                    throw new InvalidOperationException("fora da allowlist");
                var file = new FileInfo(item.Path);
                if (!file.Exists) throw new FileNotFoundException(item.Path);
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("reparse point");
                if (category.MinAge > TimeSpan.Zero &&
                    file.LastWriteTime > now - category.MinAge)
                    throw new InvalidOperationException("modificado há menos de 24h");

                if (useQuarantine)
                {
                    string dest = Path.Combine(OperationDir(operationId!), manifestItem!.Stored);
                    File.Move(item.Path, dest); // move; não copia+apaga
                }
                else
                {
                    if ((file.Attributes & FileAttributes.ReadOnly) != 0)
                        file.Attributes &= ~FileAttributes.ReadOnly;
                    File.Delete(item.Path);
                }
                ok = true;
            }
            catch
            {
                // Em uso, bloqueado, sumiu ou revalidado fora: pula e conta.
                ok = false;
            }

            if (ok)
            {
                done++;
                freed += item.Size;
                if (manifestItem != null) manifestItem.Status = ItemStatus.Moved;
            }
            else
            {
                skipped++;
                skippedBytes += item.Size;
                if (manifestItem != null) manifestItem.Status = ItemStatus.Skipped;
            }
            if ((i & 0x3F) == 0 || i == plan.Count - 1)
                progress?.Report((i + 1, plan.Count));
        }

        if (manifest != null) WriteManifest(manifest);
        return new CleanResult(operationId, done, freed, skipped, skippedBytes, useQuarantine);
    }

    // ---------------- Restaurar / apagar quarentena ----------------

    public RestoreResult Restore(string operationId, CancellationToken ct)
    {
        var manifest = ReadManifest(operationId)
            ?? throw new InvalidOperationException("Manifesto da quarentena não encontrado.");
        int restored = 0, conflicts = 0, missing = 0, failed = 0;
        long bytes = 0;
        foreach (var item in manifest.Items.Where(
                 i => i.Status is ItemStatus.Moved or ItemStatus.Conflict))
        {
            ct.ThrowIfCancellationRequested();
            // Registro/serviço/inicialização são restaurados pelo
            // UninstallerEngine.RestoreExtras (backup .reg / payload).
            if (item.Kind is "Registro" or "Servico" or "Inicializacao")
                continue;
            string stored = Path.Combine(OperationDir(operationId), item.Stored);
            try
            {
                if (item.IsDirectory)
                {
                    if (!Directory.Exists(stored))
                    {
                        item.Status = ItemStatus.Missing;
                        missing++;
                        continue;
                    }
                    if (Directory.Exists(item.Original) || File.Exists(item.Original))
                    {
                        item.Status = ItemStatus.Conflict;
                        conflicts++;
                        continue;
                    }
                    string? dirParent = Path.GetDirectoryName(item.Original);
                    if (!string.IsNullOrEmpty(dirParent))
                        Directory.CreateDirectory(dirParent);
                    Directory.Move(stored, item.Original);
                    item.Status = ItemStatus.Restored;
                    restored++;
                    bytes += item.Size;
                    continue;
                }
                if (!File.Exists(stored))
                {
                    item.Status = ItemStatus.Missing;
                    missing++;
                    continue;
                }
                if (File.Exists(item.Original) || Directory.Exists(item.Original))
                {
                    // Nunca sobrescrever o que já existe no destino.
                    item.Status = ItemStatus.Conflict;
                    conflicts++;
                    continue;
                }
                string? parent = Path.GetDirectoryName(item.Original);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                File.Move(stored, item.Original);
                item.Status = ItemStatus.Restored;
                restored++;
                bytes += item.Size;
            }
            catch { failed++; }
        }
        WriteManifest(manifest);
        return new RestoreResult(restored, bytes, conflicts, missing, failed);
    }

    /// <summary>Apaga de vez uma operação da quarentena (só a pasta dela,
    /// validada dentro da raiz da quarentena).</summary>
    public long DeleteQuarantineOperation(string operationId)
    {
        if (operationId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            operationId.Contains(".."))
            throw new InvalidOperationException("Identificador de operação inválido.");
        string dir = Path.GetFullPath(OperationDir(operationId));
        string root = Path.GetFullPath(QuarantineRoot);
        if (!root.EndsWith(Path.DirectorySeparatorChar))
            root += Path.DirectorySeparatorChar;
        if (!dir.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Pasta fora da quarentena.");
        var manifest = ReadManifest(operationId);
        long bytes = manifest?.StoredBytes ?? 0;
        if (Directory.Exists(dir))
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var info = new FileInfo(file);
                    if ((info.Attributes & FileAttributes.ReadOnly) != 0)
                        info.Attributes &= ~FileAttributes.ReadOnly;
                }
                catch { }
            }
            Directory.Delete(dir, recursive: true);
        }
        return bytes;
    }

    // ---------------- Histórico ----------------

    public sealed class HistoryEntry
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public DateTime At { get; set; } = DateTime.Now;
        public string Type { get; set; } = ""; // analise | limpeza | restauracao | quarentena | inicializacao
        public string Title { get; set; } = "";
        public string Detail { get; set; } = "";
        public string? OperationId { get; set; }
        public long Bytes { get; set; }
        // Marco 3: desfazer de interruptor de inicialização.
        public string? StartupSource { get; set; }
        public string? StartupValueName { get; set; }
        public bool? StartupPreviousEnabled { get; set; }
        public string? UndoOfId { get; set; }
    }

    public List<HistoryEntry> LoadHistory()
    {
        try
        {
            if (!File.Exists(HistoryPath)) return new List<HistoryEntry>();
            var entries = JsonSerializer.Deserialize<List<HistoryEntry>>(
                File.ReadAllText(HistoryPath), JsonOpts);
            return entries ?? new List<HistoryEntry>();
        }
        catch
        {
            // Histórico corrompido não pode travar o app: guarda uma cópia
            // com carimbo e começa um novo.
            try
            {
                if (File.Exists(HistoryPath))
                    File.Move(HistoryPath, HistoryPath + ".corrompido-" +
                        DateTime.Now.ToString("yyyyMMddHHmmss"));
            }
            catch { }
            return new List<HistoryEntry>();
        }
    }

    public void AppendHistory(HistoryEntry entry)
    {
        try
        {
            var entries = LoadHistory();
            entries.Insert(0, entry);
            if (entries.Count > 300) entries.RemoveRange(300, entries.Count - 300);
            Directory.CreateDirectory(DataRoot);
            WriteJsonAtomic(HistoryPath, JsonSerializer.Serialize(entries, JsonOpts));
        }
        catch
        {
            // Falha ao registrar não desfaz a operação já feita; a tela
            // de Histórico mostra o que conseguiu ler.
        }
    }

    private static void WriteJsonAtomic(string path, string content)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, content);
        File.Move(tmp, path, overwrite: true);
    }
}
