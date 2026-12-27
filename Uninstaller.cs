using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
#if WINDOWS
using Microsoft.Win32;
#endif

namespace BiduCare;

/// <summary>
/// Marco 4 — Desinstalador + caça às sobras (estilo IObit Uninstaller,
/// com as proteções do projeto). Lista programas das chaves Uninstall,
/// roda o desinstalador OFICIAL, e depois varre (somente leitura) os
/// restos DAQUELE programa: pastas, atalhos, inicialização, tarefas,
/// serviços e chaves de registro de correspondência forte. Remoção só
/// com prévia item a item + confirmação: arquivos/pastas vão pra
/// quarentena existente, chaves de registro são exportadas pra .reg de
/// backup ANTES de apagar. Sem COM dinâmico, sem script, sem varredura
/// genérica de registro.
/// </summary>
public static class UninstallerEngine
{
    // ---------------- Programa instalado ----------------

    public sealed class ProgramInfo
    {
        public string Name { get; init; } = "";
        public string Publisher { get; init; } = "";
        public string Version { get; init; } = "";
        public long EstimatedSizeBytes { get; init; }
        public string InstallDate { get; init; } = "";   // dd/MM/yyyy ou ""
        public string InstallLocation { get; init; } = "";
        public string UninstallString { get; init; } = "";
        public string Hive { get; init; } = "";          // HKLM | HKCU
        public string KeyPath { get; init; } = "";       // caminho da chave Uninstall
        public bool IsSystemComponent { get; init; }
        public bool NoRemove { get; init; }

        public bool RequiresAdmin =>
            Hive == "HKLM" ||
            InstallLocation.StartsWith(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                StringComparison.OrdinalIgnoreCase) ||
            InstallLocation.StartsWith(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                StringComparison.OrdinalIgnoreCase) ||
            InstallLocation.StartsWith(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                StringComparison.OrdinalIgnoreCase);
    }

    private static readonly (string Hive, string Path)[] UninstallKeys =
    {
        ("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        ("HKLM", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
        ("HKCU", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
    };

    public static List<ProgramInfo> ListPrograms()
    {
        var programs = new List<ProgramInfo>();
#if WINDOWS
        foreach (var (hiveName, path) in UninstallKeys)
        {
            try
            {
                var hive = hiveName == "HKLM" ? Registry.LocalMachine : Registry.CurrentUser;
                using var root = hive.OpenSubKey(path, writable: false);
                if (root == null) continue;
                foreach (string subName in root.GetSubKeyNames())
                {
                    try
                    {
                        using var key = root.OpenSubKey(subName, writable: false);
                        if (key == null) continue;
                        string name = Str(key, "DisplayName");
                        string uninstall = Str(key, "UninstallString");
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        // Atualização de sistema (KB...) sem desinstalador: fora.
                        bool systemComponent = Int(key, "SystemComponent") == 1;
                        if (string.IsNullOrWhiteSpace(uninstall) && !systemComponent)
                            continue;
                        long sizeKb = Long(key, "EstimatedSize");
                        programs.Add(new ProgramInfo
                        {
                            Name = name.Trim(),
                            Publisher = Str(key, "Publisher").Trim(),
                            Version = Str(key, "DisplayVersion").Trim(),
                            EstimatedSizeBytes = sizeKb > 0 ? sizeKb * 1024 : 0,
                            InstallDate = FormatInstallDate(Str(key, "InstallDate")),
                            InstallLocation = Str(key, "InstallLocation").Trim().Trim('"'),
                            UninstallString = uninstall.Trim(),
                            Hive = hiveName,
                            KeyPath = path + "\\" + subName,
                            IsSystemComponent = systemComponent ||
                                string.IsNullOrWhiteSpace(uninstall),
                            NoRemove = Int(key, "NoRemove") == 1,
                        });
                    }
                    catch { /* entrada ilegível: pula */ }
                }
            }
            catch { }
        }
#endif
        // Deduplica (mesmo programa pode aparecer em HKLM e WOW6432).
        return programs
            .GroupBy(p => p.Name + "|" + p.Version, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(p => p.EstimatedSizeBytes).First())
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>A entrada ainda existe no registro? (confirma a desinstalação)</summary>
    public static bool EntryStillExists(ProgramInfo program)
    {
#if WINDOWS
        try
        {
            var hive = program.Hive == "HKLM" ? Registry.LocalMachine : Registry.CurrentUser;
            using var key = hive.OpenSubKey(program.KeyPath, writable: false);
            return key != null &&
                   !string.IsNullOrWhiteSpace(Str(key, "DisplayName"));
        }
        catch { return false; }
#else
        return false;
#endif
    }

    public static string FormatInstallDate(string raw)
    {
        raw = raw.Trim();
        if (raw.Length == 8 && raw.All(char.IsDigit) &&
            DateTime.TryParseExact(raw, "yyyyMMdd", null,
                System.Globalization.DateTimeStyles.None, out var date))
            return date.ToString("dd/MM/yyyy");
        return "";
    }

    // ---------------- Comando de desinstalação (lógica pura) ----------------

    public record UninstallCommand(string Exe, string Arguments);

    /// <summary>Parse seguro do UninstallString: caminho entre aspas ou
    /// cortando no .exe; MsiExec /I{GUID} vira /X{GUID} (desinstalar).
    /// QuietUninstallString nunca é usado aqui.</summary>
    public static UninstallCommand? ParseUninstallCommand(string? uninstallString)
    {
        if (string.IsNullOrWhiteSpace(uninstallString)) return null;
        string cmd = uninstallString.Trim();
        string exe, args;
        if (cmd.StartsWith('"'))
        {
            int end = cmd.IndexOf('"', 1);
            if (end <= 1) return null;
            exe = cmd[1..end];
            args = cmd[(end + 1)..].Trim();
        }
        else
        {
            int exeEnd = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeEnd >= 0)
            {
                exe = cmd[..(exeEnd + 4)];
                args = cmd[(exeEnd + 4)..].Trim();
            }
            else
            {
                int space = cmd.IndexOf(' ');
                exe = space > 0 ? cmd[..space] : cmd;
                args = space > 0 ? cmd[(space + 1)..].Trim() : "";
            }
        }
        exe = Environment.ExpandEnvironmentVariables(exe.Trim());
        if (exe.Length == 0) return null;

        string exeName = Path.GetFileName(exe.Replace('\\', '/'));
        if (exeName.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase) ||
            exeName.Equals("msiexec", StringComparison.OrdinalIgnoreCase))
        {
            // /I{GUID} instala/repara; desinstalar é /X{GUID}.
            args = System.Text.RegularExpressions.Regex.Replace(
                args, @"(?i)/I(?=\{)", "/X");
            if (!args.Contains("/X", StringComparison.OrdinalIgnoreCase) &&
                !args.Contains("/x", StringComparison.Ordinal))
                return null; // sem GUID não dá pra desinstalar com segurança
        }
        return new UninstallCommand(exe, args);
    }

    // ---------------- Correspondência de sobras (lógica pura) ----------------

    private static readonly string[] NoiseWords =
    {
        "version", "versao", "versão", "setup", "installer", "install",
        "uninstall", "x64", "x86", "64-bit", "32-bit", "bit", "for",
        "windows", "microsoft", "edition", "edicao", "edição", "free",
        "pro", "premium", "update", "updater", "launcher", "client",
        "the", "and", "de", "do", "da", "para",
    };

    /// <summary>Nome normalizado pra comparar: minúsculo, só letras/números,
    /// sem palavras de ruído nem números de versão soltos.</summary>
    public static string NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var tokens = name.ToLowerInvariant()
            .Split(new[] { ' ', '-', '_', '.', '(', ')', '[', ']', ',', '+', '&', '/' },
                StringSplitOptions.RemoveEmptyEntries)
            .Where(t => !NoiseWords.Contains(t))
            .Where(t => !t.All(c => char.IsDigit(c) || c == '.'))
            .Select(t => new string(t.Where(char.IsLetterOrDigit).ToArray()))
            .Where(t => t.Length > 0);
        return string.Join(" ", tokens);
    }

