using System.Diagnostics;
using System.IO;
#if WINDOWS
using System.Diagnostics.Eventing.Reader;
using Microsoft.Win32;
#endif

namespace BiduCare;

/// <summary>
/// Integração com o Windows Defender (v1.1.0). O Bidu Care NÃO é
/// antivírus e não finge ser: quem verifica é o Defender, pelo
/// executável oficial MpCmdRun.exe. Aqui só lemos o estado (registro
/// e log de eventos, sem COM dinâmico, sem WScript e sem PowerShell),
/// disparamos a varredura rápida oficial e interpretamos o resultado
/// com honestidade — código de saída ambíguo vira "confere no
/// Histórico de proteção", nunca um veredito inventado.
/// </summary>
public static class DefenderEngine
{
    public enum DefenderState
    {
        /// <summary>Serviço rodando e proteção em tempo real ligada.</summary>
        Active,
        /// <summary>Defender presente, mas proteção em tempo real desligada.</summary>
        RealTimeOff,
        /// <summary>Defender desativado (outro antivírus pode ser o principal).</summary>
        Disabled,
        /// <summary>Não deu pra ler o estado com confiança.</summary>
        Unknown,
    }

    public record DefenderStatus(
        DefenderState State,
        string? SignatureVersion,
        DateTime? SignatureUpdated,
        DateTime? LastScan,
        string? MpCmdRunPath)
    {
        public bool CanScan => State is DefenderState.Active or DefenderState.RealTimeOff
                               && MpCmdRunPath != null;

        /// <summary>Resumo curto pro Painel/Resultado da análise.</summary>
        public string Summary => State switch
        {
            DefenderState.Active => "Proteção ativa",
            DefenderState.RealTimeOff => "Proteção em tempo real desativada",
            DefenderState.Disabled =>
                "Defender desativado (outro antivírus pode ser o principal)",
            _ => "Não verificado",
        };

        public bool Attention => State is DefenderState.RealTimeOff or DefenderState.Disabled;
        public bool Verified => State != DefenderState.Unknown;
    }

    // ---------------- Localização do MpCmdRun.exe ----------------

