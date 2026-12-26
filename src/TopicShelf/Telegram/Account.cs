using System.Text.Json;
using TopicShelf.Storage;

namespace TopicShelf.Telegram;

public enum CodeSentTo { TelegramApp, Sms, Call, Other }

/// <summary>На каком шаге вход в аккаунт Telegram.</summary>
public abstract record SignIn
{
    public sealed record Loading : SignIn;

    /// <summary>Нет api_id и api_hash, или с ними не удалось начать: тогда известна причина.</summary>
    public sealed record NeedKeys(TdError? Refusal = null) : SignIn;

    public sealed record NeedPhone : SignIn;
    public sealed record NeedCode(string Phone, CodeSentTo SentTo) : SignIn;
    public sealed record NeedEmail : SignIn;
    public sealed record NeedEmailCode(string Email) : SignIn;

    /// <summary>Облачный пароль.</summary>
    public sealed record NeedPassword(string Hint) : SignIn;

    /// <summary>Telegram требует то, что можно сделать только в его собственном приложении.</summary>
    public sealed record NeedOfficialApp(bool NotRegistered) : SignIn;

    public sealed record Ready(string Name, bool Premium) : SignIn;
}

/// <summary>Как этот компьютер будет выглядеть в списке «Устройства» в Telegram.</summary>
public sealed record DeviceInfo(string Model, string System, string AppVersion);

/// <summary>Вход в аккаунт пользователя по его api_id и api_hash. Сессию хранит TDLib в зашифрованном виде.</summary>
public sealed class Account
{
    private enum Stage { Closed, Opening, WaitsParameters, Working }

    private readonly TdClient td;
    private readonly SecretStore secrets;
    private readonly string directory;
    private readonly DeviceInfo device;
    private readonly TimeProvider time;
    private long clockShift;

    /// <summary>
    /// Запуск, смена ключей и выход идут строго по очереди. Иначе два нажатия подряд запустили бы
    /// TDLib дважды, и второй экземпляр упёрся бы в хранилище, занятое первым.
    /// </summary>
    private readonly SemaphoreSlim turn = new(1, 1);

    private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile Stage stage = Stage.Closed;
    private readonly Lock cache = new();
    private volatile bool leaving;
    private int started;
    private int downloading;

    public Account(TdClient td, SecretStore secrets, string directory, DeviceInfo device, TimeProvider? time = null)
    {
        this.time = time ?? TimeProvider.System;
        this.td = td;
        this.secrets = secrets;
        this.directory = directory;
        this.device = device;
        td.On("updateAuthorizationState", update =>
        {
            if (update.Obj("authorization_state") is { } state) OnState(state);
        });
        td.On("updateConnectionState", update =>
            Online.Value = update.Obj("state")?.Type() is "connectionStateReady" or "connectionStateUpdating");
        td.On("updateOption", update =>
        {
            // Подписка может закончиться или начаться, пока программа работает: от неё зависит предел размера файла.
            if (update.Str("name") == "is_premium" && State.Value is SignIn.Ready ready)
                State.Value = ready with { Premium = update.Obj("value")?.Bool("value") ?? false };
            if (update.Str("name") == "unix_time" && update.Obj("value")?.Long("value") is > 0 and var seconds)
                Interlocked.Exchange(ref clockShift, (DateTimeOffset.FromUnixTimeSeconds(seconds) - this.time.GetUtcNow()).Ticks);
        });
    }

    public Live<SignIn> State { get; } = new(new SignIn.Loading());

    /// <summary>Есть ли сейчас связь с серверами Telegram.</summary>
    public Live<bool> Online { get; } = new(false);

