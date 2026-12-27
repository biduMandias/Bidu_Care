using System.Diagnostics;
using System.IO;
using System.Xml.Linq;
#if WINDOWS
using System.Security.Principal;
using Microsoft.Win32;
#endif

namespace BiduCare;

/// <summary>
/// Marco 3 — Inicialização. Lista o que abre com o Windows (Run do
/// registro, pasta Inicializar e tarefas de logon do usuário) e liga/
/// desliga pelo mecanismo oficial StartupApproved, sem apagar a entrada
/// original: desativar não desinstala e é reversível. A tarefa
/// personalizada do ExitLag e itens do sistema são protegidos e nunca
/// são alterados. Sem COM dinâmico e sem script: tarefas são lidas do
/// XML em C:\Windows\System32\Tasks.
/// </summary>
public static class StartupEngine
{
    public enum SourceKind { RunUser, RunSystem, RunSystem32, FolderUser, FolderCommon, Task }

    public sealed class Item
    {
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        public string Detail { get; init; } = "";          // comando/caminho
        public string? ExecutablePath { get; init; }
        public string Origin { get; init; } = "";
        public string Impact { get; init; } = "—";          // Alto | Médio | Baixo | —
        public bool Enabled { get; init; } = true;
        public bool Protected { get; init; }
        public string? ProtectionLabel { get; init; }
        public bool RequiresAdmin { get; init; }
        public SourceKind Source { get; init; }
        public string ValueName { get; init; } = "";        // nome no Run/StartupApproved ou arquivo
        public bool IsTask => Source == SourceKind.Task;
        public bool CanToggle(bool elevated) =>
            !Protected && (!RequiresAdmin || elevated);
    }

    public record ListResult(List<Item> Items, bool Ok);

    // ---------------- Lógica pura (testável) ----------------

