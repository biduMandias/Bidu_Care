using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
#if WINDOWS
using Microsoft.Win32;
#endif

namespace BiduCare;

/// <summary>
/// Tela de Drivers segura (v1.2.0). O Bidu Care NÃO é um Driver
/// Booster: nada de base de drivers de terceiros nem instalação
/// automática de driver genérico. Aqui só lemos o que o Windows já
/// sabe (SetupAPI + registro da classe do dispositivo, sem COM
/// dinâmico, sem WScript e sem PowerShell), sinalizamos driver
/// antigo com honestidade ("antigo", nunca "desatualizado" — sem
/// base externa não dá pra afirmar que existe mais novo) e
/// apontamos pras fontes oficiais: Windows Update e fabricante.
/// Backup é o pnputil oficial exportando os drivers instalados.
/// </summary>
public static class DriversEngine
{
    public enum DriverAge
    {
        /// <summary>Data do driver dentro do esperado.</summary>
        Ok,
        /// <summary>Driver com mais de 3 anos: selo âmbar "antigo".</summary>
        Old,
        /// <summary>Sem data legível: "não verificado".</summary>
        Unknown,
    }

    public record DriverInfo(
        string Name,
        string Category,
        string? Manufacturer,
        string? Provider,
        string? Version,
        DateTime? Date,
        int ProblemCode)
    {
        public bool HasProblem => ProblemCode != 0;

        public DriverAge Age(DateTime now) => ClassifyAge(Date, now);

        /// <summary>Link oficial do fabricante, só quando é certo.</summary>
        public string? VendorUrl => VendorLink(Provider, Manufacturer, Name);

        public string VendorName =>
            VendorInfo(Provider, Manufacturer, Name)?.Name ?? "";

        /// <summary>Rótulo do botão da linha: site oficial do
        /// fabricante, Windows Update pro driver genérico da
        /// Microsoft, ou Gerenciador de Dispositivos quando o
        /// fabricante não é conhecido — nunca busca genérica, que
        /// pode cair em site falso de driver.</summary>
        public string VendorActionLabel => VendorInfo(Provider, Manufacturer, Name) switch
        {
            { Name: "Microsoft" } => "Windows Update",
            { } v => $"Site da {v.Name}",
            _ => "Gerenciador de Dispositivos",
        };

        /// <summary>Destino do botão: URL oficial, ms-settings do
        /// Windows Update ou o Gerenciador de Dispositivos.</summary>
        public string VendorActionTarget =>
            VendorUrl ?? "devmgmt.msc";
    }

    /// <summary>Mais de 3 anos = antigo. Sem data = não verificado.
    /// Data no futuro (relógio/registro estranho) não vira selo.</summary>
    public static DriverAge ClassifyAge(DateTime? driverDate, DateTime now)
    {
        if (driverDate is not { } date) return DriverAge.Unknown;
        if (date > now.AddDays(1)) return DriverAge.Unknown;
        return now - date > TimeSpan.FromDays(365.25 * 3)
            ? DriverAge.Old
            : DriverAge.Ok;
    }

    /// <summary>Classe do dispositivo (SPDRP_CLASS) → categoria em
    /// português. Null = classe fora da tela (não é relevante aqui).</summary>
    public static string? CategoryLabel(string? deviceClass) =>
        deviceClass?.Trim().ToLowerInvariant() switch
        {
            "display" => "Vídeo",
            "net" => "Rede",
            "media" => "Áudio",
            "bluetooth" => "Bluetooth",
            "usb" => "USB",
            "hdc" or "scsiadapter" or "diskdrive" or "cdrom" => "Armazenamento",
            "system" => "Chipset e sistema",
            "processor" => "Processador",
            "monitor" => "Monitor",
            "camera" or "image" => "Câmera e imagem",
            "printer" => "Impressora",
            "keyboard" or "mouse" or "hidclass" => "Teclado, mouse e HID",
            _ => null,
        };

