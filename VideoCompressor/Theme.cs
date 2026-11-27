using Microsoft.Win32;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace VideoCompressor;

/// <summary>
/// Mantém a paleta em dois tons e aplica a variante que combina com o tema do Windows.
/// Os brushes são compartilhados por StaticResource, então trocar a cor deles atualiza a janela inteira.
/// </summary>
public static class Theme
{
    private static readonly Dictionary<string, (string Light, string Dark)> Palette = new()
    {
        ["AppBackgroundBrush"] = ("#F4F7FB", "#0E1520"),
        ["SurfaceBrush"] = ("#FFFFFF", "#17202C"),
        ["InkBrush"] = ("#101B2E", "#E9EFF8"),
        ["MutedBrush"] = ("#5C6B82", "#A8B5C7"),
        ["FaintBrush"] = ("#8A97A9", "#7E8CA1"),
        ["LineBrush"] = ("#DFE6F0", "#263140"),
        ["SoftLineBrush"] = ("#EDF1F7", "#1E2836"),
        ["AccentBrush"] = ("#2563EB", "#4F8DF7"),
        ["AccentHoverBrush"] = ("#1D4ED8", "#6BA1FF"),
        ["AccentPressBrush"] = ("#1A43B8", "#3C79E8"),
        ["AccentSoftBrush"] = ("#EDF3FF", "#1B2A44"),
        ["DangerBrush"] = ("#DC2626", "#F87171"),
        ["DisabledFillBrush"] = ("#F5F7FA", "#1B2432"),
        ["DisabledInkBrush"] = ("#A9B5C6", "#66748A"),
        ["DisabledAccentBrush"] = ("#C4D0E2", "#33415A"),
        ["HoverSurfaceBrush"] = ("#F3F7FD", "#1E2A3A"),
        ["PressSurfaceBrush"] = ("#E7EEF9", "#243347"),
        ["LineHoverBrush"] = ("#C9D6E8", "#33415A"),
        ["DangerSoftBrush"] = ("#FDECEC", "#3A1F23"),
        ["DangerSoftPressBrush"] = ("#F9DADA", "#4A282C"),
        ["ThumbBrush"] = ("#CBD6E5", "#3B4A61"),
        ["ThumbHoverBrush"] = ("#A9B8CC", "#4E5F7A"),
        ["TrackBrush"] = ("#E7EDF6", "#1B2432"),
        ["ThumbPlaceholderBrush"] = ("#EDF1F7", "#1E2836"),
        ["ThumbGlyphBrush"] = ("#B9CDF5", "#33507F"),
    };

    public static bool IsDark { get; private set; }

    /// <summary>Preferência do usuário: "system", "light" ou "dark".</summary>
    public static string Mode { get; private set; } = "system";

    /// <summary>Lê a preferência "aplicativos no modo escuro" do Windows.</summary>
    public static bool SystemPrefersDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch { return false; }
    }

    /// <summary>Reaplica o tema só quando o modo é automático e o Windows mudou.</summary>
    public static void RefreshFromSystem()
    {
        if (Mode == "system" && SystemPrefersDark() != IsDark) Apply();
    }

    /// <summary>Aplica a paleta do modo escolhido (automático, claro ou escuro).</summary>
    public static void Apply(string? mode = null)
    {
        if (Application.Current is not { } app) return;
        if (mode is not null) Mode = mode;
        var dark = Mode == "dark" || (Mode == "system" && SystemPrefersDark());
        IsDark = dark;

        foreach (var (key, chances) in Palette)
        {
            if (ColorConverter.ConvertFromString(dark ? chances.Dark : chances.Light) is not Color color) continue;
            // Os brushes do XAML chegam congelados: nesse caso trocamos o recurso,
            // e o DynamicResource usado na interface resolve a nova instância.
            if (app.Resources[key] is SolidColorBrush brush && !brush.IsFrozen) brush.Color = color;
            else app.Resources[key] = new SolidColorBrush(color);
        }

        // No escuro a sombra precisa ser mais presente para separar os cartões.
        // O efeito do XAML vem congelado, então trocamos a instância do recurso.
        if (app.Resources["CardShadow"] is DropShadowEffect shadow)
        {
            try
            {
                if (shadow.IsFrozen)
                {
                    var copy = shadow.Clone();
                    copy.Opacity = dark ? 0.4 : 0.07;
                    app.Resources["CardShadow"] = copy;
                }
                else shadow.Opacity = dark ? 0.4 : 0.07;
            }
            catch { }
        }
    }
}
