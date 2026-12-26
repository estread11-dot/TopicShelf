using Microsoft.Win32;
using TopicShelf.Storage;

namespace TopicShelf.Ui;

/// <summary>Светлая тема или тёмная: по выбору пользователя или вслед за Windows.</summary>
public sealed class Themes
{
    private readonly OptionsStore options;
    private readonly Func<bool> isWindowsDark;
    private bool known;

    public Themes(OptionsStore options, Func<bool>? isWindowsDark = null)
    {
        this.options = options;
        this.isWindowsDark = isWindowsDark ?? AskWindows;
        known = IsDark;
        options.Changed += _ => Look();
        SystemEvents.UserPreferenceChanged += (_, change) =>
        {
            if (change.Category == UserPreferenceCategory.General) Look();
        };
    }

    /// <summary>Тема стала другой. Приходит из любого потока.</summary>
    public event Action? Changed;

    public bool IsDark => options.Current.Theme switch
    {
        ThemeChoice.Light => false,
        ThemeChoice.Dark => true,
        _ => isWindowsDark(),
    };

    private void Look()
    {
        if (known == IsDark) return;
        known = !known;
        Changed?.Invoke();
    }

    private static bool AskWindows() =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;
}
