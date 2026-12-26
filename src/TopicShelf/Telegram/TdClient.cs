using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TopicShelf.Telegram;

/// <summary>Канал к TDLib, официальной библиотеке Telegram. В тестах вместо неё стоит поддельная.</summary>
public interface ITdTransport
{
    /// <summary>Заводит новый экземпляр. Он оживает с первого запроса.</summary>
    int Open();

    void Send(int client, string request);

    /// <summary>Следующее сообщение или null, если за отведённое время ничего не пришло.</summary>
    string? Receive(double timeoutSeconds);
}

/// <summary>Настоящая TDLib из файла tdjson.dll.</summary>
public sealed partial class TdLibrary : ITdTransport
{
    static TdLibrary()
    {
        // В журнал библиотеки попадают номера телефонов и названия чатов, поэтому он выключен.
        Execute("""{"@type":"setLogStream","log_stream":{"@type":"logStreamEmpty"}}""");
        Execute("""{"@type":"setLogVerbosityLevel","new_verbosity_level":0}""");
    }

    public int Open() => td_create_client_id();

    public void Send(int client, string request) => td_send(client, request);

    // Указатель живёт только до следующего вызова, поэтому строку копируем сразу.
    public string? Receive(double timeoutSeconds) => Marshal.PtrToStringUTF8(td_receive(timeoutSeconds));

    private static void Execute(string request) => td_execute(request);

    [LibraryImport("tdjson")]
    private static partial int td_create_client_id();

    [LibraryImport("tdjson", StringMarshalling = StringMarshalling.Utf8)]
    private static partial void td_send(int client, string request);

    [LibraryImport("tdjson")]
    private static partial nint td_receive(double timeout);

    [LibraryImport("tdjson", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint td_execute(string request);
}

/// <summary>Запросы к TDLib с ответами и подписка на её события.</summary>
public sealed class TdClient(ITdTransport transport)
{
    private const double ReceiveSeconds = 10;

    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> answers = new();
    private readonly ConcurrentDictionary<string, Action<JsonElement>> listeners = new();
    private readonly Lock opening = new();
    private long lastId;
    private Thread? receiver;
    private volatile int client;

    /// <summary>События приходят по одному и по порядку. Обработчик не должен ждать ответов TDLib.</summary>
    public void On(string update, Action<JsonElement> listener) =>
        listeners.AddOrUpdate(update, listener, (_, others) => others + listener);

    public void Open()
    {
        lock (opening)
        {
            client = transport.Open();
            if (receiver is null)
            {
                receiver = new Thread(ReceiveForever) { IsBackground = true, Name = "tdlib" };
                receiver.Start();
            }
            transport.Send(client, """{"@type":"getAuthorizationState"}""");
        }
    }

    public Task<JsonElement> Call(string function, params (string Name, JsonNode? Value)[] fields) =>
        Call(Td.Make(function, fields));

    public async Task<JsonElement> Call(JsonObject request)
    {
        var id = Interlocked.Increment(ref lastId);
        var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        answers[id] = answer;
        request["@extra"] = id;
        transport.Send(client, request.Text());
        try
        {
            var result = await answer.Task.ConfigureAwait(false);
            return result.Type() == "error" ? throw new TdError(result.Int("code"), result.Str("message")) : result;
        }
        finally
        {
            answers.TryRemove(id, out _);
        }
    }

    private void ReceiveForever()
    {
        while (true)
            if (transport.Receive(ReceiveSeconds) is { } text) Dispatch(text);
    }

    private void Dispatch(string text)
    {
        // Telegram присылает события обо всех чатах аккаунта. Ненужные отбрасываем, не разбирая.
        listeners.TryGetValue(TypeOf(text), out var interested);
        if (interested is null && text.StartsWith("{\"@type\":\"update", StringComparison.Ordinal)) return;

        using var document = JsonDocument.Parse(text);
        var message = document.RootElement.Clone();
        if (message.TryGetProperty("@extra", out var extra) && extra.TryGetInt64(out var id))
        {
            if (answers.TryGetValue(id, out var answer)) answer.TrySetResult(message);
        }
        else if (message.Int("@client_id") == client)
        {
            interested?.Invoke(message);
        }
    }

    private static string TypeOf(string text)
    {
        const string mark = "\"@type\":\"";
        var start = text.IndexOf(mark, StringComparison.Ordinal);
        if (start < 0) return "";
        start += mark.Length;
        var end = text.IndexOf('"', start);
        return end < 0 ? "" : text[start..end];
    }
}
