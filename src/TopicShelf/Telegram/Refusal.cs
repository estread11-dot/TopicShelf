using System.Text.RegularExpressions;

namespace TopicShelf.Telegram;

public enum RefusalReason
{
    /// <summary>Нет связи с Telegram.</summary>
    Network,

    /// <summary>Telegram просит подождать.</summary>
    Busy,

    /// <summary>Вход в аккаунт завершён.</summary>
    SignedOut,

    /// <summary>Группы больше нет или пользователь из неё вышел.</summary>
    NoGroup,

    /// <summary>Категории больше нет.</summary>
    NoTopic,

    /// <summary>Категория закрыта для сообщений.</summary>
    TopicClosed,

    /// <summary>В этой группе такие файлы отправлять нельзя.</summary>
    NoRights,

    /// <summary>Telegram отказался принять именно этот файл.</summary>
    Rejected,
}

/// <summary>Почему Telegram отказал и сколько просит подождать.</summary>
public sealed partial record Refusal(RefusalReason Reason, string Text = "", TimeSpan RetryAfter = default)
{
    private static readonly string[] NoRightsMarks =
    [
        "write access", "not enough rights", "have no rights", "administrator rights", "forbidden", "chat_restricted", "chat_admin_required",
        "user_banned_in_channel", "chat_guest_send",
    ];

    private static readonly string[] NoGroupMarks =
        ["chat not found", "chat_id_invalid", "channel_private", "channel_invalid", "peer_id_invalid", "deactivated", "can't access the chat"];

    private static readonly string[] NoTopicMarks = ["topic_deleted", "topic_id_invalid", "topic not found", "message thread not found", "invalid topic identifier"];

    public static Refusal Of(TdError error, double retryAfterSeconds = 0)
    {
        var text = error.Message;
        var lower = text.ToLowerInvariant();
        var wait = RetryAfterText().Match(text) is { Success: true } match ? double.Parse(match.Groups[1].Value) : retryAfterSeconds;
        var reason = 0 switch
        {
            _ when error.Code == 429 || wait > 0 => RefusalReason.Busy,
            _ when error.Code == 401 || lower.Contains("unauthorized") => RefusalReason.SignedOut,
            _ when lower.Contains("topic_closed") => RefusalReason.TopicClosed,
            _ when NoTopicMarks.Any(lower.Contains) => RefusalReason.NoTopic,
            _ when NoGroupMarks.Any(lower.Contains) => RefusalReason.NoGroup,
            _ when error.Code == 403 || NoRightsMarks.Any(lower.Contains) => RefusalReason.NoRights,
            _ when IsConnection(error) => RefusalReason.Network,
            _ => RefusalReason.Rejected,
        };
        return new Refusal(reason, text, TimeSpan.FromSeconds(wait));
    }

    /// <summary>Сбой связи или самого сервера: ответа по существу Telegram не дал.</summary>
    public static bool IsConnection(TdError error) => error.Code is >= 500 or <= 0;

    [GeneratedRegex(@"(?:retry after |_WAIT_)(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex RetryAfterText();
}