    /// <summary>
    /// Acha o MpCmdRun.exe oficial. A cópia atual fica na pasta de
    /// plataforma versionada em %ProgramData%\Microsoft\Windows
    /// Defender\Platform\&lt;versão&gt;; a cópia de caixa fica em
    /// %ProgramFiles%\Windows Defender. Prefere a plataforma mais
    /// nova; o InstallLocation do registro entra como reserva.
    /// </summary>
    public static string? FindMpCmdRun(string? platformRoot, string? programFiles,
                                       string? installLocation)
    {
        if (!string.IsNullOrWhiteSpace(platformRoot) && Directory.Exists(platformRoot))
        {
            try
            {
                var candidates = Directory.EnumerateDirectories(platformRoot)
                    .Select(dir => (Dir: dir,
                                    Exe: Path.Combine(dir, "MpCmdRun.exe"),
                                    Version: ParseVersionFolder(Path.GetFileName(dir))))
                    .Where(c => File.Exists(c.Exe))
                    .OrderByDescending(c => c.Version)
                    .ToList();
                if (candidates.Count > 0) return candidates[0].Exe;
            }
            catch { /* sem permissão na pasta: tenta as reservas */ }
        }
        foreach (var root in new[] { installLocation,
                     string.IsNullOrWhiteSpace(programFiles)
                         ? null
                         : Path.Combine(programFiles, "Windows Defender") })
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            try
            {
                string exe = Path.Combine(root.Trim().Trim('"'), "MpCmdRun.exe");
                if (File.Exists(exe)) return exe;
            }
            catch { }
        }
        return null;
    }

    /// <summary>Versão de pasta de plataforma ("4.18.24090.11" etc.);
    /// nome que não é versão vira 0.0 e perde pra qualquer versão real.</summary>
    public static Version ParseVersionFolder(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return new Version(0, 0);
        return Version.TryParse(name.Trim(), out var version)
            ? version
            : new Version(0, 0);
    }

    // ---------------- Interpretação do resultado ----------------

    public enum ScanOutcome
    {
        /// <summary>Código 0: nenhuma ameaça ou ameaça já resolvida pelo Defender.</summary>
        Clean,
        /// <summary>Código 2: ameaça não resolvida, ação necessária ou erro de varredura.</summary>
        ActionNeeded,
        /// <summary>Usuário cancelou.</summary>
        Cancelled,
        /// <summary>Não deu pra interpretar com confiança.</summary>
        Unknown,
    }

    public record ScanResult(ScanOutcome Outcome, int? ExitCode, string Output,
                             TimeSpan Duration)
    {
        public string Title => Outcome switch
        {
            ScanOutcome.Clean => "Verificação do Defender concluída",
            ScanOutcome.ActionNeeded => "Defender pede atenção",
            ScanOutcome.Cancelled => "Verificação do Defender cancelada",
            _ => "Verificação do Defender sem resultado claro",
        };

        /// <summary>Texto honesto: o código 0 do MpCmdRun significa
        /// "nenhuma ameaça OU ameaça encontrada e já resolvida" — os
        /// dois casos não são distinguíveis só pelo código, então o
        /// texto não promete o que não sabe.</summary>
        public string Detail => Outcome switch
        {
            ScanOutcome.Clean =>
                "O Defender terminou sem nenhuma ameaça pendente " +
                "(nenhuma encontrada, ou encontrada e já resolvida por ele).",
            ScanOutcome.ActionNeeded =>
                "O Defender encontrou algo que não resolveu sozinho, precisa da tua " +
                "ação, ou a varredura deu erro. Abre a Segurança do Windows > " +
                "Proteção contra vírus e ameaças > Histórico de proteção pra ver.",
            ScanOutcome.Cancelled =>
                "Tu cancelaste a verificação antes do fim; nada foi concluído.",
            _ =>
                "O Defender terminou com um código que não deu pra interpretar " +
                $"({(ExitCode.HasValue ? ExitCode.Value.ToString() : "sem código")}). " +
                "Confere o Histórico de proteção na Segurança do Windows.",
        };
    }

    /// <summary>Interpreta código de saída + saída do MpCmdRun.
    /// Documentado pela Microsoft: 0 = sem malware ou malware
    /// resolvido; 2 = malware não resolvido, ação do usuário
    /// necessária ou erro de varredura. Qualquer outro código é
    /// tratado como desconhecido, sem inventar.</summary>
    public static ScanOutcome InterpretExitCode(int exitCode, string? output,
                                                bool cancelled = false)
    {
        if (cancelled) return ScanOutcome.Cancelled;
        return exitCode switch
        {
            0 => ScanOutcome.Clean,
            2 => ScanOutcome.ActionNeeded,
            _ => ScanOutcome.Unknown,
        };
    }

    /// <summary>Últimas linhas úteis da saída, pra mostrar no detalhe
    /// sem despejar o log inteiro na tela.</summary>
    public static string OutputTail(string? output, int maxLines = 4)
    {
        if (string.IsNullOrWhiteSpace(output)) return "";
        var lines = output
            .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();
        return string.Join(" · ", lines.TakeLast(Math.Max(1, maxLines)));
    }

    // ---------------- Datas vindas do registro ----------------

    /// <summary>Converte valor de registro em data: FILETIME em
    /// bytes/long, ou texto ISO. Valor inválido/zero vira null —
    /// nunca uma data inventada.</summary>
    public static DateTime? ParseRegistryDate(object? value)
    {
        try
        {
            switch (value)
            {
                case byte[] bytes when bytes.Length >= 8:
                    long fileTime = BitConverter.ToInt64(bytes, 0);
                    return fileTime > 0
                        ? DateTime.FromFileTimeUtc(fileTime).ToLocalTime()
                        : null;
                case long number when number > 0:
                    return DateTime.FromFileTimeUtc(number).ToLocalTime();
                case int number when number > 0:
                    return DateTimeOffset.FromUnixTimeSeconds(number).LocalDateTime;
                case string text when DateTime.TryParse(text, out var parsed):
                    return parsed;
                default:
                    return null;
            }
        }
        catch { return null; }
    }

    // ---------------- Estado (somente leitura) ----------------

    public static DefenderStatus Status()
    {
#if WINDOWS
        string? installLocation = ReadRegistryString(
            @"SOFTWARE\Microsoft\Windows Defender", "InstallLocation");
        string? mpCmdRun = FindMpCmdRun(
            Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.CommonApplicationData),
                @"Microsoft\Windows Defender\Platform"),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            installLocation);

        bool disabled = ReadRegistryDword(
                @"SOFTWARE\Microsoft\Windows Defender", "DisableAntiSpyware") == 1
            || ReadRegistryDword(
                @"SOFTWARE\Microsoft\Windows Defender", "DisableAntiVirus") == 1
            || ReadRegistryDword(
                @"SOFTWARE\Policies\Microsoft\Windows Defender",
                "DisableAntiSpyware") == 1;
        bool realTimeOff = ReadRegistryDword(
            @"SOFTWARE\Microsoft\Windows Defender\Real-Time Protection",
            "DisableRealtimeMonitoring") == 1;
        bool running = false;
        try
        {
            var processes = Process.GetProcessesByName("MsMpEng");
            running = processes.Length > 0;
            foreach (var p in processes) p.Dispose();
        }
        catch { }

        var state = disabled || (!running && mpCmdRun == null)
            ? DefenderState.Disabled
            : realTimeOff
                ? DefenderState.RealTimeOff
                : running
                    ? DefenderState.Active
                    : DefenderState.Unknown;
        // Sem serviço rodando e sem sinal de desativação, não afirmamos
        // nem ativo nem desativado: pode ser outro antivírus principal
        // com o Defender em modo passivo.
        if (state == DefenderState.Unknown && !running && mpCmdRun != null)
            state = DefenderState.Disabled;

        string? signatureVersion = ReadRegistryString(
            @"SOFTWARE\Microsoft\Windows Defender\Signature Updates",
            "AVSignatureVersion");
        DateTime? signatureUpdated = null;
        foreach (var name in new[]
                 { "SignatureUpdateLastChecked", "SignatureLastUpdated",
                   "AVSignatureLastUpdated" })
        {
            signatureUpdated = ParseRegistryDate(ReadRegistryValue(
                @"SOFTWARE\Microsoft\Windows Defender\Signature Updates", name));
            if (signatureUpdated != null) break;
        }

        return new DefenderStatus(state, signatureVersion, signatureUpdated,
                                  LastScanFromEventLog(), mpCmdRun);
