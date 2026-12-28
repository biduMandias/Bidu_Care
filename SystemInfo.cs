using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace BiduCare;

/// <summary>
/// Leituras do sistema, somente leitura. Nenhum método aqui apaga, move ou
/// altera arquivo, registro ou configuração — quem move/apaga é o
/// CleanupEngine, com prévia e quarentena. Toda falha vira texto honesto
/// ("não verificado"), nunca número inventado.
/// </summary>
public static class SystemInfo
{
    private static readonly System.Globalization.CultureInfo PtBr =
        System.Globalization.CultureInfo.GetCultureInfo("pt-BR");

    /// <summary>Tamanho em pt-BR: vírgula decimal sempre ("63,5 MB").</summary>
    public static string Fmt(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double v = bytes;
        string[] units = { "KB", "MB", "GB", "TB" };
        int i = -1;
        do { v /= 1024; i++; } while (v >= 1024 && i < units.Length - 1);
        return v.ToString("0.#", PtBr) + " " + units[i];
    }

    /// <summary>Inteiro em pt-BR: ponto de milhar ("5.993").</summary>
    public static string Num(long value) => value.ToString("N0", PtBr);

    // ---------- Disco ----------
    public record DiskInfo(long Free, long Total, bool Ok);
    public static DiskInfo DiskC()
    {
        try
        {
            var d = new DriveInfo("C");
            return new DiskInfo(d.AvailableFreeSpace, d.TotalSize, true);
        }
        catch { return new DiskInfo(0, 0, false); }
    }