    /// <summary>Время по часам Telegram. Часы компьютера могут врать, а сообщения помечены временем сервера.</summary>
    public DateTimeOffset ServerNow => time.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref clockShift));

    public void Start()
    {
        if (Interlocked.Exchange(ref started, 1) == 1) return;
        InTurn(async () =>
        {
            if (secrets.Current.HasKeys) await Open();
            else if (stage == Stage.Closed) State.Value = new SignIn.NeedKeys();
        }).Watch("Запуск Telegram");
    }

    public Task UseKeys(int apiId, string apiHash) => InTurn(async () =>
    {
        var same = secrets.Current.ApiId == apiId && secrets.Current.ApiHash == apiHash;
        if (!same) secrets.Update(known => known with { ApiId = apiId, ApiHash = apiHash });
        switch (stage)
        {
            case Stage.Closed:
                State.Value = new SignIn.Loading();
                await Open();
                break;
            case Stage.WaitsParameters:
                State.Value = new SignIn.Loading();
                await Configure();
                break;
            case Stage.Working when !same:
                // Ключи задаются экземпляру один раз: этот закрываем, OnState откроет новый.
                State.Value = new SignIn.Loading();
                await td.Call("destroy");
                break;
            // Если библиотека ещё запускается, ключи подхватит Configure.
        }
    });

    public Task SendPhone(string phone) => td.Call("setAuthenticationPhoneNumber", ("phone_number", phone));

    public Task SendCode(string code) => td.Call("checkAuthenticationCode", ("code", code));

    public Task ResendCode() =>
        td.Call("resendAuthenticationCode", ("reason", Td.Make("resendCodeReasonUserRequest")));

    public Task SendEmail(string email) => td.Call("setAuthenticationEmailAddress", ("email_address", email));

    public Task SendEmailCode(string code) =>
        td.Call("checkAuthenticationEmailCode", ("code", Td.Make("emailAddressAuthenticationCode", ("code", code))));

    public Task SendPassword(string password) => td.Call("checkAuthenticationPassword", ("password", password));

    /// <summary>Завершает сеанс на серверах Telegram и стирает его с компьютера. Ключи остаются.</summary>
    public Task SignOut() => InTurn(async () =>
    {
        State.Value = new SignIn.Loading();
        await td.Call("logOut");
    });

    /// <summary>Закрывает сеанс и открывает его снова. Вход при этом сохраняется.</summary>
    public Task Restart() => InTurn(async () =>
    {
        if (stage != Stage.Working || leaving) return;
        State.Value = new SignIn.Loading();
        await td.Call("close").ConfigureAwait(false);
    });

    /// <summary>Закрывает TDLib перед выходом из программы, чтобы она дописала на диск, сколько уже загружено.</summary>
    public async Task Close(TimeSpan patience)
    {
        leaving = true;
        if (stage == Stage.Closed) return;
        td.Call("close").Watch("Закрытие Telegram");
        await Task.WhenAny(closed.Task, Task.Delay(patience)).ConfigureAwait(false);
    }

    private async Task InTurn(Func<Task> work)
    {
        await turn.WaitAsync().ConfigureAwait(false);
        try
        {
            await work().ConfigureAwait(false);
        }
        finally
        {
            turn.Release();
        }
    }

    private Task Open()
    {
        if (stage != Stage.Closed || leaving) return Task.CompletedTask;
        stage = Stage.Opening;
        // Здесь впервые загружается большая библиотека, окно ждать её не должно.
        return Task.Run(td.Open);
    }

    private void OnState(JsonElement state)
    {
        switch (state.Type())
        {
            case "authorizationStateWaitTdlibParameters":
                stage = Stage.WaitsParameters;
                InTurn(Configure).Watch("Настройка Telegram");
                break;
            case "authorizationStateWaitPhoneNumber":
                State.Value = new SignIn.NeedPhone();
                break;
            case "authorizationStateWaitCode":
                var info = state.Obj("code_info");
                var sentTo = info?.Obj("type")?.Type() switch
                {
                    "authenticationCodeTypeTelegramMessage" => CodeSentTo.TelegramApp,
                    "authenticationCodeTypeSms" or "authenticationCodeTypeSmsWord"
                        or "authenticationCodeTypeSmsPhrase" => CodeSentTo.Sms,
                    "authenticationCodeTypeCall" or "authenticationCodeTypeFlashCall"
                        or "authenticationCodeTypeMissedCall" => CodeSentTo.Call,
                    _ => CodeSentTo.Other,
                };
                State.Value = new SignIn.NeedCode(info?.Str("phone_number") ?? "", sentTo);
                break;
            case "authorizationStateWaitEmailAddress":
                State.Value = new SignIn.NeedEmail();
                break;
            case "authorizationStateWaitEmailCode":
                State.Value = new SignIn.NeedEmailCode(state.Obj("code_info")?.Str("email_address_pattern") ?? "");
                break;
            case "authorizationStateWaitPassword":
                State.Value = new SignIn.NeedPassword(state.Str("password_hint"));
                break;
            case "authorizationStateWaitRegistration":
                State.Value = new SignIn.NeedOfficialApp(NotRegistered: true);
                break;
            case "authorizationStateWaitPremiumPurchase":
                State.Value = new SignIn.NeedOfficialApp(NotRegistered: false);
                break;
            case "authorizationStateReady":
                OnReady().Watch("Сведения об аккаунте");
                break;
            case "authorizationStateLoggingOut" or "authorizationStateClosing":
                State.Value = new SignIn.Loading();
                break;
            case "authorizationStateClosed":
                stage = Stage.Closed;
                if (leaving) closed.TrySetResult();
                else InTurn(Open).Watch("Перезапуск Telegram");
                break;
        }
    }

    private async Task Configure()
    {
        if (stage != Stage.WaitsParameters) return;
        var keys = secrets.Current;
        if (!keys.HasKeys)
        {
            State.Value = new SignIn.NeedKeys();
            return;
        }
        stage = Stage.Working;
        try
        {
            try
            {
                await SendParameters(keys).ConfigureAwait(false);
            }
            catch (TdError e) when (WrongDatabaseKey(e))
            {
                // Ключ от хранилища сеанса утерян, открыть его уже нельзя. Файлов пользователя в нём нет,
                // поэтому начинаем вход заново.
                Directory.Delete(directory, recursive: true);
                await SendParameters(keys).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is TdError or IOException or UnauthorizedAccessException)
        {
            stage = Stage.WaitsParameters;
            State.Value = new SignIn.NeedKeys(e as TdError ?? new TdError(0, e.Message));
        }
    }

    /// <summary>Занятое хранилище, нехватка места и прочие сбои — не повод стирать вход: они пройдут сами.</summary>
    private static bool WrongDatabaseKey(TdError error) =>
        error.Message.Contains("encryption key", StringComparison.OrdinalIgnoreCase);

    private async Task SendParameters(Secrets keys)
    {
        Directory.CreateDirectory(directory);
        await td.Call("setTdlibParameters",
            ("use_test_dc", false),
            ("database_directory", Path.Combine(directory, "db")),
            ("files_directory", FilesDirectory),
            ("database_encryption_key", keys.DatabaseKey),
            // Файловая база помнит, какая часть большого видео уже на сервере. Сообщения не храним:
            // очередью и повторами ведает сама программа.
            ("use_file_database", true),
            ("use_chat_info_database", true),
            ("use_message_database", false),
            ("use_secret_chats", false),
            ("api_id", keys.ApiId),
            ("api_hash", keys.ApiHash),
            ("system_language_code", "ru"),
            ("device_model", device.Model),
            ("system_version", device.System),
            ("application_version", device.AppVersion)).ConfigureAwait(false);
    }

    private string FilesDirectory => Path.Combine(directory, "files");

    /// <summary>Скачивает небольшой файл целиком. Копия, которую оставила себе библиотека, тут же стирается.</summary>
    public async Task<byte[]> Download(int fileId)
    {
        lock (cache) downloading++;
        try
        {
            var file = await td.Call("downloadFile",
                ("file_id", fileId), ("priority", 1), ("offset", 0), ("limit", 0), ("synchronous", true)).ConfigureAwait(false);
            if (file.Obj("local") is not { } local || !local.Bool("is_downloading_completed")) throw new TdError(0, "Файл не скачался");
            var content = await File.ReadAllBytesAsync(local.Str("path")).ConfigureAwait(false);
            await td.Call("deleteFile", ("file_id", fileId)).ConfigureAwait(false);
            return content;
        }
        finally
        {
            lock (cache) downloading--;
        }
    }

    /// <summary>
    /// Стирает рабочую папку TDLib: там мог остаться след отправленной картинки. Вызывать, только когда
    /// отправлять больше нечего. Если прямо сейчас что-то скачивается, папка подождёт до следующего раза.
    /// </summary>
    public void EraseCache()
    {
        lock (cache)
        {
            if (downloading > 0) return;
            try
            {
                if (!Directory.Exists(FilesDirectory)) return;
                foreach (var file in Directory.EnumerateFiles(FilesDirectory, "*", SearchOption.AllDirectories)) File.Delete(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Файл ещё занят библиотекой, сотрём в следующий раз.
            }
        }
    }

    private async Task OnReady()
    {
        try
        {
            var me = await td.Call("getMe").ConfigureAwait(false);
            State.Value = new SignIn.Ready($"{me.Str("first_name")} {me.Str("last_name")}".Trim(), me.Bool("is_premium"));
        }
        catch (TdError)
        {
            // Вход выполнен, просто имя сейчас не узнать.
            State.Value = new SignIn.Ready("", Premium: false);
        }
    }
}
