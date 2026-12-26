using System.Collections.Concurrent;
using TopicShelf.Files;
using TopicShelf.Media;
using TopicShelf.Storage;
using TopicShelf.Telegram;

namespace TopicShelf.Work;

/// <summary>Чем программа занята.</summary>
public enum Phase
{
    Starting,

    /// <summary>Нужен вход в Telegram.</summary>
    SignedOut,

    /// <summary>Не выбрана ни одна группа.</summary>
    NoGroups,

    /// <summary>Главной папки нет на месте.</summary>
    NoRoot,

    Paused,
    Offline,

    /// <summary>Telegram попросил подождать.</summary>
    Busy,

    Working,

    /// <summary>Всё загружено.</summary>
    Idle,

    /// <summary>Не получается вести память о загруженном: нет места или доступа к диску.</summary>
    Broken,
}

/// <summary>Что показать в окне прямо сейчас.</summary>
public sealed record ConveyorView
{
    public Phase Phase { get; init; }

    /// <summary>Файл, который сейчас в работе.</summary>
    public FileItem? Item { get; init; }

    public long Done { get; init; }
    public double Speed { get; init; }
    public DateTimeOffset BusyUntil { get; init; }
    public string Error { get; init; } = "";

    /// <summary>Сколько уже загружено с тех пор, как очередь в последний раз была пуста.</summary>
    public int RunFiles { get; init; }

    public long RunBytes { get; init; }
}

