using System.Globalization;

namespace TopicShelf.Ui;

/// <summary>Числа, размеры и время по-русски.</summary>
public static class Words
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    /// <summary>Правильное окончание: 1 файл, 2 файла, 5 файлов.</summary>
    public static string Form(long number, string one, string few, string many)
    {
        var tail = Math.Abs(number) % 100;
        if (tail is >= 11 and <= 14) return many;
        return (tail % 10) switch
        {
            1 => one,
            >= 2 and <= 4 => few,
            _ => many,
        };
    }

    public static string Count(long number, string one, string few, string many) => $"{number.ToString("N0", Russian)} {Form(number, one, few, many)}";

    public static string Files(long number) => Count(number, "файл", "файла", "файлов");

    public static string Members(long number) => Count(number, "участник", "участника", "участников");

    public static string Size(long bytes)
    {
        if (bytes < 1024) return $"{bytes} Б";
        string[] units = ["КБ", "МБ", "ГБ", "ТБ"];
        var value = bytes / 1024.0;
        var unit = 0;
        while (value >= 1000 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return value.ToString(value >= 100 || unit == 0 ? "0" : "0.#", Russian) + " " + units[unit];
    }

    public static string Speed(double bytesPerSecond) => Size((long)bytesPerSecond) + "/с";

    /// <summary>Сколько осталось, без ложной точности.</summary>
    public static string Left(TimeSpan span) => span switch
    {
        { TotalSeconds: < 50 } => "меньше минуты",
        { TotalMinutes: < 59.5 } => $"примерно {Math.Max(1, (int)Math.Round(span.TotalMinutes))} мин",
        { TotalHours: < 24 } => $"примерно {(int)span.TotalHours} ч" + (span.Minutes >= 5 && span.TotalHours < 10 ? $" {span.Minutes / 5 * 5} мин" : ""),
        _ => "больше суток",
    };

    /// <summary>Сколько ждать: «минуту», «5 мин», «2 ч».</summary>
    public static string Wait(TimeSpan span) => span switch
    {
        { TotalSeconds: <= 60 } => "минуту",
        { TotalHours: < 1 } => $"{(int)Math.Ceiling(span.TotalMinutes)} мин",
        _ => $"{(int)Math.Ceiling(span.TotalHours)} ч",
    };

    public static string When(DateTimeOffset moment, DateTimeOffset now)
    {
        var (day, today) = (moment.ToLocalTime().Date, now.ToLocalTime().Date);
        var time = moment.ToLocalTime().ToString("HH:mm", Russian);
        if (day == today) return $"сегодня, {time}";
        if (day == today.AddDays(-1)) return $"вчера, {time}";
        return moment.ToLocalTime().ToString(day.Year == today.Year ? "d MMMM, HH:mm" : "d MMMM yyyy", Russian);
    }

    /// <summary>Дата в ленте: «26 декабря», а для прошлых лет ещё и год.</summary>
    public static string Day(DateTime day) => day.ToString(day.Year == DateTime.Today.Year ? "d MMMM" : "d MMMM yyyy 'г.'", Russian);

    /// <summary>Время в списке: сегодня — часы, на этой неделе — день, раньше — дата.</summary>
    public static string Short(DateTimeOffset moment, DateTimeOffset now)
    {
        var (day, today) = (moment.ToLocalTime().Date, now.ToLocalTime().Date);
        if (day == today) return moment.ToLocalTime().ToString("HH:mm", Russian);
        return day > today.AddDays(-7) ? Russian.DateTimeFormat.GetShortestDayName(day.DayOfWeek) : day.ToString("dd.MM.yy", Russian);
    }

    /// <summary>Длительность видео: «0:15», «1:02:03».</summary>
    public static string Length(int seconds) => TimeSpan.FromSeconds(seconds).ToString(seconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss");

    /// <summary>Несколько имён через запятую, а про остальные — сколько их.</summary>
    public static string Some(IReadOnlyCollection<string> names, int show = 3)
    {
        var shown = string.Join(", ", names.Take(show).Select(name => $"«{name}»"));
        return names.Count > show ? $"{shown} и ещё {names.Count - show}" : shown;
    }
}
