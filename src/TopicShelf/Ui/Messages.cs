using System.Text.RegularExpressions;
using TopicShelf.Telegram;

namespace TopicShelf.Ui;

/// <summary>Объяснения простыми словами вместо кодов Telegram.</summary>
public static partial class Messages
{
    public const int HashLength = 32;

    public const string Offline = "Нет связи с Telegram. Проверьте интернет. Если Telegram у вас работает только через VPN, включите VPN.";

    /// <summary>Так путают при наборе вручную. В api_hash бывают только цифры и буквы от a до f, поэтому замена однозначна.</summary>
    private static readonly Dictionary<char, char> Lookalikes = new()
    {
        ['а'] = 'a', ['с'] = 'c', ['е'] = 'e', ['о'] = '0', ['o'] = '0', ['l'] = '1', ['i'] = '1',
    };

    /// <summary>Отказ во время входа в аккаунт.</summary>
    public static string SignIn(TdError error)
    {
        var text = error.Message;
        bool Has(string mark) => text.Contains(mark, StringComparison.OrdinalIgnoreCase);
        return error switch
        {
            _ when Has("API_ID_INVALID") || Has("api_id") => "api_id или api_hash не подходят. Сверьте их с my.telegram.org.",
            _ when Has("API_ID_PUBLISHED_FLOOD") => "Telegram ограничил вход с этими ключами. Проверьте, что api_id и api_hash ваши собственные.",
            _ when Has("PHONE_NUMBER_INVALID") => "Номер не подходит. Напишите его целиком, с плюсом и кодом страны.",
            _ when Has("PHONE_NUMBER_BANNED") => "Этот номер заблокирован в Telegram.",
            _ when Has("PHONE_CODE_EXPIRED") => "Код устарел. Запросите новый.",
            _ when Has("PASSWORD_HASH_INVALID") => "Пароль не подошёл.",
            _ when Has("CODE_INVALID") || Has("CODE_EMPTY") => "Код не подошёл. Проверьте цифры.",
            _ when Has("already in use") => "Программа уже запущена. Посмотрите значок возле часов.",
            _ when Has("disk space") || Has("no space") => "На диске закончилось место. Освободите его и попробуйте снова.",
            _ when Has("UPDATE_APP_TO_LOGIN") => "Telegram требует более новую версию программы.",
            _ => General(error),
        };
    }

    /// <summary>Отказ при работе с группами и категориями.</summary>
    public static string General(TdError error)
    {
        var refusal = Refusal.Of(error);
        var text = error.Message;
        bool Has(string mark) => text.Contains(mark, StringComparison.OrdinalIgnoreCase);
        return refusal.Reason switch
        {
            RefusalReason.Busy => $"Слишком много попыток. Telegram просит подождать {Words.Wait(refusal.RetryAfter == default ? TimeSpan.FromMinutes(1) : refusal.RetryAfter)}.",
            RefusalReason.Network => Offline,
            RefusalReason.SignedOut => "Вход в Telegram завершён. Войдите ещё раз.",
            _ when Has("CHANNELS_TOO_MUCH") => "У вас слишком много групп и каналов. Выйдите из ненужных в Telegram и попробуйте снова.",
            _ when Has("CHANNELS_ADMIN_PUBLIC_TOO_MUCH") => "У вас слишком много открытых групп. Сначала закройте одну из них.",
            _ when Has("USERNAME_OCCUPIED") => "Этот адрес уже занят.",
            _ when Has("USERNAME_INVALID") => "Такой адрес не подходит.",
            _ when Has("TOPIC_TITLE_EMPTY") => "Напишите название.",
            RefusalReason.NoGroup => "Группа недоступна: её удалили или вы из неё вышли.",
            RefusalReason.NoTopic => "Этой категории больше нет.",
            RefusalReason.NoRights => "В этой группе вам это не разрешено.",
            _ => $"Telegram ответил: {text}",
        };
    }

    /// <summary>Оставляет в набранном только то, что бывает в api_hash.</summary>
    public static string CleanHash(string typed) => new([.. typed.ToLowerInvariant()
        .Select(letter => Lookalikes.GetValueOrDefault(letter, letter))
        .Where(letter => letter is >= '0' and <= '9' or >= 'a' and <= 'f')
        .Take(HashLength)]);

    /// <summary>По четыре знака: так набранное легко сверить глазами.</summary>
    public static string SplitHash(string hash) => string.Join(' ', hash.Chunk(4).Select(part => new string(part)));

    /// <summary>Находит api_id и api_hash в скопированном тексте. Можно вставить кусок страницы my.telegram.org.</summary>
    public static (string? ApiId, string? ApiHash) FindKeys(string text)
    {
        var hash = HashPattern().Match(text);
        var id = IdPattern().Match(HashPattern().Replace(text, " "));
        return (id.Success ? id.Value : null, hash.Success ? hash.Value.ToLowerInvariant() : null);
    }

    [GeneratedRegex("(?<![0-9a-fA-F])[0-9a-fA-F]{32}(?![0-9a-fA-F])")]
    private static partial Regex HashPattern();

    [GeneratedRegex(@"(?<![0-9a-zA-Z.])\d{4,10}(?![0-9a-zA-Z.])")]
    private static partial Regex IdPattern();
}