/// <summary>
/// Берёт файлы из папок, отправляет их в Telegram и стирает с компьютера.
///
/// Порядок всегда один: записать намерение на диск, отправить, дождаться подтверждения Telegram,
/// записать его на диск и только потом стереть файл. Где бы программа ни оборвалась, по записям
/// видно, что осталось сделать, поэтому файл не пропадёт и не уйдёт дважды.
/// </summary>
public sealed class Conveyor(
    OptionsStore options, Account account, Librarian librarian, Board board, Ledger ledger,
    IPostman postman, IMediaReader media, Thumbs thumbs, AppPaths paths, TimeProvider time)
{
    /// <summary>Пределы Telegram: 4000 частей по 512 КБ, с подпиской Premium вдвое больше.</summary>
    public const long PlainLimit = 4000L * 512 * 1024;

    public const long PremiumLimit = 2 * PlainLimit;

    private static readonly TimeSpan BlockedTime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan NetworkPause = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan[] EraseRetries =
        [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15)];

    private readonly SpeedMeter speed = new(time);
    private readonly ConcurrentDictionary<long, DateTimeOffset> quietGroups = new();

    /// <summary>Оборванные отправки, о которых Telegram не ответил по существу, и когда спросить о них снова.</summary>
    private readonly Dictionary<string, DateTimeOffset> doubts = [];

    private readonly Bell bell = new(time);
    private readonly Lock gate = new();
    private ConveyorView view = new();
    private CancellationTokenSource? current;
    private DateTimeOffset busyUntil;
    private bool cacheDirty = true;

    /// <summary>Очередь опустела после работы. Параметр — сколько файлов загружено.</summary>
    public event Action<int>? Finished;

    public ConveyorView View
    {
        get
        {
            lock (gate) return view with { Speed = view.Phase == Phase.Working ? speed.BytesPerSecond : 0 };
        }
    }

    /// <summary>Работает, пока программу не закроют.</summary>
    public async Task Run(CancellationToken stop)
    {
        EraseCovers();
        while (!stop.IsCancellationRequested)
        {
            var pause = TimeSpan.FromSeconds(1);
            try
            {
                if (await Step(stop).ConfigureAwait(false)) continue;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (TdError e)
            {
                // Telegram не ответил на вспомогательный вопрос. Подождём и спросим снова.
                if (!Refusal.IsConnection(e)) ErrorLog.Write("Очередь", e);
                Release();
                pause = NetworkPause;
            }
            catch (Exception e)
            {
                // Чаще всего это диск: нет места или доступа. Что бы ни случилось, очередь не должна встать навсегда,
                // а записи на диске не дадут отправить файл дважды.
                ErrorLog.Write("Очередь", e);
                Release();
                Show(Phase.Broken, error: e.Message);
                pause = NetworkPause;
            }
            await bell.Wait(pause, stop).ConfigureAwait(false);
        }
    }

    public void Pause()
    {
        options.Update(known => known with { Paused = true });
        lock (gate) current?.Cancel();
    }

    public void Resume()
    {
        options.Update(known => known with { Paused = false });
        Wake();
    }

    /// <summary>Не ждать, а сразу посмотреть, что изменилось.</summary>
    public void Wake() => bell.Ring();

    /// <summary>Попробовать снова то, что не получилось.</summary>
    public void Retry(Func<FileItem, bool> which)
    {
        board.ChangeAll(
            item => !item.InHands && item.State is not (FileState.Settling or FileState.NoShelf) && which(item),
            item => item.State == FileState.Erasing
                ? item with { NotBefore = default }
                : item with { State = item.Issue == FolderIssue.None ? FileState.Waiting : FileState.NoShelf, NotBefore = default, Refusal = null, Plain = false, Attempts = 0 });
        Wake();
    }

    /// <summary>Загрузить файл, хотя такой же уже есть в категории.</summary>
    public void Force(string path)
    {
        board.Change(path, item => item.State == FileState.Duplicate ? item with { State = FileState.Waiting, Force = true, DeliveryId = null } : item);
        Wake();
    }

    /// <summary>
    /// Стирает с компьютера повтор. Сначала проверяет, что прежний файл всё ещё в группе и что содержимое
    /// совпадает. Ложь, если проверка не прошла: тогда файл остаётся и вернётся в очередь.
    /// </summary>
    public async Task<bool> EraseDuplicate(string path)
    {
        if (!board.Items.TryGetValue(path, out var item) || item.State != FileState.Duplicate) return false;
        if (ledger.All.FirstOrDefault(known => known.Id == item.DeliveryId) is not { IsInGroup: true } twin
            // Фото загрузили сжатым, а теперь пользователь выбрал отправлять без сжатия: точной копии в группе нет.
            || twin.Kind == ParcelKind.Photo && options.Current.Photos == PhotoMode.AsFile
            || !await postman.Confirm(twin.ChatId, twin.TopicId, twin.MessageId).ConfigureAwait(false))
        {
            board.Change(path, known => known with { State = FileState.Waiting, DeliveryId = null });
            return false;
        }
        FileStamp stamp;
        using (var guard = FileGuard.TryOpen(path))
        {
            if (guard is null || await guard.Hash().ConfigureAwait(false) != twin.Hash) return false;
            stamp = guard.Stamp;
        }
        if (Eraser.Erase(path, stamp, options.Current.Erase == EraseMode.ToBin) is not (EraseResult.Done or EraseResult.AlreadyGone)) return false;
        board.Remove(path);
        return true;
    }

    /// <summary>Делает одно дело. Ложь — делать пока нечего.</summary>
    internal async Task<bool> Step(CancellationToken stop)
    {
        var settings = options.Current;
        var now = time.GetUtcNow();
        if (account.State.Value is not SignIn.Ready me) return Show(account.State.Value is SignIn.Loading ? Phase.Starting : Phase.SignedOut);
        if (settings.Groups.IsEmpty) return Show(Phase.NoGroups);
        if (!Directory.Exists(settings.Root)) return Show(Phase.NoRoot);
        if (settings.Paused) return Show(Phase.Paused);

        if (!account.Online.Value) return Show(Phase.Offline);
        if (board.NextToErase() is { } ready)
        {
            await EraseAgain(ready, stop).ConfigureAwait(false);
            return true;
        }
        if (await ResolveInterrupted(now).ConfigureAwait(false)) return true;
        if (busyUntil > now) return Show(Phase.Busy, until: busyUntil);

        if (board.Next(item => !IsQuiet(item.Shelf!.ChatId, now) && !IsInDoubt(item.Path)) is not { } next)
        {
            // Ждут только файлы для групп, где владелец ограничил частоту сообщений.
            if (board.Next(item => IsQuiet(item.Shelf!.ChatId, now)) is { } slow) return Show(Phase.Busy, until: quietGroups.GetValueOrDefault(slow.Shelf!.ChatId));
            FinishRun();
            return Show(Phase.Idle);
        }
        await Deliver(next, me.Premium, stop).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Отправки, которые оборвались вместе с программой или связью. Прежде чем отправлять снова,
    /// смотрим в самой группе, не дошёл ли файл в прошлый раз.
    /// </summary>
    private async Task<bool> ResolveInterrupted(DateTimeOffset now)
    {
        if (ledger.Unfinished.FirstOrDefault(item => doubts.GetValueOrDefault(item.Id) <= now) is not { } delivery) return false;
        // В каждой группе сообщения нумеруются сами по себе, поэтому чужие номера сюда попасть не должны.
        var known = ledger.All.Where(item => item.ChatId == delivery.ChatId && item.MessageId != 0).Select(item => item.MessageId).ToHashSet();
        SendResult.Sent? message;
        try
        {
            message = await postman.Find(delivery, known).ConfigureAwait(false);
        }
        catch (TdError e) when (Refusal.Of(e).Reason is RefusalReason.NoGroup or RefusalReason.NoTopic)
        {
            // Группы или категории больше нет, значит, и файла там нет.
            message = null;
        }
        catch (TdError e) when (!Refusal.IsConnection(e))
        {
            // Это не ответ «файла нет». Отправить его снова — значит рискнуть второй копией, поэтому спросим позже.
            ErrorLog.Write("Поиск отправленного", e);
            var refusal = Refusal.Of(e);
            doubts[delivery.Id] = now + (refusal.RetryAfter > TimeSpan.Zero ? refusal.RetryAfter : BlockedTime);
            return true;
        }
        doubts.Remove(delivery.Id);
        if (message is null)
        {
            ledger.Drop(delivery.Id);
            return true;
        }
        if (IsForeign(message, delivery))
        {
            ledger.Differ(delivery.Id, message.MessageId);
            return true;
        }
        ledger.Sent(delivery.Id, message.MessageId, message.Copy);
        board.Change(delivery.Path, item => item.Size == delivery.Stamp.Size && item.Changed == delivery.Stamp.Changed
            ? item with { State = FileState.Erasing, DeliveryId = delivery.Id, NotBefore = default } : item);
        return true;
    }

    private async Task Deliver(FileItem item, bool premium, CancellationToken stop)
    {
        using var hold = CancellationTokenSource.CreateLinkedTokenSource(stop);
        lock (gate) current = hold;
        try
        {
            if (options.Current.Paused) return;
            if (!options.Current.Groups.Any(group => group.ChatId == item.Shelf!.ChatId && group.Approved))
            {
                // Группу убрали из программы, пока файл стоял в очереди. Что с ним делать, решит обход папок.
                board.Remove(item.Path);
                return;
            }
            if (Unfit(item, premium) is { } unfit)
            {
                board.Change(item.Path, known => known with { State = unfit });
                return;
            }
            using var guard = FileGuard.TryOpen(item.Path);
            if (guard is null)
            {
                if (!File.Exists(item.Path)) board.Remove(item.Path);
                else Settle(item.Path, guard, pause: TimeSpan.FromSeconds(5));
                return;
            }
            if (guard.Stamp.Size != item.Size || guard.Stamp.Changed != item.Changed)
            {
                Settle(item.Path, guard, pause: default);
                return;
            }
            await DeliverLocked(item, guard, hold.Token, stop).ConfigureAwait(false);
        }
        finally
        {
            lock (gate) current = null;
        }
    }

    /// <summary>Файл заперт: до конца этого метода его никто не изменит.</summary>
    private async Task DeliverLocked(FileItem item, FileGuard guard, CancellationToken hold, CancellationToken stop)
    {
        var shelf = item.Shelf!;
        item = board.Change(item.Path, known => known with { State = FileState.Checking }) ?? item;
        Begin(item);
        string hash;
        try
        {
            hash = await guard.Hash(Progress, hold).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Return(item.Path);
            return;
        }
        if (ledger.WouldBeMistaken(item.Path, item.Changed, hash))
        {
            // Чтобы библиотека не приняла этот файл за прежний, чуть сдвигаем время его изменения.
            File.SetLastWriteTimeUtc(item.Path, item.Changed.AddSeconds(2));
            Settle(item.Path, null, pause: default);
            return;
        }
        if (ledger.Unfinished.Any(other => other.ChatId == shelf.ChatId && other.TopicId == shelf.TopicId && other.Hash == hash))
        {
            // Этот же файл под другим именем уже отправлялся, и чем всё кончилось, пока неизвестно.
            Return(item.Path, NetworkPause);
            return;
        }
        if (!item.Force)
        {
            if (ledger.HasSpoiled(shelf.ChatId, shelf.TopicId, hash))
            {
                board.Change(item.Path, known => known with { State = FileState.Mismatch });
                return;
            }
            Delivery? twin;
            try
            {
                twin = await FindTwin(shelf, hash).ConfigureAwait(false);
            }
            catch (TdError e)
            {
                Handle(Refusal.Of(e), item, shelf, null);
                return;
            }
            if (twin is not null)
            {
                board.Change(item.Path, known => known with { State = FileState.Duplicate, DeliveryId = twin.Id });
                return;
            }
        }

        var about = item.Plain
            ? new MediaInfo { Kind = ParcelKind.Document, Path = item.Path }
            : await media.Read(item.Path, options.Current.Photos, paths.Covers).ConfigureAwait(false);
        if (hold.IsCancellationRequested)
        {
            Return(item.Path);
            return;
        }
        var delivery = ledger.Begin(new Delivery
        {
            Id = Guid.NewGuid().ToString("n"), ChatId = shelf.ChatId, TopicId = shelf.TopicId,
            Path = item.Path, Stamp = guard.Stamp, Hash = hash,
            Kind = about.Kind, Width = about.Width, Height = about.Height, Seconds = about.Seconds,
            Group = shelf.Group, Category = shelf.Category, Begun = account.ServerNow,
        });
        item = board.Change(item.Path, known => known with { State = FileState.Sending, DeliveryId = delivery.Id }) ?? item;
        Begin(item);
        cacheDirty = true;
        SendResult result;
        try
        {
            if (about.Cover is { } cover) thumbs.Keep(delivery.Id, cover.Path);
            result = await postman.Send(Pack(item, shelf, about), new SendWatcher(Progress, () => ledger.Drop(delivery.Id)), hold).ConfigureAwait(false);
        }
        finally
        {
            EraseCovers();
        }
        if (result is SendResult.Stopped or SendResult.Refused { Refusal.Reason: not RefusalReason.Network }) thumbs.Forget(delivery.Id);
        switch (result)
        {
            case SendResult.Sent sent when IsForeign(sent, delivery):
                // Такого быть не должно, но рисковать единственной копией нельзя.
                ledger.Differ(delivery.Id, sent.MessageId);
                board.Change(item.Path, known => known with { State = FileState.Mismatch });
                break;
            case SendResult.Sent sent:
                ledger.Sent(delivery.Id, sent.MessageId, sent.Copy);
                Count(item.Size);
                board.Change(item.Path, known => known with { State = FileState.Erasing });
                guard.Dispose();
                Erase(item.Path, delivery);
                break;
            case SendResult.Stopped:
                // Запись о начатой отправке уже вычеркнута, см. SendWatcher.
                Return(item.Path, stop.IsCancellationRequested || options.Current.Paused ? default : NetworkPause);
                break;
            case SendResult.Unknown:
                // Запись о начатой отправке остаётся: по ней ResolveInterrupted проверит группу.
                Return(item.Path);
                break;
            case SendResult.Refused refused:
                Handle(refused.Refusal, item, shelf, delivery);
                break;
        }
    }

    /// <summary>
    /// Telegram хранит не то, что лежит на диске: другой размер или файл, который уже отправляли с другим
    /// содержимым. Сжатое фото не сравнить, его пользователь сам выбрал сжимать.
    /// </summary>
    private bool IsForeign(SendResult.Sent sent, Delivery delivery) => delivery.Kind != ParcelKind.Photo
        && (sent.StoredSize != delivery.Stamp.Size || sent.Copy.Length > 0 && ledger.All.Any(other => other.Copy == sent.Copy && other.Hash != delivery.Hash));

    private sealed class SendWatcher(Action<long> progress, Action givingUp) : ISendWatcher
    {
        public void Progress(long done) => progress(done);

        public void GivingUp() => givingUp();
    }

    /// <param name="refusal">Отказ Telegram.</param>
    /// <param name="item">Файл.</param>
    /// <param name="shelf">Куда его отправляли.</param>
    /// <param name="delivery">Начатая отправка. Null, если до неё не дошло.</param>
    private void Handle(Refusal refusal, FileItem item, Shelf shelf, Delivery? delivery)
    {
        var now = time.GetUtcNow();
        if (refusal.Reason == RefusalReason.Network)
        {
            // Ответ мог потеряться по дороге, а файл — дойти. Запись оставляем, группу проверит ResolveInterrupted.
            Return(item.Path, NetworkPause);
            return;
        }
        if (delivery is not null) ledger.Drop(delivery.Id);
        switch (refusal.Reason)
        {
            case RefusalReason.Busy:
                var until = now + (refusal.RetryAfter > TimeSpan.Zero ? refusal.RetryAfter : TimeSpan.FromMinutes(1));
                if (librarian.StateOf(shelf.ChatId).Info is { SlowMode: true }) quietGroups[shelf.ChatId] = until;
                else busyUntil = until;
                Return(item.Path);
                break;
            case RefusalReason.SignedOut:
                Return(item.Path);
                break;
            case RefusalReason.Rejected when delivery is { Kind: not ParcelKind.Document }:
                board.Change(item.Path, known => known with { State = FileState.Waiting, Plain = true });
                break;
            case RefusalReason.Rejected:
                board.Change(item.Path, known => known with { State = FileState.Refused, Refusal = refusal });
                break;
            default:
                librarian.MarkStale(shelf.ChatId);
                board.Change(item.Path, known => known with { State = FileState.Blocked, Refusal = refusal, NotBefore = now + BlockedTime });
                break;
        }
    }

    /// <summary>Такой же файл, который уже лежит в этой категории. Если его там удалили, повтором он не считается.</summary>
    private async Task<Delivery?> FindTwin(Shelf shelf, string hash)
    {
        foreach (var twin in ledger.Twins(shelf.ChatId, shelf.TopicId, hash, compressed: options.Current.Photos == PhotoMode.AsPhoto))
        {
            if (await postman.Exists(twin.ChatId, twin.MessageId).ConfigureAwait(false)) return twin;
            ledger.Forget(twin.Id);
        }
        return null;
    }

    /// <summary>
    /// Стирает файл, который остался на диске после отправки: его держала другая программа или эта закрылась.
    /// Всё это время он был без присмотра, поэтому сверяем содержимое целиком.
    /// </summary>
    private async Task EraseAgain(FileItem item, CancellationToken stop)
    {
        if (ledger.All.FirstOrDefault(known => known.Id == item.DeliveryId) is not { State: DeliveryState.Sent } delivery)
        {
            Settle(item.Path, null, default);
            return;
        }
        try
        {
            if (!await postman.Confirm(delivery.ChatId, delivery.TopicId, delivery.MessageId).ConfigureAwait(false))
            {
                // Пока файл ждал, сообщение удалили из группы. Единственная копия теперь здесь, стирать её нельзя.
                ledger.Forget(delivery.Id);
                thumbs.Forget(delivery.Id);
                Settle(item.Path, null, default);
                return;
            }
        }
        catch (TdError e) when (!Refusal.IsConnection(e))
        {
            EraseLater(item.Path, Refusal.Of(e));
            return;
        }
        using (var guard = FileGuard.TryOpen(item.Path))
        {
            if (guard is null && File.Exists(item.Path))
            {
                EraseLater(item.Path);
                return;
            }
            if (guard is not null && (guard.Stamp != delivery.Stamp || await guard.Hash(null, stop).ConfigureAwait(false) != delivery.Hash))
            {
                // Здесь уже другой файл с тем же именем. Он пойдёт в очередь как новый.
                ledger.Finish(delivery.Id);
                Settle(item.Path, guard, default);
                return;
            }
        }
        Erase(item.Path, delivery);
    }

    private void Erase(string path, Delivery delivery)
    {
        switch (Eraser.Erase(path, delivery.Stamp, options.Current.Erase == EraseMode.ToBin))
        {
            case EraseResult.Done or EraseResult.AlreadyGone:
                ledger.Finish(delivery.Id);
                board.Remove(path);
                break;
            case EraseResult.Different:
                ledger.Finish(delivery.Id);
                Settle(path, null, default);
                break;
            case EraseResult.Refused:
                EraseLater(path);
                break;
        }
    }

    /// <param name="path">Файл.</param>
    /// <param name="refusal">Почему не удалось убедиться, что файл в группе. Null, если его просто держит другая программа.</param>
    private void EraseLater(string path, Refusal? refusal = null) => board.Change(path, known => known with
    {
        State = FileState.Erasing,
        Refusal = refusal,
        Attempts = known.Attempts + 1,
        NotBefore = time.GetUtcNow() + EraseRetries[Math.Min(known.Attempts, EraseRetries.Length - 1)],
    });

    private Parcel Pack(FileItem item, Shelf shelf, MediaInfo about) => new()
    {
        ChatId = shelf.ChatId, TopicId = shelf.TopicId, Path = about.Path,
        Size = about.Path == item.Path ? item.Size : new FileInfo(about.Path).Length,
        Kind = about.Kind, Width = about.Width, Height = about.Height, Seconds = about.Seconds,
        Title = about.Title, Performer = about.Performer, Cover = about.Cover,
        // У документов и музыки имя видно и так.
        Caption = options.Current.Captions && about.Kind is ParcelKind.Video or ParcelKind.Photo ? CaptionOf(item) : "",
    };

    /// <summary>Имя файла, а перед ним вложенная папка: после удаления узнать её будет уже негде.</summary>
    private static string CaptionOf(FileItem item)
    {
        var name = Path.GetFileNameWithoutExtension(item.Path);
        return item.Inner.Length == 0 ? name : $"{item.Inner.Replace('\\', '/')} / {name}";
    }

    private static FileState? Unfit(FileItem item, bool premium) => item switch
    {
        _ when Path.GetExtension(item.Path).ToLowerInvariant() is ".lnk" or ".url" => FileState.Shortcut,
        { Size: 0 } => FileState.Empty,
        _ when item.Size > (premium ? PremiumLimit : PlainLimit) => FileState.TooBig,
        _ => null,
    };

    /// <summary>Файл ещё меняется: начинаем ждать заново.</summary>
    private void Settle(string path, FileGuard? guard, TimeSpan pause)
    {
        var now = time.GetUtcNow();
        board.Change(path, known => known with
        {
            State = FileState.Settling, Seen = now, NotBefore = now + pause, DeliveryId = null, Attempts = 0,
            Size = guard?.Stamp.Size ?? known.Size, Changed = guard?.Stamp.Changed ?? known.Changed,
        });
    }

    private void Return(string path, TimeSpan pause = default)
    {
        var after = pause == default ? default : time.GetUtcNow() + pause;
        board.Change(path, known => known with { State = FileState.Waiting, DeliveryId = null, NotBefore = after });
    }

    /// <summary>После сбоя ни один файл не должен остаться «в работе»: его некому доделать.</summary>
    private void Release() => board.ChangeAll(item => item.InHands, item => item with { State = FileState.Waiting, DeliveryId = null });

    /// <summary>Файл уже отправлялся, и неизвестно, дошёл ли. Пока не выяснится, трогать его нельзя.</summary>
    private bool IsInDoubt(string path) => doubts.Count > 0 && ledger.Unfinished.Any(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase));

    private bool IsQuiet(long chatId, DateTimeOffset now) => quietGroups.TryGetValue(chatId, out var until) && until > now;

    private void Begin(FileItem item)
    {
        speed.Reset();
        speed.Add(0);
        lock (gate) view = view with { Phase = Phase.Working, Item = item, Done = 0, Error = "" };
    }

    private void Progress(long done)
    {
        // Продолжение с середины — это не скорость: считаем от места, где остановились.
        lock (gate)
        {
            if (view.Done == 0 && done > 0) speed.Reset();
            view = view with { Done = done };
        }
        speed.Add(done);
    }

    private void Count(long size)
    {
        lock (gate) view = view with { RunFiles = view.RunFiles + 1, RunBytes = view.RunBytes + size };
    }

    private void FinishRun()
    {
        int files;
        lock (gate)
        {
            files = view.RunFiles;
            view = view with { RunFiles = 0, RunBytes = 0 };
        }
        if (cacheDirty)
        {
            cacheDirty = false;
            account.EraseCache();
        }
        if (files > 0) Finished?.Invoke(files);
    }

    private bool Show(Phase phase, DateTimeOffset until = default, string error = "")
    {
        lock (gate) view = view with { Phase = phase, Item = null, Done = 0, BusyUntil = until, Error = error };
        return false;
    }

    private void EraseCovers()
    {
        try
        {
            if (Directory.Exists(paths.Covers)) Directory.Delete(paths.Covers, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Картинку ещё держит библиотека. Сотрётся вместе со следующей.
        }
    }
}
