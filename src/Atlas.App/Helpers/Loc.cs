using System.Windows;

namespace Atlas.App.Helpers;

public static class Loc
{
    public static string CurrentLanguage { get; private set; } = "ru";
    public static bool IsEnglish => string.Equals(CurrentLanguage, "en", StringComparison.OrdinalIgnoreCase);

    public static event EventHandler? LanguageChanged;

    public static void ApplyLanguage(string lang)
    {
        var normalized = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "ru";
        CurrentLanguage = normalized;

        var app = Application.Current;
        if (app is null) return;

        var dicts = app.Resources.MergedDictionaries;
        for (int i = dicts.Count - 1; i >= 0; i--)
        {
            var src = dicts[i].Source?.OriginalString ?? "";
            if (src.Contains("Strings.ru.xaml", StringComparison.OrdinalIgnoreCase) ||
                src.Contains("Strings.en.xaml", StringComparison.OrdinalIgnoreCase))
            {
                dicts.RemoveAt(i);
            }
        }

        var uri = new Uri($"Themes/Strings.{normalized}.xaml", UriKind.Relative);
        dicts.Add(new ResourceDictionary { Source = uri });
        LanguageChanged?.Invoke(null, EventArgs.Empty);
    }

    public static string Pick(string ru, string en) => IsEnglish ? en : ru;
}
