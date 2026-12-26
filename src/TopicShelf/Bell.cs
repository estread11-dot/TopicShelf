namespace TopicShelf;

/// <summary>Звонок: будит того, кто ждёт. Если позвонили раньше, чем начали ждать, звонок не пропадёт.</summary>
public sealed class Bell(TimeProvider time)
{
    private TaskCompletionSource ringing = Quiet();

    public void Ring() => Volatile.Read(ref ringing).TrySetResult();

    /// <summary>Ждёт звонка, но не дольше <paramref name="patience"/>. Правда, если позвонили.</summary>
    public async Task<bool> Wait(TimeSpan patience, CancellationToken stop)
    {
        var current = Volatile.Read(ref ringing);
        using var enough = CancellationTokenSource.CreateLinkedTokenSource(stop);
        await Task.WhenAny(current.Task, Task.Delay(patience, time, enough.Token)).ConfigureAwait(false);
        await enough.CancelAsync().ConfigureAwait(false);
        if (!current.Task.IsCompleted) return false;
        Interlocked.CompareExchange(ref ringing, Quiet(), current);
        return true;
    }

    private static TaskCompletionSource Quiet() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