    /// <summary>Extrai o executável de um comando do Run: caminho entre
    /// aspas, caminho sem aspas com espaços (corta no .exe), variáveis de
    /// ambiente expandidas. Retorna null quando não dá pra identificar.</summary>
    public static string? ParseCommandExecutable(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        string cmd = command.Trim();
        string path;
        if (cmd.StartsWith('"'))
        {
            int end = cmd.IndexOf('"', 1);
            if (end <= 1) return null;
            path = cmd[1..end];
        }
        else
        {
            int exe = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exe >= 0) path = cmd[..(exe + 4)];
            else
            {
                int space = cmd.IndexOf(' ');
                path = space > 0 ? cmd[..space] : cmd;
            }
        }
        path = Environment.ExpandEnvironmentVariables(path.Trim());
        return path.Length == 0 ? null : path;
    }

    /// <summary>StartupApproved: primeiro byte 0x02 = ligado, 0x03 =
    /// desligado (resto é o carimbo de quando desligou). Sem valor =
    /// ligado, que é o padrão do Windows.</summary>
    public static bool IsEnabledFromApproved(byte[]? approved) =>
        approved is not { Length: > 0 } || approved[0] != 0x03;

    public static byte[] ApprovedBytes(bool enabled, DateTime? when = null)
    {
        var bytes = new byte[12];
        bytes[0] = enabled ? (byte)0x02 : (byte)0x03;
        if (!enabled)
        {
            long fileTime = (when ?? DateTime.Now).ToFileTime();
            BitConverter.GetBytes(fileTime).CopyTo(bytes, 4);
        }
        return bytes;
    }

    private static readonly string[] HighImpact =
    {
        "spotify", "discord", "teams", "slack", "chrome", "msedge", "firefox",
        "epicgameslauncher", "battle.net", "adobe", "itunes", "zoom", "skype",
        "telegram", "whatsapp", "origin", "eadesktop", "riotclient",
    };

    private static readonly string[] MediumImpact =
    {
        "steam", "onedrive", "dropbox", "googledrive", "google drive",
        "icloud", "box", "mega", "notion", "obsidian", "todoist",
    };

    private static readonly string[] LowImpact =
    {
        "securityhealth", "segurança do windows", "windows security",
        "msmpeng", "exitlag", "ctfmon", "audiodg",
    };

    /// <summary>Estimativa honesta de impacto: conhecidos primeiro,
    /// tamanho do executável como reserva, "—" quando não dá pra saber.
    /// Nunca um número inventado.</summary>
    public static string ClassifyImpact(string name, string? executablePath, long? exeBytes)
    {
        string hay = (name + " " + (executablePath ?? "")).ToLowerInvariant();
        if (LowImpact.Any(hay.Contains)) return "Baixo";
        if (HighImpact.Any(hay.Contains)) return "Alto";
        if (MediumImpact.Any(hay.Contains)) return "Médio";
        if (exeBytes is > 100L * 1024 * 1024) return "Alto";
        if (exeBytes is > 20L * 1024 * 1024) return "Médio";
        if (exeBytes is > 0) return "Baixo";
        return "—";
    }

    /// <summary>Protegidos: a tarefa do ExitLag (nunca "corrigir" o
    /// atraso de 45 s) e itens de segurança do próprio Windows.</summary>
    public static (bool Protected, string? Label) ClassifyProtection(
        string name, string? executablePath, string detail)
    {
        string hay = (name + " " + (executablePath ?? "") + " " + detail).ToLowerInvariant();
        if (hay.Contains("exitlag"))
            return (true, "Protegido");
        if (hay.Contains("securityhealth") || hay.Contains("windows security") ||
            hay.Contains("segurança do windows") || hay.Contains("msmpeng") ||
            hay.Contains("windows defender"))
            return (true, "Do sistema");
        return (false, null);
    }

    private static readonly Dictionary<string, string> FriendlyNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["spotify"] = "Spotify",
            ["discord"] = "Discord",
            ["steam"] = "Steam",
            ["onedrive"] = "Microsoft OneDrive",
            ["securityhealth"] = "Segurança do Windows",
            ["msedge"] = "Microsoft Edge",
            ["chrome"] = "Google Chrome",
            ["firefox"] = "Firefox",
            ["teams"] = "Microsoft Teams",
            ["slack"] = "Slack",
            ["epicgameslauncher"] = "Epic Games Launcher",
            ["battle.net"] = "Battle.net",
            ["googledrivefs"] = "Google Drive",
            ["dropbox"] = "Dropbox",
            ["ctfmon"] = "CTF Loader",
            ["exitlag"] = "ExitLag",
        };

    public static string FriendlyName(string valueName, string? executablePath)
    {
        string exe = executablePath != null
            ? Path.GetFileNameWithoutExtension(
                executablePath.Replace('\\', Path.DirectorySeparatorChar))
            : "";
        if (exe.Length > 0 && FriendlyNames.TryGetValue(exe, out var byExe)) return byExe;
        if (FriendlyNames.TryGetValue(valueName.Trim(), out var byValue)) return byValue;
        string name = valueName.Trim();
        if (name.Length == 0) name = exe;
        return name.Length == 0 ? "Programa" : name;
    }

    public record TaskInfo(string Name, string Command, string Arguments,
                           string? Delay, bool Enabled, string? UserId);

    /// <summary>Lê uma tarefa agendada do XML. Só interessa tarefa com
    /// gatilho de logon; o resto retorna null.</summary>
    public static TaskInfo? ParseTaskXml(string taskName, string xml)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            XNamespace ns = doc.Root?.Name.Namespace ?? "";
            var triggers = doc.Descendants(ns + "LogonTrigger").ToList();
            if (triggers.Count == 0) return null;
            string? delay = triggers
                .Select(t => t.Element(ns + "Delay")?.Value)
                .FirstOrDefault(d => !string.IsNullOrWhiteSpace(d));
            bool enabled = !string.Equals(
                doc.Descendants(ns + "Settings").FirstOrDefault()
                   ?.Element(ns + "Enabled")?.Value,
                "false", StringComparison.OrdinalIgnoreCase);
            string? userId = doc.Descendants(ns + "Principal").FirstOrDefault()
                ?.Element(ns + "UserId")?.Value;
            var exec = doc.Descendants(ns + "Exec").FirstOrDefault();
            string command = exec?.Element(ns + "Command")?.Value?.Trim() ?? "";
            string arguments = exec?.Element(ns + "Arguments")?.Value?.Trim() ?? "";
            if (command.Length == 0) return null;
            return new TaskInfo(taskName, command, arguments, delay, enabled, userId);
        }
        catch { return null; }
    }

    /// <summary>PT45S / PT1M30S → segundos. Null quando não parseia.</summary>
    public static int? DelaySeconds(string? delay)
    {
        if (string.IsNullOrWhiteSpace(delay)) return null;
        try
        {
            var span = System.Xml.XmlConvert.ToTimeSpan(delay.Trim());
            return (int)Math.Round(span.TotalSeconds);
        }
        catch { return null; }
    }

    // ---------------- Leitura do Windows ----------------

    public static bool IsElevated()
    {
#if WINDOWS
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity)
                .IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