#else
        return new DefenderStatus(DefenderState.Unknown, null, null, null, null);
#endif
    }

#if WINDOWS
    private static object? ReadRegistryValue(string subKey, string name)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(subKey, writable: false);
            return key?.GetValue(name);
        }
        catch { return null; }
    }

    private static string? ReadRegistryString(string subKey, string name) =>
        ReadRegistryValue(subKey, name) as string;

    private static int? ReadRegistryDword(string subKey, string name) =>
        ReadRegistryValue(subKey, name) is int value ? value : null;

    /// <summary>Última varredura concluída pelo log de eventos do
    /// Defender (evento 1001 = varredura finalizada). Sem permissão
    /// ou sem evento, devolve null e a tela diz "não verificado".</summary>
    private static DateTime? LastScanFromEventLog()
    {
        try
        {
            var query = new EventLogQuery(
                "Microsoft-Windows-Windows Defender/Operational",
                PathType.LogName,
                "*[System[(EventID=1001)]]")
            {
                ReverseDirection = true,
            };
            using var reader = new EventLogReader(query);
            using var record = reader.ReadEvent();
            return record?.TimeCreated;
        }
        catch { return null; }
    }
#endif

    // ---------------- Varredura rápida oficial ----------------

    /// <summary>
    /// Dispara a varredura rápida oficial (MpCmdRun -Scan -ScanType 1)
    /// e espera terminar. Cancelar pede o cancelamento oficial
    /// (MpCmdRun -Scan -Cancel) e, se o processo filho não sair,
    /// encerra a árvore dele. Quem varre é o Defender; aqui só
    /// acompanhamos o processo e o código de saída.
    /// </summary>
    public static async Task<ScanResult> RunQuickScanAsync(
        string mpCmdRunPath, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var startInfo = new ProcessStartInfo
        {
            FileName = mpCmdRunPath,
            Arguments = "-Scan -ScanType 1",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = new Process { StartInfo = startInfo };
        process.Start();
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();

        bool cancelled = false;
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            await RequestCancelAsync(mpCmdRunPath);
            try
            {
                using var timeout = new CancellationTokenSource(
                    TimeSpan.FromSeconds(15));
                await process.WaitForExitAsync(timeout.Token);
            }
            catch
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                try { await process.WaitForExitAsync(); } catch { }
            }
        }

        string output = "";
        try { output = await outputTask; } catch { }
        try
        {
            string error = await errorTask;
            if (!string.IsNullOrWhiteSpace(error))
                output = (output + "\n" + error).Trim();
        }
        catch { }
        stopwatch.Stop();

        int? exitCode = null;
        try { exitCode = process.ExitCode; } catch { }
        var outcome = exitCode.HasValue
            ? InterpretExitCode(exitCode.Value, output, cancelled)
            : cancelled ? ScanOutcome.Cancelled : ScanOutcome.Unknown;
        return new ScanResult(outcome, exitCode, output, stopwatch.Elapsed);
    }

    private static async Task RequestCancelAsync(string mpCmdRunPath)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = mpCmdRunPath,
                Arguments = "-Scan -Cancel",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var cancel = Process.Start(startInfo);
            if (cancel == null) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await cancel.WaitForExitAsync(timeout.Token);
        }
        catch { /* o encerramento do filho é a reserva */ }
    }

    /// <summary>Abre a Segurança do Windows (quem manda lá é o
    /// Defender, não o Bidu Care).</summary>
    public static bool OpenWindowsSecurity()
    {
        foreach (var uri in new[] { "ms-settings:windowsdefender",
                                    "windowsdefender:" })
        {
            try
            {
                Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
                return true;
            }
            catch { }
        }
        return false;
    }
}
