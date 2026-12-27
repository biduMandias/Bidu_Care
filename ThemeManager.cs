using System.Windows;
using System.Windows.Media;

namespace BiduCare;

/// <summary>
/// Temas Híbrido / Vibrante / Nativo. Todos os brushes vivem em
/// App.xaml como recursos e são consumidos via DynamicResource;
/// trocar de tema SUBSTITUI cada brush no dicionário por um novo,
/// então a interface inteira (inclusive estilos e templates)
/// acompanha sem reiniciar e sem duplicar telas. Nunca mutar o
/// brush existente: brushes vindos do XAML compilado chegam
/// congelados (read-only) e setar .Color lança
/// InvalidOperationException — foi o crash da v1.0.0
/// ("Cannot set a property on object '#FF0E1622'..."). Cores de
/// estado (verde/âmbar/vermelho) são as mesmas nos três temas.
/// </summary>
public static class ThemeManager
{
    private static readonly Dictionary<string, Dictionary<string, string>> Palettes = new()
    {
        [AppSettings.ThemeHibrido] = new()
        {
            ["Bg"] = "#0E1622", ["SidebarBg"] = "#0B121E", ["Surface"] = "#16222F",
            ["Surface2"] = "#1B2A3B", ["Border"] = "#22344A", ["Text"] = "#EDF3F8",
            ["Muted"] = "#93A7BC", ["Accent"] = "#19C3E6", ["AccentDark"] = "#0B2A38",
            ["Selected"] = "#1D3049", ["AccentDim"] = "#0E5A70",
            ["AccentHover"] = "#3BD2F2", ["AccentPressed"] = "#0FA8C9",
            ["OnAccent"] = "#06222E", ["BorderStrong"] = "#3D5A78",
            ["SurfaceHover"] = "#24364D", ["NavHover"] = "#142233",
            ["Track"] = "#2A3D52", ["Thumb"] = "#2E4359", ["Knob"] = "#C7D5E3",
            ["DangerText"] = "#FF8A8E", ["DangerBorder"] = "#7A2E33",
            ["DangerBg"] = "#3A1D22", ["BannerBg"] = "#2E2410",
            ["BannerBorder"] = "#5A4315", ["BannerText"] = "#F2C879",
            ["OkBg"] = "#123524", ["OkBorder"] = "#1E5A3A", ["OkText"] = "#9FE8C0",
            ["WarnBg"] = "#3A2A10", ["BadgeBg"] = "#12202E",
            ["LogoFill"] = "#10222F", ["LogoMark"] = "#D7EEF7",
            ["RingFill"] = "#0C1724", ["RingStroke"] = "#1D3A4D",
        },
        // Vibrante: o visual da v1 que Fábio preferiu — grafite mais
        // fundo, ciano mais presente, cards mais marcados.
        [AppSettings.ThemeVibrante] = new()
        {
            ["Bg"] = "#08111D", ["SidebarBg"] = "#060D17", ["Surface"] = "#10233A",
            ["Surface2"] = "#16304D", ["Border"] = "#1E4A6B", ["Text"] = "#F2F9FE",
            ["Muted"] = "#8FB4CC", ["Accent"] = "#00D4FF", ["AccentDark"] = "#06344A",
            ["Selected"] = "#0E3D5C", ["AccentDim"] = "#0A7FA8",
            ["AccentHover"] = "#4DE3FF", ["AccentPressed"] = "#00A8CC",
            ["OnAccent"] = "#03222E", ["BorderStrong"] = "#2E7FA8",
            ["SurfaceHover"] = "#1D4066", ["NavHover"] = "#0D2742",
            ["Track"] = "#1E3A52", ["Thumb"] = "#2E5A78", ["Knob"] = "#D7EEF7",
            ["DangerText"] = "#FF8A8E", ["DangerBorder"] = "#7A2E33",
            ["DangerBg"] = "#3A1D22", ["BannerBg"] = "#2E2410",
            ["BannerBorder"] = "#5A4315", ["BannerText"] = "#F2C879",
            ["OkBg"] = "#0E3325", ["OkBorder"] = "#1E5A3A", ["OkText"] = "#9FE8C0",
            ["WarnBg"] = "#3A2A10", ["BadgeBg"] = "#0D2742",
            ["LogoFill"] = "#0A2A3D", ["LogoMark"] = "#E6F7FF",
            ["RingFill"] = "#081826", ["RingStroke"] = "#1E5A78",
        },
        // Nativo: Configurações do Windows em modo escuro — superfícies
        // neutras, azul do sistema, listas planas.
        [AppSettings.ThemeNativo] = new()
        {
            ["Bg"] = "#202020", ["SidebarBg"] = "#1B1B1B", ["Surface"] = "#2B2B2B",
            ["Surface2"] = "#333333", ["Border"] = "#3D3D3D", ["Text"] = "#FFFFFF",
            ["Muted"] = "#C8C8C8", ["Accent"] = "#4CC2FF", ["AccentDark"] = "#0F2B3D",
            ["Selected"] = "#3A3A3A", ["AccentDim"] = "#2A6B8F",
            ["AccentHover"] = "#7BD3FF", ["AccentPressed"] = "#2FA8E0",
            ["OnAccent"] = "#0B2A3D", ["BorderStrong"] = "#5A5A5A",
            ["SurfaceHover"] = "#3D3D3D", ["NavHover"] = "#2E2E2E",
            ["Track"] = "#4A4A4A", ["Thumb"] = "#5A5A5A", ["Knob"] = "#E8E8E8",
            ["DangerText"] = "#FF99A0", ["DangerBorder"] = "#8A3A3F",
            ["DangerBg"] = "#3D2023", ["BannerBg"] = "#3D2E14",
            ["BannerBorder"] = "#6B521F", ["BannerText"] = "#F2C879",
            ["OkBg"] = "#1E3D2A", ["OkBorder"] = "#2E6B45", ["OkText"] = "#9FE8C0",
            ["WarnBg"] = "#3D2E14", ["BadgeBg"] = "#2E2E2E",
            ["LogoFill"] = "#2B2B2B", ["LogoMark"] = "#E8F6FF",
            ["RingFill"] = "#262626", ["RingStroke"] = "#4A4A4A",
        },
    };

    public static string Current { get; private set; } = AppSettings.ThemeHibrido;

    public static void Apply(string theme)
    {
        theme = AppSettings.NormalizeTheme(theme);
        Current = theme;
        var palette = Palettes[theme];
        var resources = Application.Current?.Resources;
        if (resources == null) return;
        foreach (var (key, hex) in palette)
        {
            if (ColorConverter.ConvertFromString(hex) is Color color)
            {
                var brush = new SolidColorBrush(color);
                brush.Freeze();
                resources[key] = brush;
            }
        }
    }

    public static Brush Brush(string key) =>
        Application.Current?.Resources[key] as Brush ?? Brushes.Transparent;
}
