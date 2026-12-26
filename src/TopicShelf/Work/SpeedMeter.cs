namespace TopicShelf.Work;

/// <summary>Скорость отправки по последним секундам: без скачков, но и без вранья о том, что было давно.</summary>
public sealed class SpeedMeter(TimeProvider time)
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(12);

    private readonly Lock gate = new();
    private readonly Queue<(DateTimeOffset At, long Done)> points = new();

    public void Reset()
    {
        lock (gate) points.Clear();
    }

    public void Add(long done)
    {
        lock (gate)
        {
            var now = time.GetUtcNow();
            points.Enqueue((now, done));
            while (points.Count > 2 && now - points.Peek().At > Window) points.Dequeue();
        }
    }

    /// <summary>Байт в секунду. Ноль, если отправка стоит или только началась.</summary>
    public double BytesPerSecond
    {
        get
        {
            lock (gate)
            {
                if (points.Count < 2) return 0;
                var first = points.Peek();
                var span = (time.GetUtcNow() - first.At).TotalSeconds;
                return span < 0.5 ? 0 : Math.Max(0, points.Last().Done - first.Done) / span;
            }
        }
    }
}