#else
        return false;
#endif
    }

    public static ListResult ListItems()
    {
        var items = new List<Item>();
        bool ok = false;
#if WINDOWS
        ok |= ReadRun(items, Registry.CurrentUser,
            @"Software\Microsoft\Windows\CurrentVersion\Run",
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run",
            SourceKind.RunUser, "Registro do usuário", requiresAdmin: false);
        ok |= ReadRun(items, Registry.LocalMachine,
            @"Software\Microsoft\Windows\CurrentVersion\Run",
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run",
            SourceKind.RunSystem, "Registro do sistema", requiresAdmin: true);
        ok |= ReadRun(items, Registry.LocalMachine,
            @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run",
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32",
            SourceKind.RunSystem32, "Registro do sistema (32 bits)", requiresAdmin: true);
        ReadFolder(items, Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            Registry.CurrentUser, SourceKind.FolderUser,
            "Pasta Inicializar", requiresAdmin: false);
        ReadFolder(items, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
            Registry.LocalMachine, SourceKind.FolderCommon,
            "Pasta Inicializar (todos os usuários)", requiresAdmin: true);
        ReadUserTasks(items);
#endif
        var ordered = items
            .OrderByDescending(i => i.Enabled)
            .ThenBy(i => ImpactRank(i.Impact))
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new ListResult(ordered, ok || ordered.Count > 0);
    }

    private static int ImpactRank(string impact) => impact switch
    {
        "Alto" => 0, "Médio" => 1, "Baixo" => 2, _ => 3
    };

    private static long? ExeBytes(string? path)
    {
        try
        {
            if (path != null && File.Exists(path)) return new FileInfo(path).Length;
        }
        catch { }
        return null;
    }

