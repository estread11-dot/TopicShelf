namespace TopicShelf;

/// <summary>Значение, за которым можно следить и которого можно дождаться.</summary>
public sealed class Live<T>(T initial)
{
    private readonly Lock gate = new();
    private T value = initial;

    public event Action<T>? Changed;

    public T Value
    {
        get
        {
            lock (gate) return value;
        }
        set
        {
            lock (gate)
            {
                if (EqualityComparer<T>.Default.Equals(this.value, value)) return;
                this.value = value;
            }
            Changed?.Invoke(value);
        }
    }

    public async Task<T> When(Func<T, bool> ready, CancellationToken stop = default)
    {
        var found = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(T now)
        {
            if (ready(now)) found.TrySetResult(now);
        }

        Changed += Check;
        try
        {
            Check(Value);
            await using var _ = stop.Register(() => found.TrySetCanceled(stop));
            return await found.Task.ConfigureAwait(false);
        }
        finally
        {
            Changed -= Check;
        }
    }
}
