using Android.Content;
using Android.Content.PM;
using Gheychi.App.Services;

namespace Gheychi.App.Platforms.Android;

/// <summary>
/// The launcher icon. AndroidManifest.xml declares one launcher alias per icon, and the one that is enabled is the
/// icon on the home screen and in the app drawer; switching enables one alias and disables the others.
/// </summary>
internal static class AppIconSwitcher
{
    /// <summary>Icon id (an AppPreferences.Icon* value) and its launcher alias, the Gheychi icon first.</summary>
    public static readonly IReadOnlyList<(string Icon, string Alias)> Icons =
    [
        // The name MainActivity had before the aliases, kept so an update leaves the existing home-screen icon in place.
        (AppPreferences.IconGheychi, "crc6426d4b22b25096775.MainActivity"),
        (AppPreferences.IconStock, "com.evergreen.gheychiapp.LauncherStock"),
        (AppPreferences.IconBubble, "com.evergreen.gheychiapp.LauncherBubble"),
        (AppPreferences.IconDots, "com.evergreen.gheychiapp.LauncherDots"),
        (AppPreferences.IconForum, "com.evergreen.gheychiapp.LauncherForum"),
        (AppPreferences.IconLight, "com.evergreen.gheychiapp.LauncherLight"),
        (AppPreferences.IconSamsung, "com.evergreen.gheychiapp.LauncherSamsung")
    ];

    /// <summary>
    /// The icon id the phone shows now. Asks the system, so it is for the Appearance screen and not for start-up.
    /// </summary>
    public static string Current()
    {
        var context = Platform.AppContext;
        // Every alias but the first is off in the manifest, so the first is on unless one of the others was enabled.
        foreach (var (icon, alias) in Icons.Skip(1))
        {
            if (context.PackageManager?.GetComponentEnabledSetting(new ComponentName(context, alias)) == ComponentEnabledState.Enabled)
                return icon;
        }

        return AppPreferences.IconGheychi;
    }

    /// <summary>
    /// Shows the icon with that id. The new alias is enabled before the others are disabled, so the app is never
    /// without a launcher entry, and DontKillApp keeps the running app alive while the launcher redraws.
    /// </summary>
    public static void Apply(string icon)
    {
        var context = Platform.AppContext;
        if (context.PackageManager is not { } packages)
            return;

        var on = Icons.FirstOrDefault(i => i.Icon == icon);
        if (on.Alias is null)
            on = Icons[0];

        packages.SetComponentEnabledSetting(new ComponentName(context, on.Alias), ComponentEnabledState.Enabled, ComponentEnableOption.DontKillApp);
        foreach (var (_, alias) in Icons)
        {
            if (alias != on.Alias)
                packages.SetComponentEnabledSetting(new ComponentName(context, alias), ComponentEnabledState.Disabled, ComponentEnableOption.DontKillApp);
        }

        AppPreferences.AppIcon = on.Icon;
    }
}