    // ---------- Memória ----------
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile;
        public ulong TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }
    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    public record MemInfo(long Used, long Total, bool Ok);
    public static MemInfo Memory()
    {
        try
        {
            var m = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (!GlobalMemoryStatusEx(ref m)) return new MemInfo(0, 0, false);
            return new MemInfo((long)(m.TotalPhys - m.AvailPhys), (long)m.TotalPhys, true);
        }
        catch { return new MemInfo(0, 0, false); }
    }

    // ---------- Processador ----------
    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    public static async Task<int?> CpuPercentAsync(CancellationToken ct)
    {
        try
        {
            if (!GetSystemTimes(out long idle1, out long kernel1, out long user1)) return null;
            await Task.Delay(600, ct);
            if (!GetSystemTimes(out long idle2, out long kernel2, out long user2)) return null;
            long total = (kernel2 - kernel1) + (user2 - user1);
            long idle = idle2 - idle1;
            if (total <= 0) return null;
            return (int)Math.Clamp(Math.Round(100.0 * (total - idle) / total), 0, 100);
        }
        catch { return null; }
    }

    public static string Uptime()
    {
        var t = TimeSpan.FromMilliseconds(Environment.TickCount64);
        if (t.TotalDays >= 1) return $"{(int)t.TotalDays} dia(s) e {t.Hours} h";
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours} h e {t.Minutes} min";
        return $"{t.Minutes} min";
    }

    /// <summary>Temporários do usuário elegíveis pra limpeza (mais de
    /// 24h). C:\\Windows\\Temp fica fora do marco 2 (exige admin).</summary>
    /// <summary>Estatística real de uma etapa da análise (v1.2.4):
    /// quanto foi examinado, sem animação falsa.</summary>
    public record ScanStats(long Bytes, int Items, int Folders);

    public static long TempSize(CancellationToken ct) => TempStats(ct, full: false).Bytes;

    /// <summary>Rápida: só %TEMP% do usuário. Completa: + C:\Windows\Temp
    /// (só mede; limpar lá exige administrador e fica fora da Limpeza).</summary>
    public static ScanStats TempStats(CancellationToken ct, bool full)
    {
        var engine = CleanupEngine.Default();
        var category = CleanupEngine.DefaultCategories().First(c => c.Id == "temp");
        var scan = engine.Scan(category, ct);
        long bytes = scan.TotalBytes;
        int items = scan.Count + scan.RecentSkipped;
        int folders = category.Roots.Length;
        if (full)
        {
            string winTemp = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
            var winCat = new CleanupEngine.CategoryDef(
                "temp-windows", "Temporários do Windows", false, false,
                new[] { winTemp }, Array.Empty<string>(),
                TimeSpan.FromHours(24), Array.Empty<string>());
            var winScan = engine.Scan(winCat, ct);
            bytes += winScan.TotalBytes;
            items += winScan.Count + winScan.RecentSkipped;
            folders++;
        }
        return new ScanStats(bytes, items, folders);
    }

    public static long BrowserCacheSize(CancellationToken ct) =>
        CacheStats(ct, full: true).Bytes;

    /// <summary>Rápida: só a pasta Cache de cada perfil. Completa: todos
    /// os perfis e também Code Cache, GPUCache e startupCache.</summary>
    public static ScanStats CacheStats(CancellationToken ct, bool full)
    {
        var engine = CleanupEngine.Default();
        long bytes = 0; int items = 0, folders = 0;
        foreach (var category in CleanupEngine.DefaultCategories()
                     .Where(c => c.Id.StartsWith("cache-")))
        {
            var cat = full ? category : category with
            {
                Roots = category.Roots
                    .Where(r => Path.GetFileName(r) == "Cache" ||
                                Path.GetFileName(r) == "cache2")
                    .ToArray()
            };
            var scan = engine.Scan(cat, ct);
            bytes += scan.TotalBytes;
            items += scan.Count;
            folders += cat.Roots.Length;
        }
        return new ScanStats(bytes, items, folders);
    }

    /// <summary>Estatística de categorias específicas (ex.: cache de um
    /// navegador). Rápida limita cache à pasta principal.</summary>
    public static ScanStats CategoryStats(
        CancellationToken ct, bool full, params string[] categoryIds)
    {
        var engine = CleanupEngine.Default();
        long bytes = 0; int items = 0, folders = 0;
        foreach (var category in CleanupEngine.DefaultCategories()
                     .Where(c => categoryIds.Contains(c.Id)))
        {
            var cat = full ? category : category with
            {
                Roots = category.Roots
                    .Where(r => !category.Id.StartsWith("cache-") ||
                                Path.GetFileName(r) == "Cache" ||
                                Path.GetFileName(r) == "cache2")
                    .ToArray()
            };
            var scan = engine.Scan(cat, ct);
            bytes += scan.TotalBytes;
            items += scan.Count;
            folders += cat.Roots.Length + cat.ExactFiles.Length;
        }
        return new ScanStats(bytes, items, folders);
    }

    public static ScanStats PrivacyStats(CancellationToken ct)
    {
        var engine = CleanupEngine.Default();
        long bytes = 0; int items = 0, folders = 0;
        foreach (var category in CleanupEngine.DefaultCategories().Where(c => c.IsPrivacy))
        {
            var scan = engine.Scan(category, ct);
            bytes += scan.TotalBytes;
            items += scan.Count;
            folders += category.Roots.Length + category.ExactFiles.Length;
        }
        return new ScanStats(bytes, items, folders);
    }

    /// <summary>Arquivos de privacidade (cookies/histórico) das categorias
    /// do marco 2: aqui só mede; apagar é decisão explícita na Limpeza.</summary>
    public static long PrivacyFilesSize(CancellationToken ct) =>
        PrivacyStats(ct).Bytes;

    /// <summary>Navegador aberto? Arquivos de cache/privacidade em uso
    /// serão pulados na limpeza.</summary>
    public static bool BrowserOpen(params string[] processNames)
    {
        foreach (var name in processNames)
        {
            try
            {
                var processes = Process.GetProcessesByName(name);
                bool any = processes.Length > 0;
                foreach (var p in processes) p.Dispose();
                if (any) return true;
            }
            catch { }
        }
        return false;
    }

    // ---------- Maiores consumidores de memória (leitura) ----------
    public record ProcessMemory(string Name, long WorkingSet, int Count);
    public record TopMemoryInfo(List<ProcessMemory> Top, bool Ok);

    private static readonly Dictionary<string, string> FriendlyNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["chrome"] = "Google Chrome",
            ["msedge"] = "Microsoft Edge",
            ["firefox"] = "Firefox",
            ["explorer"] = "Windows Explorer",
            ["Code"] = "Visual Studio Code",
            ["Discord"] = "Discord",
            ["Spotify"] = "Spotify",
            ["steam"] = "Steam",
            ["MsMpEng"] = "Windows Defender",
            ["dwm"] = "Gerenciador de Janelas (dwm)",
            ["svchost"] = "Processos do Windows (svchost)",
            ["SearchHost"] = "Busca do Windows",
            ["StartMenuExperienceHost"] = "Menu Iniciar",
            ["TextInputHost"] = "Entrada de texto do Windows",
            ["RuntimeBroker"] = "Runtime Broker",
            ["ctfmon"] = "CTF Loader",
            ["audiodg"] = "Áudio do Windows",
            ["fontdrvhost"] = "Fontes do Windows",
            ["csrss"] = "Subsistema do Windows (csrss)",
            ["System"] = "Sistema",
            ["Registry"] = "Registro do Windows",
            ["Memory Compression"] = "Compressão de memória",
            ["Secure System"] = "Sistema seguro",
        };

    /// <summary>Top processos por memória de trabalho (working set),
    /// agrupados por programa. Somente leitura: nada é encerrado.
    /// Processo que fechar/abrir durante a leitura ou sem permissão
    /// é pulado sem quebrar a tela.</summary>
    public static TopMemoryInfo TopMemoryProcesses(int top = 8)
    {
        try
        {
            var groups = new Dictionary<string, (long Bytes, int Count)>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    string name = process.ProcessName;
                    long bytes = process.WorkingSet64;
                    if (string.IsNullOrWhiteSpace(name) || bytes <= 0) continue;
                    groups.TryGetValue(name, out var current);
                    groups[name] = (current.Bytes + bytes, current.Count + 1);
                }
                catch { /* fechou no meio ou sem permissão: pula */ }
                finally { process.Dispose(); }
            }
            if (groups.Count == 0) return new TopMemoryInfo(new(), false);
            var result = groups
                .Select(g => new ProcessMemory(
                    FriendlyNames.TryGetValue(g.Key, out var friendly) ? friendly : g.Key,
                    g.Value.Bytes, g.Value.Count))
                .OrderByDescending(p => p.WorkingSet)
                .Take(top)
                .ToList();
            return new TopMemoryInfo(result, true);
        }
        catch { return new TopMemoryInfo(new(), false); }
    }

    // ---------- Inicialização (contagem de ativos) ----------
    public record StartupInfo(int Count, bool ExitLagTaskFound, bool Ok);
    public static StartupInfo Startup()
    {
        var result = StartupEngine.ListItems();
        int active = result.Items.Count(i => i.Enabled);
        bool exitLag = result.Items.Any(i =>
            i.Protected && i.Origin.Contains("45 s"));
        return new StartupInfo(active, exitLag, result.Ok);
    }

    // ---------- Defender (leitura; motor em Defender.cs) ----------
    public record DefenderInfo(string Text, bool Attention, bool Verified);
    public static DefenderInfo Defender()
    {
        var status = DefenderEngine.Status();
        return new DefenderInfo(status.Summary, status.Attention, status.Verified);
    }

    // ---------- Windows Update (leitura) ----------
    public record UpdateInfo(string Text, bool Attention, bool Verified);
    public static bool RebootPending()
    {
        try
        {
            using var a = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending", writable: false);
            if (a != null) return true;
            using var b = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired", writable: false);
            return b != null;
        }
        catch { return false; }
    }

    /// <summary>Nesta versão a busca de atualizações pendentes não é feita:
    /// o COM dinâmico do Windows Update Agent foi removido pra reduzir
    /// gatilhos de falso positivo de antivírus. Só o reinício pendente
    /// (leitura de registro, acima) é verificado.</summary>
    public static UpdateInfo PendingUpdates() =>
        new UpdateInfo("Busca de atualizações não verificada nesta versão", false, false);

    // ---------- Atalhos quebrados (leitura) ----------
    // Destino lido do formato .lnk pelo ShortcutLink (LinkInfo, caminho
    // relativo e bloco de variável de ambiente), sem COM e sem script.
    // Atalho cujo destino não dá pra ler não entra na contagem.
    public record ShortcutInfo(int Broken, int Checked, bool Ok);
    public static ShortcutInfo BrokenShortcuts(CancellationToken ct, bool full = false)
    {
        var folders = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
        };
        var links = new List<string>();
        foreach (var folder in folders)
        {
            try
            {
                if (Directory.Exists(folder))
                    links.AddRange(Directory.EnumerateFiles(folder, "*.lnk", SearchOption.AllDirectories));
            }
            catch { }
        }
        if (links.Count == 0) return new ShortcutInfo(0, 0, false);
        int broken = 0, checkedCount = 0;
        foreach (var link in full ? links : links.Take(400))
        {
            ct.ThrowIfCancellationRequested();
            string? target = ShortcutLink.ReadTarget(link);
            if (string.IsNullOrWhiteSpace(target)) continue;
            checkedCount++;
            if (!File.Exists(target) && !Directory.Exists(target)) broken++;
        }
        return new ShortcutInfo(broken, checkedCount, checkedCount > 0);
    }

}