#if WINDOWS
    private static bool ReadRun(List<Item> items, RegistryKey hive, string runPath,
                                string approvedPath, SourceKind source,
                                string origin, bool requiresAdmin)
    {
        try
        {
            using var run = hive.OpenSubKey(runPath, writable: false);
            if (run == null) return false;
            using var approved = hive.OpenSubKey(approvedPath, writable: false);
            foreach (string valueName in run.GetValueNames())
            {
                string command = run.GetValue(valueName)?.ToString() ?? "";
                if (string.IsNullOrWhiteSpace(command)) continue;
                string? exe = ParseCommandExecutable(command);
                string name = FriendlyName(valueName, exe);
                var (isProtected, label) = ClassifyProtection(name, exe, command);
                items.Add(new Item
                {
                    Id = $"{source}:{valueName}",
                    Name = name,
                    Detail = command,
                    ExecutablePath = exe,
                    Origin = origin,
                    Impact = ClassifyImpact(name, exe, ExeBytes(exe)),
                    Enabled = IsEnabledFromApproved(approved?.GetValue(valueName) as byte[]),
                    Protected = isProtected,
                    ProtectionLabel = label,
                    RequiresAdmin = requiresAdmin,
                    Source = source,
                    ValueName = valueName,
                });
            }
            return true;
        }
        catch { return false; }
    }

    private static void ReadFolder(List<Item> items, string folder, RegistryKey hive,
                                   SourceKind source, string origin, bool requiresAdmin)
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            using var approved = hive.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder",
                writable: false);
            foreach (string file in Directory.EnumerateFiles(folder))
            {
                string fileName = Path.GetFileName(file);
                if (fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                    continue;
                string? target = fileName.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                    ? ShortcutLink.ReadTarget(file)
                    : file;
                string valueName = Path.GetFileNameWithoutExtension(fileName);
                string name = FriendlyName(valueName, target);
                var (isProtected, label) = ClassifyProtection(name, target, file);
                items.Add(new Item
                {
                    Id = $"{source}:{fileName}",
                    Name = name,
                    Detail = target ?? file,
                    ExecutablePath = target,
                    Origin = origin,
                    Impact = ClassifyImpact(name, target, ExeBytes(target)),
                    Enabled = IsEnabledFromApproved(approved?.GetValue(fileName) as byte[]),
                    Protected = isProtected,
                    ProtectionLabel = label,
                    RequiresAdmin = requiresAdmin,
                    Source = source,
                    ValueName = fileName,
                });
            }
        }
        catch { }
    }

    /// <summary>Tarefas de logon do usuário: só a raiz de
    /// C:\Windows\System32\Tasks (tarefas personalizadas), fora as do
    /// próprio Windows em subpastas Microsoft. Leitura do XML, sem COM.</summary>
    private static void ReadUserTasks(List<Item> items)
    {
        try
        {
            string root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "System32", "Tasks");
            if (!Directory.Exists(root)) return;
            string currentUser = Environment.UserName;
            foreach (string file in Directory.EnumerateFiles(root))
            {
                string taskName = Path.GetFileName(file);
                TaskInfo? task;
                try { task = ParseTaskXml(taskName, File.ReadAllText(file)); }
                catch { continue; }
                if (task == null) continue;
                // Tarefa de outro usuário não entra na lista dele.
                if (!string.IsNullOrWhiteSpace(task.UserId) &&
                    !task.UserId.Contains(currentUser, StringComparison.OrdinalIgnoreCase) &&
                    !task.UserId.Contains("S-1-5-21", StringComparison.OrdinalIgnoreCase))
                    continue;
                string command = task.Arguments.Length > 0
                    ? $"{task.Command} {task.Arguments}" : task.Command;
                string? exe = ParseCommandExecutable(task.Command);
                string name = FriendlyName(taskName, exe);
                var (isProtected, label) = ClassifyProtection(name, exe, command);
                int? delay = DelaySeconds(task.Delay);
                string origin = isProtected && label == "Protegido"
                    ? "Tarefa personalizada · abre 45 s após o login"
                    : delay is > 0
                        ? $"Tarefa personalizada · abre {delay} s após o login"
                        : "Tarefa personalizada";
                items.Add(new Item
                {
                    Id = $"{SourceKind.Task}:{taskName}",
                    Name = name,
                    Detail = command,
                    ExecutablePath = exe,
                    Origin = origin,
                    Impact = ClassifyImpact(name, exe, ExeBytes(exe)),
                    Enabled = task.Enabled,
                    Protected = isProtected,
                    ProtectionLabel = label,
                    RequiresAdmin = false,
                    Source = SourceKind.Task,
                    ValueName = taskName,
                });
            }
        }
        catch { }
    }
