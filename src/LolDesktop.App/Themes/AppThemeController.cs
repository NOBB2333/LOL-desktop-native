using AwA.Arc;
using AwA.Arc.Themes.Corners;

namespace LolDesktop.App.Shell;

public static class AppThemeController
{
    public static event Action? ThemeChanged;

    public static string AccentHexForTheme(string? theme) => (theme ?? "").Trim().ToLowerInvariant() switch
    {
        "paper" => "#B45309",
        "night" => "#475569",
        _ => "#0F766E" // mint (default)
    };

    public static void ConfigureStartup(ArcThemeBuilder theme, string? palette = "mint", string? colorMode = "light", bool compact = false)
        => theme
            .Appearance(ParseAppearance(colorMode))
            .Accent(AccentHexForTheme(palette))
            .HalfCorners()
            .Compact(compact)
            .Motion(ArcMotionLevel.Full);

    public static void Apply(string? palette, string? colorMode, bool compact = false)
    {
        try
        {
            ArcAppearance appearance = ParseAppearance(colorMode);
            string accent = AccentHexForTheme(palette);
            ArcTheme.Apply(t => t
                .Appearance(appearance)
                .Accent(accent)
                .HalfCorners()
                .Compact(compact)
                .Motion(ArcMotionLevel.Full));
            ThemeChanged?.Invoke();
        }
        catch (InvalidOperationException) { }
    }

    public static bool IsCurrentlyDark()
    {
        try { return ArcTheme.Current.Appearance == ArcAppearance.Dark; }
        catch (InvalidOperationException) { return false; }
    }

    public static ArcAppearance ParseAppearance(string? mode) => (mode ?? "").Trim().ToLowerInvariant() switch
    {
        "dark" => ArcAppearance.Dark,
        "system" => AppHost.Platform?.Get<AwAUI.Platform.IAppearancePreference>()?.PrefersDark == true
            ? ArcAppearance.Dark
            : ArcAppearance.Light,
        _ => ArcAppearance.Light
    };
}