    /// <summary>Ordem de exibição das categorias na tela.</summary>
    public static int CategoryOrder(string category) => category switch
    {
        "Vídeo" => 0,
        "Rede" => 1,
        "Áudio" => 2,
        "Chipset e sistema" => 3,
        "Armazenamento" => 4,
        "Processador" => 5,
        "Bluetooth" => 6,
        "USB" => 7,
        "Monitor" => 8,
        "Câmera e imagem" => 9,
        "Impressora" => 10,
        _ => 11,
    };

    /// <summary>Fabricante conhecido → página oficial de
    /// suporte/drivers. Só domínio do próprio fabricante; nada de
    /// agregador de driver. Microsoft aponta pro Windows Update
    /// (fonte oficial do driver genérico), não pra site.</summary>
    private static readonly (string[] Tokens, string Name, string Url)[]
        VendorMap =
    {
        (new[] { "nvidia" }, "NVIDIA",
            "https://www.nvidia.com/pt-br/drivers/"),
        (new[] { "advanced micro devices", "amd", "radeon" }, "AMD",
            "https://www.amd.com/pt/support/download/drivers.html"),
        (new[] { "intel" }, "Intel",
            "https://www.intel.com.br/content/www/br/pt/download-center/home.html"),
        (new[] { "razer" }, "Razer",
            "https://www.razer.com/support"),
        (new[] { "logitech", "logi" }, "Logitech",
            "https://support.logi.com/hc/pt-br"),
        (new[] { "realtek" }, "Realtek",
            "https://www.realtek.com/en/downloads"),
        (new[] { "corsair" }, "Corsair",
            "https://www.corsair.com/us/en/s/downloads"),
        (new[] { "steelseries" }, "SteelSeries",
            "https://support.steelseries.com/"),
        (new[] { "hyperx" }, "HyperX",
            "https://hyperx.com/pages/support"),
        (new[] { "asustek", "asus" }, "ASUS",
            "https://www.asus.com/support/"),
        (new[] { "gigabyte" }, "GIGABYTE",
            "https://www.gigabyte.com/Support"),
        (new[] { "micro-star", "msi" }, "MSI",
            "https://www.msi.com/support/download"),
        (new[] { "asrock" }, "ASRock",
            "https://www.asrock.com/support/index.asp"),
        (new[] { "samsung" }, "Samsung",
            "https://www.samsung.com/br/support/"),
        (new[] { "lg electronics", "lg" }, "LG",
            "https://www.lg.com/br/suporte/"),
        (new[] { "dell" }, "Dell",
            "https://www.dell.com/support/home/pt-br"),
        (new[] { "hewlett", "hp inc", "hp" }, "HP",
            "https://support.hp.com/br-pt"),
        (new[] { "lenovo" }, "Lenovo",
            "https://support.lenovo.com/br/pt"),
        (new[] { "creative" }, "Creative",
            "https://support.creative.com/"),
        (new[] { "tp-link", "tplink" }, "TP-Link",
            "https://www.tp-link.com/br/support/download/"),
        (new[] { "broadcom" }, "Broadcom",
            "https://www.broadcom.com/support/download-search"),
        (new[] { "qualcomm", "atheros" }, "Qualcomm",
            "https://www.qualcomm.com/support"),
        (new[] { "mediatek" }, "MediaTek",
            "https://www.mediatek.com/support"),
        (new[] { "western digital", "wdc" }, "Western Digital",
            "https://support-en.wd.com/app/products/downloads"),
        (new[] { "seagate" }, "Seagate",
            "https://www.seagate.com/br/pt/support/downloads/"),
        (new[] { "kingston" }, "Kingston",
            "https://www.kingston.com/br/support"),
        (new[] { "crucial", "micron" }, "Crucial",
            "https://www.crucial.com/support"),
        (new[] { "elgato" }, "Elgato",
            "https://help.elgato.com/hc/pt-br"),
        (new[] { "wacom" }, "Wacom",
            "https://support.wacom.com/hc/pt-br"),
        (new[] { "sony" }, "Sony",
            "https://www.sony.com.br/electronics/support"),
        (new[] { "microsoft" }, "Microsoft",
            "ms-settings:windowsupdate-optionalupdates"),
    };

