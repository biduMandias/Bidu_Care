using System.IO;
using System.Text.Json;

namespace BiduCare;

/// <summary>
/// Configurações persistidas em %LOCALAPPDATA%\BiduCare\settings.json.
/// Sem dependência de WPF, pra ser testável fora do Windows. Arquivo
/// ausente ou corrompido nunca trava o app: volta ao padrão (Híbrido).
/// </summary>
public sealed class AppSettings
{
    public const string ThemeHibrido = "hibrido";
    public const string ThemeVibrante = "vibrante";
    public const string ThemeNativo = "nativo";

    public string Theme { get; set; } = ThemeHibrido;

    /// <summary>Verificar atualização no GitHub ao abrir (v1.2.1).
    /// Ligado por padrão; desligável em Configurações. É a única
    /// conexão de rede do app.</summary>
    public bool AutoUpdateCheck { get; set; } = true;

    public static string NormalizeTheme(string? theme) => theme?.Trim().ToLowerInvariant() switch
    {
        ThemeVibrante => ThemeVibrante,
        ThemeNativo => ThemeNativo,
        _ => ThemeHibrido,
    };

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BiduCare", "settings.json");

    public static AppSettings Load(string? path = null)
    {
        try
        {
            path ??= DefaultPath;
            if (!File.Exists(path)) return new AppSettings();
            var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path));
            if (loaded == null) return new AppSettings();
            loaded.Theme = NormalizeTheme(loaded.Theme);
            return loaded;
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void Save(string? path = null)
    {
        path ??= DefaultPath;
        Theme = NormalizeTheme(Theme);
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this,
            new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, path, overwrite: true);
    }
}