    public enum Confidence { Alta, Media }

    /// <summary>
    /// Confiança de que um candidato (pasta/chave/atalho) é do programa.
    /// Alta: nome normalizado igual ou um contém o outro inteiro.
    /// Média: editor+parte do nome, ou sobreposição forte de palavras.
    /// Null: não é sobra dele (não listar).
    /// </summary>
    public static Confidence? MatchConfidence(
        string programName, string publisher, string candidate)
    {
        string prog = NormalizeName(programName);
        string cand = NormalizeName(candidate);
        string pub = NormalizeName(publisher);
        if (prog.Length < 3 || cand.Length < 3) return null;
        if (cand == prog) return Confidence.Alta;
        // "spotify" dentro de "spotify ab" ou "ab spotify": contém inteiro.
        if (ContainsWhole(cand, prog) || ContainsWhole(prog, cand))
            return Confidence.Alta;
        // Editor + primeira palavra forte do programa.
        string firstToken = prog.Split(' ')[0];
        if (pub.Length >= 3 && firstToken.Length >= 4 &&
            ContainsWhole(cand, pub) && cand.Contains(firstToken))
            return Confidence.Media;
        // Sobreposição: maioria das palavras do programa no candidato.
        var progTokens = prog.Split(' ').Where(t => t.Length >= 4).ToHashSet();
        var candTokens = cand.Split(' ').ToHashSet();
        if (progTokens.Count >= 2 &&
            progTokens.Count(t => candTokens.Contains(t)) >=
                Math.Ceiling(progTokens.Count * 0.75))
            return Confidence.Media;
        return null;
    }

    private static bool ContainsWhole(string haystack, string needle)
    {
        if (needle.Length == 0) return false;
        int idx = haystack.IndexOf(needle, StringComparison.Ordinal);
        while (idx >= 0)
        {
            bool leftOk = idx == 0 || haystack[idx - 1] == ' ';
            int end = idx + needle.Length;
            bool rightOk = end == haystack.Length || haystack[end] == ' ';
            if (leftOk && rightOk) return true;
            idx = haystack.IndexOf(needle, idx + 1, StringComparison.Ordinal);
        }
        return false;
    }