    /// <summary>Fabricante conhecido e certo pelo
    /// fornecedor/fabricante do driver. Token curto (hp, lg, msi)
    /// só casa como palavra inteira, pra não confundir com outro
    /// nome. Desconhecido = null, sem chute de URL.</summary>
    public static (string Name, string Url)? VendorInfo(
        string? provider, string? manufacturer, string? deviceName)
    {
        string hay = " " + string.Join(" ", provider, manufacturer,
            deviceName).ToLowerInvariant() + " ";
        foreach (var (tokens, name, url) in VendorMap)
            foreach (string token in tokens)
            {
                bool hit = token.Length <= 3
                    ? hay.Contains(" " + token + " ") ||
                      hay.Contains(" " + token + ",") ||
                      hay.Contains(" " + token + ".")
                    : hay.Contains(token);
                if (hit) return (name, url);
            }
        return null;
    }

    /// <summary>Link oficial do fabricante, ou null se
    /// desconhecido.</summary>
    public static string? VendorLink(string? provider, string? manufacturer,
                                     string? deviceName) =>
        VendorInfo(provider, manufacturer, deviceName)?.Url;

    /// <summary>Data do driver como o registro guarda ("M-d-yyyy",
    /// às vezes "MM/dd/yyyy"). Inválida vira null, nunca inventada.</summary>
    public static DateTime? ParseDriverDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string[] formats = { "M-d-yyyy", "MM-dd-yyyy", "M/d/yyyy",
                             "MM/dd/yyyy", "yyyy-MM-dd" };
        return DateTime.TryParseExact(raw.Trim(), formats,
                   CultureInfo.InvariantCulture, DateTimeStyles.None,
                   out var date)
            ? date
            : null;
    }

    /// <summary>Ordena pra tela: problema primeiro, depois antigo,
    /// depois categoria e nome. Não esconde nada.</summary>
    public static List<DriverInfo> SortForDisplay(
        IEnumerable<DriverInfo> drivers, DateTime now) =>
        drivers
            .OrderByDescending(d => d.HasProblem)
            .ThenByDescending(d => d.Age(now) == DriverAge.Old)
            .ThenBy(d => CategoryOrder(d.Category))
            .ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    // ---------------- Leitura (SetupAPI) ----------------

