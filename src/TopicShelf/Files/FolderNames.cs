using System.Text;
using System.Text.RegularExpressions;

namespace TopicShelf.Files;

/// <summary>Названия папок и категорий: что из чего можно сделать и что считать одинаковым.</summary>
public static partial class FolderNames
{
    private const int MaxFolderLength = 80;
    public const int MaxTopicLength = 128;

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Имя папки для категории или группы: без знаков, которые Windows запрещает.</summary>
    public static string ForFolder(string title)
    {
        var name = new StringBuilder(title.Length);
        foreach (var letter in title.Trim())
        {
            name.Append(letter switch
            {
                ':' => " -",
                '/' or '\\' or '|' => "-",
                '"' => "'",
                '<' or '>' or '*' or '?' => "",
                _ when char.IsControl(letter) => "",
                _ => letter.ToString(),
            });
        }
        var clean = Spaces().Replace(name.ToString(), " ").Trim();
        if (clean.Length > MaxFolderLength)
        {
            // Не разрезаем пополам эмодзи: оно занимает два знака.
            var length = char.IsHighSurrogate(clean[MaxFolderLength - 1]) ? MaxFolderLength - 1 : MaxFolderLength;
            clean = clean[..length];
        }
        clean = clean.TrimEnd('.', ' ');
        if (clean.Length == 0) return "Без названия";
        var stem = clean.Split('.')[0];
        return Reserved.Contains(stem) ? "_" + clean : clean;
    }

    /// <summary>Добавляет к имени номер, если такое уже занято.</summary>
    public static string Free(string name, Func<string, bool> taken)
    {
        if (!taken(name)) return name;
        for (var number = 2; ; number++)
            if (!taken($"{name} ({number})")) return $"{name} ({number})";
    }

    /// <summary>Одно ли это название. Регистр, лишние пробелы и запрещённые в папках знаки не важны.</summary>
    public static bool Same(string one, string other) =>
        string.Equals(ForFolder(one).Normalize(), ForFolder(other).Normalize(), StringComparison.CurrentCultureIgnoreCase);

    /// <summary>Так Windows называет папку, пока ей не дали имя.</summary>
    public static bool IsUnnamed(string name) => Unnamed().IsMatch(name);

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^(Новая папка|New folder)( \(\d+\))?$", RegexOptions.IgnoreCase)]
    private static partial Regex Unnamed();
}