    /// <summary>Pasta que NUNCA pode ser tratada como sobra: raiz de disco,
    /// Windows, Program Files, perfil do usuário etc.</summary>
    public static bool IsProtectedFolder(string path)
    {
        try
        {
            string raw = path.Trim().Replace('/', '\\').TrimEnd('\\');
            // Raiz de disco e pastas do sistema em qualquer ambiente.
            if (System.Text.RegularExpressions.Regex.IsMatch(raw, @"^[A-Za-z]:$"))
                return true;
            if (System.Text.RegularExpressions.Regex.IsMatch(raw,
                    @"(?i)^[A-Za-z]:\\(Windows|Program Files|Program Files \(x86\))$"))
                return true;
            if (System.Text.RegularExpressions.Regex.IsMatch(raw,
                    @"(?i)^[A-Za-z]:\\Windows\\"))
                return true;
            string full = Path.GetFullPath(path).TrimEnd('\\', '/');
            if (full.Length <= 3) return true; // raiz C:\
            string[] protectedRoots =
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            };
            foreach (string root in protectedRoots)
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                if (string.Equals(full, root.TrimEnd('\\', '/'),
                        StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            // Direto dentro de C:\Windows também não.
            string windows = Environment.GetFolderPath(
                Environment.SpecialFolder.Windows).TrimEnd('\\', '/');
            if (windows.Length > 0 &&
                full.StartsWith(windows + "\\", StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }
        catch { return true; }
    }

    // ---------------- Sobras ----------------

    public enum LeftoverKind
    {
        Pasta, Arquivo, Atalho, Inicializacao, Tarefa, Servico, Registro
    }

    public sealed class Leftover
    {
        public LeftoverKind Kind { get; init; }
        public string Title { get; init; } = "";
        public string Detail { get; init; } = "";      // caminho ou chave
        public long SizeBytes { get; init; }
        public Confidence Confidence { get; init; }
        public bool DefaultChecked => Confidence == Confidence.Alta && Warning == null;
        public string? Warning { get; init; }
        public bool RequiresAdmin { get; init; }
        // Payload pra remoção/restauração (JSON quando precisa).
        public string Payload { get; init; } = "";
    }

    /// <summary>Raízes varridas — substituíveis nos testes.</summary>
    public sealed class ScanRoots
    {
        public string Roaming { get; init; } =
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        public string Local { get; init; } =
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        public string ProgramData { get; init; } =
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        public string[] ShortcutFolders { get; init; } =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
        };
        public string SavedGames { get; init; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Saved Games");
        public bool IncludeRegistryAndSystem { get; init; } = true;
    }

    private static long FolderSize(string path, int maxFiles = 20000)
    {
        long total = 0;
        int count = 0;
        try
        {
            var stack = new Stack<string>();
            stack.Push(path);
            while (stack.Count > 0 && count < maxFiles)
            {
                string dir = stack.Pop();
                IEnumerable<FileSystemInfo> entries;
                try { entries = new DirectoryInfo(dir).EnumerateFileSystemInfos(); }
                catch { continue; }
                try
                {
                    foreach (var entry in entries)
                    {
                        try
                        {
                            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                                continue;
                            if (entry is DirectoryInfo sub) stack.Push(sub.FullName);
                            else if (entry is FileInfo file)
                            {
                                total += file.Length;
                                if (++count >= maxFiles) break;
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }
        catch { }
        return total;
    }

    private static bool IsReparse(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch { return true; }
    }

    private static bool UnderFolder(string? path, string? folder)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(folder))
            return false;
        try
        {
            string f = Path.GetFullPath(folder).TrimEnd('\\', '/') + "\\";
            string p = Path.GetFullPath(path);
            return p.StartsWith(f, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(p.TrimEnd('\\', '/'), f.TrimEnd('\\'),
                       StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>Varredura somente leitura das sobras do programa.</summary>
    public static List<Leftover> ScanLeftovers(ProgramInfo program, ScanRoots? roots = null)
    {
        roots ??= new ScanRoots();
        var leftovers = new List<Leftover>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string installDir = program.InstallLocation.Trim().Trim('"');

        void AddFolder(string path, Confidence confidence, string? warning,
                       string titlePrefix)
        {
            try
            {
                string full = Path.GetFullPath(path);
                if (!Directory.Exists(full) || IsReparse(full)) return;
                if (IsProtectedFolder(full)) return;
                if (!seenPaths.Add(full)) return;
                leftovers.Add(new Leftover
                {
                    Kind = LeftoverKind.Pasta,
                    Title = $"{titlePrefix}: {Path.GetFileName(full.TrimEnd('\\', '/'))}",
                    Detail = full,
                    SizeBytes = FolderSize(full),
                    Confidence = confidence,
                    Warning = warning,
                    RequiresAdmin = UnderFolder(full,
                        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)) ||
                        UnderFolder(full,
                            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)) ||
                        UnderFolder(full, roots.ProgramData),
                });
            }
            catch { }
        }

        // 1) Pasta de instalação restante.
        if (!string.IsNullOrWhiteSpace(installDir) && Directory.Exists(installDir))
            AddFolder(installDir, Confidence.Alta, null, "Pasta de instalação restante");

        // 2) AppData Roaming/Local e ProgramData: pastas com nome do
        //    programa (Alta) ou editor+programa (Média). Pasta só do
        //    editor = compartilhada, fora (pode ter outros programas).
        foreach (var (root, label) in new[]
                 {
                     (roots.Roaming, "AppData Roaming"),
                     (roots.Local, "AppData Local"),
                     (roots.ProgramData, "ProgramData"),
                 })
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                foreach (string dir in Directory.EnumerateDirectories(root))
                {
                    string name = Path.GetFileName(dir);
                    var confidence = MatchConfidence(program.Name, program.Publisher, name);
                    if (confidence != null)
                    {
                        AddFolder(dir, confidence.Value, null, $"Pasta em {label}");
                        continue;
                    }
                    // Editor\Programa dentro da pasta do editor.
                    if (NormalizeName(name) == NormalizeName(program.Publisher) &&
                        NormalizeName(program.Publisher).Length >= 3)
                    {
                        try
                        {
                            foreach (string sub in Directory.EnumerateDirectories(dir))
                            {
                                var subConf = MatchConfidence(
                                    program.Name, program.Publisher, Path.GetFileName(sub));
                                if (subConf != null)
                                    AddFolder(sub, subConf.Value, null, $"Pasta em {label}");
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        // 3) Saves/arquivos do usuário: só Média, desmarcado, com aviso.
        try
        {
            if (Directory.Exists(roots.SavedGames))
            {
                foreach (string dir in Directory.EnumerateDirectories(roots.SavedGames))
                {
                    if (MatchConfidence(program.Name, program.Publisher,
                            Path.GetFileName(dir)) != null)
                        AddFolder(dir, Confidence.Media,
                            "Pode conter saves do jogo/programa. Só apaga se tiveres certeza.",
                            "Saves em Saved Games");
                }
            }
        }
        catch { }

        // 4) Atalhos órfãos apontando pra pasta do programa (ou nome forte).
        foreach (string folder in roots.ShortcutFolders)
        {
            try
            {
                if (!Directory.Exists(folder)) continue;
                foreach (string link in Directory.EnumerateFiles(
                             folder, "*.lnk", SearchOption.AllDirectories))
                {
                    string? target = ShortcutLink.ReadTarget(link);
                    bool pointsToProgram =
                        !string.IsNullOrWhiteSpace(installDir) &&
                        UnderFolder(target, installDir);
                    bool targetGone = target != null &&
                        !File.Exists(target) && !Directory.Exists(target);
                    var nameConf = MatchConfidence(program.Name, program.Publisher,
                        Path.GetFileNameWithoutExtension(link));
                    if (!pointsToProgram && !(targetGone && nameConf == Confidence.Alta))
                        continue;
                    if (!seenPaths.Add(link)) continue;
                    leftovers.Add(new Leftover
                    {
                        Kind = LeftoverKind.Atalho,
                        Title = $"Atalho: {Path.GetFileNameWithoutExtension(link)}",
                        Detail = link,
                        SizeBytes = SafeFileSize(link),
                        Confidence = Confidence.Alta,
                        RequiresAdmin = UnderFolder(link,
                            Environment.GetFolderPath(
                                Environment.SpecialFolder.CommonStartMenu)) ||
                            UnderFolder(link,
                                Environment.GetFolderPath(
                                    Environment.SpecialFolder.CommonDesktopDirectory)),
                    });
                }
            }
            catch { }
        }

        if (roots.IncludeRegistryAndSystem)
        {
            ScanStartupLeftovers(program, installDir, leftovers);
            ScanTaskLeftovers(program, installDir, leftovers);
            ScanServiceLeftovers(program, installDir, leftovers);
            ScanRegistryLeftovers(program, leftovers);
        }

        return leftovers
            .OrderBy(l => l.Confidence)
            .ThenBy(l => l.Kind)
            .ThenByDescending(l => l.SizeBytes)
            .ToList();
    }

    private static long SafeFileSize(string path)
    {
        try { return new FileInfo(path).Length; } catch { return 0; }
    }

    private static void ScanStartupLeftovers(
        ProgramInfo program, string installDir, List<Leftover> leftovers)
    {
        try
        {
            foreach (var item in StartupEngine.ListItems().Items)
            {
                if (item.Protected) continue; // ExitLag/sistema: nunca
                bool underInstall = UnderFolder(item.ExecutablePath, installDir);
                var nameConf = MatchConfidence(program.Name, program.Publisher, item.Name);
                if (!underInstall && nameConf != Confidence.Alta) continue;
                if (item.IsTask) continue; // tarefas têm varredura própria
                leftovers.Add(new Leftover
                {
                    Kind = LeftoverKind.Inicializacao,
                    Title = $"Inicialização: {item.Name}",
                    Detail = $"{item.Origin} · {item.Detail}",
                    Confidence = underInstall ? Confidence.Alta : Confidence.Media,
                    RequiresAdmin = item.RequiresAdmin,
                    Payload = JsonSerializer.Serialize(new StartupPayload
                    {
                        Source = item.Source.ToString(),
                        ValueName = item.ValueName,
                        Command = item.Detail,
                    }),
                });
            }
        }
        catch { }
    }

    public sealed class StartupPayload
    {
        public string Source { get; set; } = "";
        public string ValueName { get; set; } = "";
        public string Command { get; set; } = "";
    }

    private static void ScanTaskLeftovers(
        ProgramInfo program, string installDir, List<Leftover> leftovers)
    {
        try
        {
            string root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "System32", "Tasks");
            if (!Directory.Exists(root)) return;
            foreach (string file in Directory.EnumerateFiles(root))
            {
                string taskName = Path.GetFileName(file);
                StartupEngine.TaskInfo? task;
                try { task = ParseAnyTaskXml(taskName, File.ReadAllText(file)); }
                catch { continue; }
                if (task == null) continue;
                string? exe = StartupEngine.ParseCommandExecutable(task.Command);
                bool underInstall = UnderFolder(exe, installDir);
                bool exeGone = exe != null && !File.Exists(exe);
                var nameConf = MatchConfidence(program.Name, program.Publisher, taskName);
                if (!underInstall && !(exeGone && nameConf == Confidence.Alta)) continue;
                if (taskName.Contains("exitlag", StringComparison.OrdinalIgnoreCase))
                    continue; // protegido, sempre
                leftovers.Add(new Leftover
                {
                    Kind = LeftoverKind.Tarefa,
                    Title = $"Tarefa agendada: {taskName}",
                    Detail = task.Command,
                    SizeBytes = SafeFileSize(file),
                    Confidence = Confidence.Alta,
                    RequiresAdmin = true,
                    Payload = file,
                });
            }
        }
        catch { }
    }

    /// <summary>Como ParseTaskXml, mas qualquer gatilho (não só logon).</summary>
    public static StartupEngine.TaskInfo? ParseAnyTaskXml(string taskName, string xml)
    {
        try
        {
            var doc = System.Xml.Linq.XDocument.Parse(xml);
            var ns = doc.Root?.Name.Namespace ?? "";
            var exec = doc.Descendants(ns + "Exec").FirstOrDefault();
            string command = exec?.Element(ns + "Command")?.Value?.Trim() ?? "";
            if (command.Length == 0) return null;
            string arguments = exec?.Element(ns + "Arguments")?.Value?.Trim() ?? "";
            bool enabled = !string.Equals(
                doc.Descendants(ns + "Settings").FirstOrDefault()
                   ?.Element(ns + "Enabled")?.Value,
                "false", StringComparison.OrdinalIgnoreCase);
            return new StartupEngine.TaskInfo(taskName, command, arguments, null, enabled, null);
        }
        catch { return null; }
    }

    private static void ScanServiceLeftovers(
        ProgramInfo program, string installDir, List<Leftover> leftovers)
    {
#if WINDOWS
        try
        {
            using var services = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services", writable: false);
            if (services == null) return;
            foreach (string name in services.GetSubKeyNames())
            {
                try
                {
                    using var key = services.OpenSubKey(name, writable: false);
                    if (key == null) continue;
                    string imagePath = Str(key, "ImagePath");
                    if (string.IsNullOrWhiteSpace(imagePath)) continue;
                    string? exe = StartupEngine.ParseCommandExecutable(
                        Environment.ExpandEnvironmentVariables(imagePath));
                    if (!UnderFolder(exe, installDir)) continue;
                    if (exe != null && File.Exists(exe)) continue; // ainda existe
                    leftovers.Add(new Leftover
                    {
                        Kind = LeftoverKind.Servico,
                        Title = "Serviço órfão: " + (Str(key, "DisplayName") is { Length: > 0 } d ? d : name),
                        Detail = $@"HKLM\SYSTEM\CurrentControlSet\Services\{name} · {imagePath}",
                        Confidence = Confidence.Alta,
                        Warning = "Remover serviço exige administrador e confirmação à parte. " +
                                  "O backup .reg permite restaurar a chave.",
                        RequiresAdmin = true,
                        Payload = name,
                    });
                }
                catch { }
            }
        }
        catch { }
#endif
    }

    private static void ScanRegistryLeftovers(
        ProgramInfo program, List<Leftover> leftovers)
    {
#if WINDOWS
        // A chave Uninstall restante (exata).
        if (EntryStillExists(program))
        {
            leftovers.Add(new Leftover
            {
                Kind = LeftoverKind.Registro,
                Title = "Chave de desinstalação restante",
                Detail = $@"{program.Hive}\{program.KeyPath}",
                Confidence = Confidence.Alta,
                RequiresAdmin = program.Hive == "HKLM",
                Payload = JsonSerializer.Serialize(new RegistryPayload
                    { Hive = program.Hive, Path = program.KeyPath }),
            });
        }

        // Software\<Editor>\<Programa> e Software\<Programa> — só
        // correspondência forte, nunca varredura genérica.
        foreach (var (hiveName, hive, prefix) in new[]
                 {
                     ("HKCU", Registry.CurrentUser, @"SOFTWARE"),
                     ("HKLM", Registry.LocalMachine, @"SOFTWARE"),
                     ("HKLM", Registry.LocalMachine, @"SOFTWARE\WOW6432Node"),
                 })
        {
            try
            {
                using var software = hive.OpenSubKey(prefix, writable: false);
                if (software == null) continue;
                foreach (string subName in software.GetSubKeyNames())
                {
                    if (subName.Equals("Microsoft", StringComparison.OrdinalIgnoreCase) ||
                        subName.Equals("Classes", StringComparison.OrdinalIgnoreCase) ||
                        subName.Equals("Policies", StringComparison.OrdinalIgnoreCase) ||
                        subName.Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var conf = MatchConfidence(program.Name, program.Publisher, subName);
                    if (conf == Confidence.Alta)
                    {
                        AddRegistryLeftover(leftovers, hiveName,
                            prefix + "\\" + subName, conf.Value);
                        continue;
                    }
                    if (NormalizeName(subName) == NormalizeName(program.Publisher) &&
                        NormalizeName(program.Publisher).Length >= 3)
                    {
                        try
                        {
                            using var publisherKey =
                                software.OpenSubKey(subName, writable: false);
                            if (publisherKey == null) continue;
                            foreach (string inner in publisherKey.GetSubKeyNames())
                            {
                                var innerConf = MatchConfidence(
                                    program.Name, program.Publisher, inner);
                                if (innerConf != null)
                                    AddRegistryLeftover(leftovers, hiveName,
                                        $@"{prefix}\{subName}\{inner}", innerConf.Value);
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }
#endif
    }

    private static void AddRegistryLeftover(
        List<Leftover> leftovers, string hive, string path, Confidence confidence)
    {
        string detail = $@"{hive}\{path}";
        if (leftovers.Any(l => l.Detail.Equals(detail, StringComparison.OrdinalIgnoreCase)))
            return;
        leftovers.Add(new Leftover
        {
            Kind = LeftoverKind.Registro,
            Title = $"Chave de registro: {path.Split('\\').Last()}",
            Detail = detail,
            Confidence = confidence,
            RequiresAdmin = hive == "HKLM",
            Payload = JsonSerializer.Serialize(new RegistryPayload
                { Hive = hive, Path = path }),
        });
    }

    public sealed class RegistryPayload
    {
        public string Hive { get; set; } = "";
        public string Path { get; set; } = "";
    }

    // ---------------- Exportação .reg (lógica pura + leitura) ----------------

    public sealed class RegValue
    {
        public string Name { get; init; } = "";       // "" = (Padrão)
        public string Kind { get; init; } = "String"; // String|ExpandString|DWord|QWord|Binary|MultiString
        public object? Value { get; init; }
    }

    public sealed class RegKeyData
    {
        public string Path { get; init; } = "";       // HKEY_...\caminho
        public List<RegValue> Values { get; init; } = new();
        public List<RegKeyData> SubKeys { get; init; } = new();
    }

    private static string EscapeReg(string text) =>
        text.Replace("\\", "\\\\").Replace("\"", "\\\"");

    /// <summary>Formata uma árvore de registro no formato .reg oficial
    /// (Windows Registry Editor Version 5.00), importável pelo reg.exe.</summary>
    public static string FormatRegFile(RegKeyData root)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Windows Registry Editor Version 5.00");
        sb.AppendLine();
        AppendRegKey(sb, root);
        return sb.ToString();
    }

    private static void AppendRegKey(StringBuilder sb, RegKeyData key)
    {
        sb.AppendLine($"[{key.Path}]");
        foreach (var value in key.Values)
        {
            string name = value.Name.Length == 0 ? "@" : $"\"{EscapeReg(value.Name)}\"";
            string data = value.Kind switch
            {
                "DWord" => $"dword:{Convert.ToUInt32(value.Value ?? 0):x8}",
                "QWord" => "hex(b):" + string.Join(",",
                    BitConverter.GetBytes(Convert.ToUInt64(value.Value ?? 0))
                        .Select(b => b.ToString("x2"))),
                "Binary" => "hex:" + string.Join(",",
                    ((byte[])(value.Value ?? Array.Empty<byte>()))
                        .Select(b => b.ToString("x2"))),
                "ExpandString" => "hex(2):" + string.Join(",",
                    Encoding.Unicode.GetBytes((value.Value?.ToString() ?? "") + "\0")
                        .Select(b => b.ToString("x2"))),
                "MultiString" => "hex(7):" + string.Join(",",
                    Encoding.Unicode.GetBytes(
                        string.Join("\0", (string[])(value.Value ?? Array.Empty<string>())) + "\0\0")
                        .Select(b => b.ToString("x2"))),
                _ => $"\"{EscapeReg(value.Value?.ToString() ?? "")}\"",
            };
            sb.AppendLine($"{name}={data}");
        }
        sb.AppendLine();
        foreach (var sub in key.SubKeys) AppendRegKey(sb, sub);
    }

    public static string HiveLongName(string hive) => hive switch
    {
        "HKLM" => "HKEY_LOCAL_MACHINE",
        "HKCU" => "HKEY_CURRENT_USER",
        _ => hive,
    };

#if WINDOWS
    private static RegKeyData ReadRegTree(RegistryKey key, string fullPath, int depth = 0)
    {
        var data = new RegKeyData { Path = fullPath };
        foreach (string valueName in key.GetValueNames())
        {
            try
            {
                var kind = key.GetValueKind(valueName);
                object? value = key.GetValue(valueName, null,
                    RegistryValueOptions.DoNotExpandEnvironmentNames);
                data.Values.Add(new RegValue
                {
                    Name = valueName,
                    Kind = kind.ToString(),
                    Value = value,
                });
            }
            catch { }
        }
        if (depth < 12)
        {
            foreach (string subName in key.GetSubKeyNames())
            {
                try
                {
                    using var sub = key.OpenSubKey(subName, writable: false);
                    if (sub != null)
                        data.SubKeys.Add(ReadRegTree(sub, fullPath + "\\" + subName, depth + 1));
                }
                catch { }
            }
        }
        return data;
    }

    /// <summary>Exporta a chave (com subchaves) pra um .reg de backup.</summary>
    public static void ExportRegistryKey(string hiveName, string path, string destFile)
    {
        var hive = hiveName == "HKLM" ? Registry.LocalMachine : Registry.CurrentUser;
        using var key = hive.OpenSubKey(path, writable: false)
            ?? throw new InvalidOperationException($"Chave não encontrada: {hiveName}\\{path}");
        var tree = ReadRegTree(key, HiveLongName(hiveName) + "\\" + path);
        // .reg 5.00 é Unicode (UTF-16LE com BOM).
        File.WriteAllText(destFile, FormatRegFile(tree), Encoding.Unicode);
    }

    public static void DeleteRegistryKey(string hiveName, string path)
    {
        var hive = hiveName == "HKLM" ? Registry.LocalMachine : Registry.CurrentUser;
        hive.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
    }

    /// <summary>Reimporta um .reg de backup com a ferramenta oficial.</summary>
    public static (bool Ok, string Message) ImportRegFile(string regFile)
    {
        try
        {
            var info = new ProcessStartInfo("reg.exe", $"import \"{regFile}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(info)
                ?? throw new InvalidOperationException("reg.exe não iniciou.");
            string output = process.StandardOutput.ReadToEnd() +
                            process.StandardError.ReadToEnd();
            process.WaitForExit(30000);
            return (process.ExitCode == 0, output.Trim());
        }
        catch (Exception ex) { return (false, ex.Message); }
    }
#endif

    // ---------------- Ponto de restauração ----------------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RestorePointInfo
    {
        public int EventType;
        public int RestorePointType;
        public long SequenceNumber;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string Description;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StateMgrStatus
    {
        public int Status;
        public long SequenceNumber;
    }

    [DllImport("srclient.dll", CharSet = CharSet.Unicode)]
    private static extern bool SRSetRestorePoint(
        ref RestorePointInfo info, out StateMgrStatus status);

    /// <summary>Cria ponto de restauração via SRSetRestorePoint (sem COM).
    /// Exige administrador e proteção do sistema ligada; falha é
    /// reportada, nunca silenciosa.</summary>
    public static (bool Ok, string Message) CreateRestorePoint(string description)
    {
#if WINDOWS
        try
        {
            var info = new RestorePointInfo
            {
                EventType = 100,          // BEGIN_SYSTEM_CHANGE
                RestorePointType = 1,     // APPLICATION_UNINSTALL
                SequenceNumber = 0,
                Description = description.Length > 200
                    ? description[..200] : description,
            };
            if (!SRSetRestorePoint(ref info, out var status))
                return (false,
                    "O Windows recusou criar o ponto de restauração " +
                    $"(código {status.Status}). Pode ser falta de administrador, " +
                    "proteção do sistema desligada ou um ponto já criado nas " +
                    "últimas 24h.");
            var end = new RestorePointInfo
            {
                EventType = 101,          // END_SYSTEM_CHANGE
                RestorePointType = 1,
                SequenceNumber = status.SequenceNumber,
                Description = info.Description,
            };
            SRSetRestorePoint(ref end, out _);
            return (true, "Ponto de restauração criado.");
        }
        catch (Exception ex)
        {
            return (false, "Não consegui criar o ponto de restauração: " + ex.Message);
        }
#else
        return (false, "Ponto de restauração só existe no Windows.");
#endif
    }

    // ---------------- Executar desinstalador oficial ----------------

    public sealed record UninstallOutcome(
        bool Started, int? ExitCode, bool EntryGone, bool RebootRequired,
        string Message);

    /// <summary>Roda o desinstalador oficial (interface dele, nada de
    /// silencioso) e espera terminar. Não mata o processo: quem decide
    /// é o usuário na janela do desinstalador.</summary>
    public static async Task<UninstallOutcome> RunOfficialUninstallerAsync(
        ProgramInfo program, CancellationToken ct)
    {
        var command = ParseUninstallCommand(program.UninstallString);
        if (command == null)
            return new UninstallOutcome(false, null, false, false,
                "Não consegui entender o comando de desinstalação deste programa. " +
                "Nada foi alterado.");
        Process? process;
        try
        {
            var info = new ProcessStartInfo(command.Exe, command.Arguments)
            {
                UseShellExecute = true,
            };
            string? workDir = Path.GetDirectoryName(command.Exe);
            if (!string.IsNullOrWhiteSpace(workDir) && Directory.Exists(workDir))
                info.WorkingDirectory = workDir;
            process = Process.Start(info);
        }
        catch (Exception ex)
        {
            return new UninstallOutcome(false, null, false, false,
                "O desinstalador oficial não abriu: " + ex.Message +
                " Nada foi alterado.");
        }
        if (process == null)
            return new UninstallOutcome(false, null, false, false,
                "O desinstalador oficial não abriu. Nada foi alterado.");

        int? exitCode = null;
        try
        {
            await process.WaitForExitAsync(ct);
            exitCode = process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            return new UninstallOutcome(true, null, false, false,
                "Espera cancelada; o desinstalador pode continuar aberto.");
        }
        finally { process.Dispose(); }

        // Alguns desinstaladores lançam um processo filho e fecham o pai:
        // espera um pouco e reconfere a entrada antes de concluir.
        bool gone = !EntryStillExists(program);
        for (int i = 0; i < 10 && !gone; i++)
        {
            await Task.Delay(1000, CancellationToken.None);
            gone = !EntryStillExists(program);
        }

        bool reboot = exitCode is 3010 or 1641;
        string message = (gone, reboot, exitCode) switch
        {
            (true, true, _) =>
                "Desinstalado, mas o Windows pede reinício pra concluir. " +
                "As sobras só serão caçadas depois do reinício.",
            (true, false, _) => "Desinstalação confirmada: a entrada sumiu do registro.",
            (false, _, 1602) =>
                "A desinstalação foi cancelada na janela do desinstalador. " +
                "O programa continua instalado.",
            (false, true, _) =>
                "O desinstalador pede reinício e a entrada ainda existe. " +
                "Reinicia o PC e confere de novo antes de caçar sobras.",
            _ =>
                "O desinstalador fechou, mas a entrada do programa ainda existe " +
                "no registro. Pode ter sido cancelado ou falhado — nada de " +
                "sobras por enquanto.",
        };
        return new UninstallOutcome(true, exitCode, gone, reboot, message);
    }

    // ---------------- Remoção das sobras ----------------

    public sealed record RemovalResult(
        string OperationId, int Removed, int Failed, long Bytes,
        List<string> Failures);

    /// <summary>
    /// Remove as sobras marcadas. Arquivos/pastas/atalhos/tarefas vão pra
    /// quarentena (manifesto gravado ANTES de tocar); registro é
    /// exportado pra .reg dentro da operação antes de apagar; entrada de
    /// inicialização é removida com payload pra restaurar. Falha num
    /// item não desfaz os outros, mas é reportada item a item.
    /// </summary>
    public static RemovalResult RemoveLeftovers(
        CleanupEngine engine, ProgramInfo program,
        IReadOnlyList<Leftover> selected, CancellationToken ct)
    {
        var manifest = engine.BeginOperation($"Sobras de {program.Name}");
        string opDir = engine.OperationPath(manifest.Id);
        string filesDir = Path.Combine(opDir, "files");
        Directory.CreateDirectory(filesDir);

        int seq = 0;
        var plan = new List<(Leftover Leftover, CleanupEngine.ManifestItem Item)>();
        foreach (var leftover in selected)
        {
            seq++;
            var item = new CleanupEngine.ManifestItem
            {
                Original = leftover.Kind is LeftoverKind.Pasta or LeftoverKind.Arquivo
                    or LeftoverKind.Atalho
                    ? leftover.Detail
                    : leftover.Kind == LeftoverKind.Tarefa
                        ? leftover.Payload
                        : leftover.Detail,
                Size = leftover.SizeBytes,
                ModifiedAt = DateTime.Now,
                Status = CleanupEngine.ItemStatus.Planned,
                Kind = leftover.Kind.ToString(),
                IsDirectory = leftover.Kind == LeftoverKind.Pasta,
                Extra = leftover.Payload,
            };
            if (leftover.Kind is LeftoverKind.Pasta or LeftoverKind.Arquivo
                or LeftoverKind.Atalho or LeftoverKind.Tarefa)
            {
                item.Stored = Path.Combine("files",
                    seq.ToString("D6") +
                    (leftover.Kind == LeftoverKind.Pasta ? ".dir"
                        : Path.GetExtension(item.Original)));
            }
            else if (leftover.Kind is LeftoverKind.Registro or LeftoverKind.Servico)
            {
                item.Stored = Path.Combine("files",
                    seq.ToString("D6") + "-backup.reg");
            }
            manifest.Items.Add(item);
            plan.Add((leftover, item));
        }
        engine.SaveManifest(manifest); // antes de tocar em qualquer coisa

        int removed = 0, failed = 0;
        long bytes = 0;
        var failures = new List<string>();

        foreach (var (leftover, item) in plan)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                switch (leftover.Kind)
                {
                    case LeftoverKind.Pasta:
                        if (IsProtectedFolder(item.Original))
                            throw new InvalidOperationException("pasta protegida");
                        if (IsReparse(item.Original))
                            throw new InvalidOperationException("reparse point não é movido");
                        Directory.Move(item.Original,
                            Path.Combine(opDir, item.Stored));
                        break;
                    case LeftoverKind.Arquivo:
                    case LeftoverKind.Atalho:
                    case LeftoverKind.Tarefa:
                        if (IsReparse(item.Original))
                            throw new InvalidOperationException("reparse point não é movido");
                        File.Move(item.Original, Path.Combine(opDir, item.Stored));
                        break;
                    case LeftoverKind.Registro:
                    {
#if WINDOWS
                        var payload = JsonSerializer.Deserialize<RegistryPayload>(
                            leftover.Payload)
                            ?? throw new InvalidOperationException("payload inválido");
                        ExportRegistryKey(payload.Hive, payload.Path,
                            Path.Combine(opDir, item.Stored));
                        DeleteRegistryKey(payload.Hive, payload.Path);
#else
                        throw new PlatformNotSupportedException();
#endif
                        break;
                    }
                    case LeftoverKind.Servico:
                    {
#if WINDOWS
                        string servicePath =
                            $@"SYSTEM\CurrentControlSet\Services\{leftover.Payload}";
                        ExportRegistryKey("HKLM", servicePath,
                            Path.Combine(opDir, item.Stored));
                        DeleteService(leftover.Payload);
#else
                        throw new PlatformNotSupportedException();
#endif
                        break;
                    }
                    case LeftoverKind.Inicializacao:
                    {
#if WINDOWS
                        var payload = JsonSerializer.Deserialize<StartupPayload>(
                            leftover.Payload)
                            ?? throw new InvalidOperationException("payload inválido");
                        RemoveStartupEntry(payload);
#else
                        throw new PlatformNotSupportedException();
#endif
                        break;
                    }
                }
                item.Status = CleanupEngine.ItemStatus.Moved;
                removed++;
                bytes += leftover.SizeBytes;
            }
            catch (Exception ex)
            {
                item.Status = CleanupEngine.ItemStatus.Skipped;
                failed++;
                failures.Add($"{leftover.Title}: {ex.Message}");
            }
            engine.SaveManifest(manifest);
        }

        return new RemovalResult(manifest.Id, removed, failed, bytes, failures);
    }

#if WINDOWS
    private static void DeleteService(string serviceName)
    {
        var info = new ProcessStartInfo("sc.exe", $"delete \"{serviceName}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(info)
            ?? throw new InvalidOperationException("sc.exe não iniciou.");
        string output = process.StandardOutput.ReadToEnd() +
                        process.StandardError.ReadToEnd();
        process.WaitForExit(30000);
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                "sc.exe recusou remover o serviço: " + output.Trim());
    }

    private static void RemoveStartupEntry(StartupPayload payload)
    {
        if (!Enum.TryParse<StartupEngine.SourceKind>(payload.Source, out var source))
            throw new InvalidOperationException("origem de inicialização inválida");
        var (hive, runPath, approvedPath) = source switch
        {
            StartupEngine.SourceKind.RunUser => (Registry.CurrentUser,
                @"Software\Microsoft\Windows\CurrentVersion\Run",
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"),
            StartupEngine.SourceKind.RunSystem => (Registry.LocalMachine,
                @"Software\Microsoft\Windows\CurrentVersion\Run",
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"),
            StartupEngine.SourceKind.RunSystem32 => (Registry.LocalMachine,
                @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run",
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32"),
            _ => throw new InvalidOperationException(
                "Só entradas do registro são removidas aqui; pasta Inicializar " +
                "é tratada como atalho."),
        };
        using (var run = hive.OpenSubKey(runPath, writable: true))
            run?.DeleteValue(payload.ValueName, throwOnMissingValue: false);
        using (var approved = hive.OpenSubKey(approvedPath, writable: true))
            approved?.DeleteValue(payload.ValueName, throwOnMissingValue: false);
    }

    /// <summary>
    /// Restaura o que a quarentena de arquivos não cobre: reimporta os
    /// .reg de backup (registro/serviço) e recria entradas de
    /// inicialização. Chamado junto do Desfazer no Histórico.
    /// </summary>
    public static (int Restored, List<string> Failures) RestoreExtras(
        CleanupEngine engine, string operationId)
    {
        int restored = 0;
        var failures = new List<string>();
        var manifest = engine.ReadManifest(operationId);
        if (manifest == null) return (0, failures);
        string opDir = engine.OperationPath(operationId);
        bool changed = false;
        foreach (var item in manifest.Items.Where(
                     i => i.Status == CleanupEngine.ItemStatus.Moved &&
                          i.Kind is "Registro" or "Servico" or "Inicializacao"))
        {
            try
            {
                if (item.Kind == "Inicializacao")
                {
                    var payload = JsonSerializer.Deserialize<StartupPayload>(item.Extra)
                        ?? throw new InvalidOperationException("payload inválido");
                    RestoreStartupEntry(payload);
                }
                else
                {
                    string regFile = Path.Combine(opDir, item.Stored);
                    if (!File.Exists(regFile))
                        throw new FileNotFoundException("backup .reg não encontrado");
                    var (ok, message) = ImportRegFile(regFile);
                    if (!ok) throw new InvalidOperationException(message);
                }
                item.Status = CleanupEngine.ItemStatus.Restored;
                restored++;
                changed = true;
            }
            catch (Exception ex)
            {
                failures.Add($"{item.Original}: {ex.Message}");
            }
        }
        if (changed) engine.SaveManifest(manifest);
        return (restored, failures);
    }

    private static void RestoreStartupEntry(StartupPayload payload)
    {
        if (!Enum.TryParse<StartupEngine.SourceKind>(payload.Source, out var source))
            throw new InvalidOperationException("origem de inicialização inválida");
        var (hive, runPath) = source switch
        {
            StartupEngine.SourceKind.RunUser => (Registry.CurrentUser,
                @"Software\Microsoft\Windows\CurrentVersion\Run"),
            StartupEngine.SourceKind.RunSystem => (Registry.LocalMachine,
                @"Software\Microsoft\Windows\CurrentVersion\Run"),
            StartupEngine.SourceKind.RunSystem32 => (Registry.LocalMachine,
                @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run"),
            _ => throw new InvalidOperationException("origem não restaurável"),
        };
        using var run = hive.CreateSubKey(runPath, writable: true)
            ?? throw new InvalidOperationException("não foi possível abrir o registro");
        run.SetValue(payload.ValueName, payload.Command, RegistryValueKind.String);
    }
#endif

    // ---------------- Helpers de registro ----------------

#if WINDOWS
    private static string Str(RegistryKey key, string name)
    {
        try { return key.GetValue(name)?.ToString() ?? ""; }
        catch { return ""; }
    }

    private static int Int(RegistryKey key, string name)
    {
        try { return key.GetValue(name) is int v ? v : 0; }
        catch { return 0; }
    }

    private static long Long(RegistryKey key, string name)
    {
        try
        {
            return key.GetValue(name) switch
            {
                int v => v,
                long v => v,
                _ => 0,
            };
        }
        catch { return 0; }
    }
#endif
}
