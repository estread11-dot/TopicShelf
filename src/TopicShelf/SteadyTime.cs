namespace TopicShelf;

/// <summary>
/// Часы для пауз и очереди. Начинают с настоящего времени, а дальше идут сами: если на компьютере переведут
/// часы, программа не заснёт на несколько часов и не примет новый файл за давно лежащий.
/// </summary>
public sealed class SteadyTime(TimeProvider time) : TimeProvider
{
    private readonly DateTimeOffset origin = time.GetUtcNow();
    private readonly long start = time.GetTimestamp();

    public override long TimestampFrequency => time.TimestampFrequency;
    public override long GetTimestamp() => time.GetTimestamp();
    public override DateTimeOffset GetUtcNow() => origin + time.GetElapsedTime(start);
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => time.CreateTimer(callback, state, dueTime, period);
}
