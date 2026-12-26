using System.Globalization;
using System.Text.Json;
using TopicShelf.Telegram;

namespace TopicShelf.Tests;

public sealed class SchemeException(string message) : Exception("TDLib: " + message);

/// <summary>
/// Официальное описание TDLib. Проверяет, что программа отправляет и ждёт то, что в библиотеке есть:
/// опечатку в имени поля или команды настоящая TDLib молча пропустила бы или отвергла.
/// </summary>
public static class TdScheme
{
    private sealed record Entry(string Result, Dictionary<string, string> Fields);

    private static readonly HashSet<string> Primitives = ["string", "bytes", "int64", "Bool", "int32", "int53", "double"];
    private static readonly Dictionary<string, Entry> Functions = [];
    private static readonly Dictionary<string, Entry> Objects = [];

    static TdScheme()
    {
        using var stream = typeof(TdScheme).Assembly.GetManifestResourceStream("td_api.tl")!;
        using var reader = new StreamReader(stream);
        var target = Objects;
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("//") || string.IsNullOrWhiteSpace(line)) continue;
            if (line == "---functions---") target = Functions;
            else if (line == "---types---") target = Objects;
            else
            {
                var halves = line.TrimEnd(';').Split(" = ");
                var words = halves[0].Split(' ');
                target[words[0]] = new Entry(halves[1], words.Skip(1).Where(word => word.Contains(':'))
                    .ToDictionary(word => word[..word.IndexOf(':')], word => word[(word.IndexOf(':') + 1)..]));
            }
        }
    }

    public static void CheckRequest(JsonElement request) =>
        CheckFields(request, Functions.GetValueOrDefault(request.Type()) ?? throw new SchemeException($"нет команды {request.Type()}"), request.Type());

    public static void CheckUpdate(JsonElement update) => CheckObject(update, "Update", update.Type());

    public static void CheckAnswer(string function, JsonElement answer)
    {
        if (answer.Type() != "error") CheckObject(answer, Functions[function].Result, $"ответ {function}");
    }

    private static void CheckObject(JsonElement value, string expected, string place)
    {
        var name = value.Type();
        if (name.Length == 0)
        {
            // В ответах внутри тестов тип вложенного объекта можно не писать, если он единственный.
            var only = Objects.Where(item => string.Equals(item.Value.Result, expected, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
            name = only.Count == 1 ? only[0].Key : throw new SchemeException($"{place}: не указан @type");
        }
        var entry = Objects.GetValueOrDefault(name) ?? throw new SchemeException($"{place}: нет типа {name}");
        if (!string.Equals(name, expected, StringComparison.OrdinalIgnoreCase) && entry.Result != char.ToUpperInvariant(expected[0]) + expected[1..])
            throw new SchemeException($"{place}: {name} вместо {expected}");
        CheckFields(value, entry, name);
    }

    private static void CheckFields(JsonElement value, Entry entry, string name)
    {
        foreach (var field in value.EnumerateObject())
        {
            if (field.Name.StartsWith('@')) continue;
            var type = entry.Fields.GetValueOrDefault(field.Name) ?? throw new SchemeException($"у {name} нет поля {field.Name}");
            Check(field.Value, type, $"{name}.{field.Name}");
        }
    }

    private static void Check(JsonElement value, string type, string place)
    {
        var fits = type switch
        {
            "string" or "bytes" => value.ValueKind == JsonValueKind.String,
            "int64" => value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), CultureInfo.InvariantCulture, out _),
            "Bool" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "int32" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _),
            "int53" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
            "double" => value.ValueKind == JsonValueKind.Number,
            _ => true,
        };
        if (!fits) throw new SchemeException($"{place}: значение {value} не подходит к типу {type}");
        if (type.StartsWith("vector<"))
        {
            if (value.ValueKind != JsonValueKind.Array) throw new SchemeException($"{place}: ожидался список");
            foreach (var item in value.EnumerateArray()) Check(item, type["vector<".Length..^1], place);
        }
        else if (value.ValueKind == JsonValueKind.Object) CheckObject(value, type, place);
        else if (value.ValueKind != JsonValueKind.Null && !Primitives.Contains(type)) throw new SchemeException($"{place}: ожидался объект {type}");
    }
}

/// <summary>Проверка самой проверки: ошибки в командах она обязана замечать.</summary>
public class TdSchemeTests
{
    private static void Request(string json) => TdScheme.CheckRequest(JsonDocument.Parse(json).RootElement);

    [Fact]
    public void Correct_request_passes() => Request(
        """
        {"@type":"sendMessage","@extra":7,"chat_id":-100,"topic_id":{"@type":"messageTopicForum","forum_topic_id":5},
         "input_message_content":{"@type":"inputMessageVideo",
         "video":{"@type":"inputVideo","video":{"@type":"inputFileLocal","path":"a.mp4"},"duration":5,"supports_streaming":true},
         "caption":{"@type":"formattedText","text":"a"}}}
        """);

    [Theory]
    [InlineData("""{"@type":"sendMessages"}""", "нет команды sendMessages")]
    [InlineData("""{"@type":"sendMessage","chatId":1}""", "нет поля chatId")]
    [InlineData("""{"@type":"sendMessage","chat_id":"1"}""", "не подходит к типу int53")]
    [InlineData("""{"@type":"checkAuthenticationCode","code":12345}""", "не подходит к типу string")]
    [InlineData("""{"@type":"createForumTopic","icon":{"@type":"forumTopicIcon","custom_emoji_id":0}}""", "не подходит к типу int64")]
    [InlineData("""{"@type":"sendMessage","input_message_content":{"@type":"inputMessageFilm"}}""", "нет типа inputMessageFilm")]
    [InlineData("""{"@type":"sendMessage","input_message_content":{"@type":"inputFileLocal"}}""", "вместо InputMessageContent")]
    [InlineData("""{"@type":"deleteMessages","message_ids":[{"@type":"inputFileLocal"}]}""", "не подходит к типу int53")]
    public void Mistakes_are_noticed(string json, string reason) =>
        Assert.Contains(reason, Assert.Throws<SchemeException>(() => Request(json)).Message);
}