#if WINDOWS
    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint DIGCF_ALLCLASSES = 0x00000004;
    private const uint SPDRP_DEVICEDESC = 0x00000000;
    private const uint SPDRP_CLASS = 0x00000007;
    private const uint SPDRP_DRIVER = 0x00000009;
    private const uint SPDRP_MFG = 0x0000000B;
    private const uint SPDRP_FRIENDLYNAME = 0x0000000C;
    private static readonly IntPtr InvalidHandle = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(
        IntPtr classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInfo(
        IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceRegistryProperty(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData,
        uint property, out uint propertyRegDataType,
        byte[]? propertyBuffer, uint propertyBufferSize,
        out uint requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_DevNode_Status(
        out uint status, out uint problemNumber, uint devInst, uint flags);

    private static string? DeviceProperty(IntPtr set, ref SP_DEVINFO_DATA data,
                                          uint property)
    {
        SetupDiGetDeviceRegistryProperty(set, ref data, property, out _,
            null, 0, out uint required);
        if (required == 0 || required > 64 * 1024) return null;
        var buffer = new byte[required];
        if (!SetupDiGetDeviceRegistryProperty(set, ref data, property,
                out _, buffer, required, out _))
            return null;
        string value = Encoding.Unicode.GetString(buffer).TrimEnd('\0').Trim();
        return value.Length == 0 ? null : value;
    }

    /// <summary>Versão/data/fornecedor do driver na chave da classe
    /// (HKLM\SYSTEM\CurrentControlSet\Control\Class\{guid}\NNNN).</summary>
    private static (string? Version, DateTime? Date, string? Provider)
        ClassDriverInfo(string? driverKey)
    {
        if (string.IsNullOrWhiteSpace(driverKey)) return (null, null, null);
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\" + driverKey,
                writable: false);
            if (key == null) return (null, null, null);
            return (key.GetValue("DriverVersion") as string,
                    ParseDriverDate(key.GetValue("DriverDate") as string),
                    key.GetValue("ProviderName") as string);
        }
        catch { return (null, null, null); }
    }
#endif

    /// <summary>Lista os dispositivos relevantes presentes, só
    /// leitura. Falha geral vira lista vazia + Verified=false.</summary>
    public static (List<DriverInfo> Drivers, bool Verified) ListDrivers()
    {
#if WINDOWS
        var result = new List<DriverInfo>();
        IntPtr set = SetupDiGetClassDevs(IntPtr.Zero, null, IntPtr.Zero,
                                         DIGCF_PRESENT | DIGCF_ALLCLASSES);
        if (set == InvalidHandle || set == IntPtr.Zero)
            return (result, false);
        try
        {
            for (uint i = 0; ; i++)
            {
                var data = new SP_DEVINFO_DATA
                {
                    cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>(),
                };
                if (!SetupDiEnumDeviceInfo(set, i, ref data)) break;

                string? category = CategoryLabel(
                    DeviceProperty(set, ref data, SPDRP_CLASS));
                if (category == null) continue;

                string? name = DeviceProperty(set, ref data, SPDRP_FRIENDLYNAME)
                            ?? DeviceProperty(set, ref data, SPDRP_DEVICEDESC);
                if (string.IsNullOrWhiteSpace(name)) continue;

                var (version, date, provider) = ClassDriverInfo(
                    DeviceProperty(set, ref data, SPDRP_DRIVER));
                int problem = 0;
                if (CM_Get_DevNode_Status(out _, out uint problemNumber,
                        data.DevInst, 0) == 0)
                    problem = (int)problemNumber;

                result.Add(new DriverInfo(
                    name, category,
                    DeviceProperty(set, ref data, SPDRP_MFG),
                    provider, version, date, problem));
            }
        }
        catch
        {
            return (result, result.Count > 0);
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
        // Mesmo dispositivo pode aparecer duplicado; mantém um só.
        var deduped = result
            .GroupBy(d => (d.Category, d.Name, d.Version))
            .Select(g => g.First())
            .ToList();
        return (SortForDisplay(deduped, DateTime.Now), true);
#else
        return (new List<DriverInfo>(), false);
#endif
    }

    // ---------------- Backup (pnputil oficial) ----------------

    public record BackupResult(bool Ok, int Packages, string Message);

    /// <summary>Exporta os drivers instalados com o pnputil oficial
    /// do Windows pra pasta escolhida. Exige administrador; o
    /// resultado vem do código de saída e dos .inf exportados,
    /// nunca de promessa.</summary>
    public static async Task<BackupResult> BackupDriversAsync(
        string folder, CancellationToken ct)
    {
#if WINDOWS
        try
        {
            Directory.CreateDirectory(folder);
            string pnputil = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "pnputil.exe");
            var info = new ProcessStartInfo(pnputil,
                $"/export-driver * \"{folder}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var process = Process.Start(info)
                ?? throw new InvalidOperationException(
                    "O pnputil não iniciou.");
            string output = await process.StandardOutput.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            int packages = Directory
                .EnumerateFiles(folder, "*.inf",
                                SearchOption.AllDirectories)
                .Count();
            if (process.ExitCode == 0 && packages > 0)
                return new BackupResult(true, packages,
                    $"Backup concluído: {packages} pacotes de driver " +
                    $"exportados pra {folder}.");
            string detail = output.Trim().Split('\n').LastOrDefault()?.Trim()
                            ?? "";
            return new BackupResult(false, packages,
                "O pnputil não concluiu o backup" +
                (detail.Length > 0 ? $": {detail}" : ".") +
                " Backup de drivers pede administrador.");
        }
        catch (OperationCanceledException)
        {
            return new BackupResult(false, 0, "Backup cancelado.");
        }
        catch (Exception ex)
        {
            return new BackupResult(false, 0,
                "Não consegui fazer o backup dos drivers: " + ex.Message);
        }
#else
        await Task.CompletedTask;
        return new BackupResult(false, 0,
            "Backup de drivers só existe no Windows.");
#endif
    }
}