#endif

    // ---------------- Ligar/desligar ----------------

    /// <summary>Liga/desliga o item pelo caminho oficial: Run/pasta via
    /// StartupApproved (como o Gerenciador de Tarefas), tarefa agendada
    /// via schtasks /change. Não apaga a entrada original: desativar
    /// não desinstala e é reversível. Lança em falha pra tela avisar e
    /// reverter o interruptor. Protegidos nunca são alterados.</summary>
    public static void SetEnabled(Item item, bool enabled)
    {
        if (item.Protected)
            throw new InvalidOperationException("Item protegido não é alterado.");
        SetEnabledRaw(item.Source, item.ValueName, enabled);
    }

    // ---------------- Tarefa agendada (schtasks oficial) ----------------

    /// <summary>Argumentos do schtasks pra ligar/desligar a tarefa.
    /// Nome com aspas/quebra de linha é recusado.</summary>
    public static string[] SchtasksArguments(string taskName, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(taskName) ||
            taskName.Contains('"') || taskName.Contains('\n') ||
            taskName.Contains('\r'))
            throw new InvalidOperationException("Nome de tarefa inválido.");
        return new[] { "/change", "/tn", taskName.Trim(),
                       enabled ? "/enable" : "/disable" };
    }

    /// <summary>Traduz o resultado do schtasks: null = sucesso; senão a
    /// mensagem honesta em português pra mostrar na tela.</summary>
    public static string? SchtasksError(int exitCode, string? output,
                                        bool elevated)
    {
        if (exitCode == 0) return null;
        string detail = (output ?? "").Trim();
        string hint = elevated
            ? ""
            : " Se a tarefa for do sistema, abre o Bidu Care como " +
              "administrador e tenta de novo.";
        return "O Windows recusou alterar a tarefa (schtasks código " +
               $"{exitCode}).{hint}" +
               (detail.Length > 0 ? $" Detalhe: {detail}" : "");
    }

    public static void SetTaskEnabled(string taskName, bool enabled)
    {
#if WINDOWS
        string schtasks = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32", "schtasks.exe");
        var info = new ProcessStartInfo(schtasks)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string arg in SchtasksArguments(taskName, enabled))
            info.ArgumentList.Add(arg);
        using var proc = Process.Start(info)
            ?? throw new InvalidOperationException(
                "Não consegui executar o schtasks do Windows.");
        string output = proc.StandardOutput.ReadToEnd() +
                        proc.StandardError.ReadToEnd();
        if (!proc.WaitForExit(30000))
        {
            try { proc.Kill(); } catch { }
            throw new InvalidOperationException(
                "O schtasks demorou demais e foi interrompido. " +
                "Nada foi alterado.");
        }
        string? error = SchtasksError(proc.ExitCode, output, IsElevated());
        if (error != null) throw new InvalidOperationException(error);
#else
        throw new PlatformNotSupportedException();
#endif
    }

    public static void SetEnabledRaw(SourceKind source, string valueName, bool enabled)
    {
        if (source == SourceKind.Task)
        {
            SetTaskEnabled(valueName, enabled);
            return;
        }
#if WINDOWS
        var (hive, approvedPath) = source switch
        {
            SourceKind.RunUser => (Registry.CurrentUser,
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"),
            SourceKind.RunSystem => (Registry.LocalMachine,
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"),
            SourceKind.RunSystem32 => (Registry.LocalMachine,
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32"),
            SourceKind.FolderUser => (Registry.CurrentUser,
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder"),
            SourceKind.FolderCommon => (Registry.LocalMachine,
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder"),
            _ => throw new InvalidOperationException("Origem não alterável.")
        };
        using var key = hive.CreateSubKey(approvedPath, writable: true)
            ?? throw new InvalidOperationException("Não foi possível abrir o registro.");
        key.SetValue(valueName, ApprovedBytes(enabled), RegistryValueKind.Binary);
#else
        throw new PlatformNotSupportedException();
#endif
    }
}
