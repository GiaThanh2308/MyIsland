using System.Globalization;

namespace MyIsland.Core;

/// <summary>Synchronizes formatting culture (dates, numbers) with the active <see cref="AppLanguage"/>.</summary>
public static class UiCulture
{
    public static CultureInfo Value { get; private set; } = CultureInfo.GetCultureInfo("en-US");

    public static void Apply(AppLanguage language)
    {
        var culture = CultureInfo.GetCultureInfo(language == AppLanguage.Vietnamese ? "vi-VN" : "en-US");
        Value = culture;
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }
}
