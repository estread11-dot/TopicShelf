using System.Collections.ObjectModel;

namespace TopicShelf.Ui;

public static class Lists
{
    /// <summary>
    /// Приводит список на экране к нужному виду, трогая только то, что изменилось.
    /// Так ничего не мигает и прокрутка остаётся на месте.
    /// </summary>
    public static void Become<T>(this ObservableCollection<T> shown, IReadOnlyList<T> wanted)
    {
        var left = new HashSet<T>(wanted);
        for (var i = shown.Count - 1; i >= 0; i--)
            if (!left.Contains(shown[i])) shown.RemoveAt(i);
        for (var i = 0; i < wanted.Count; i++)
        {
            if (i < shown.Count && Equals(shown[i], wanted[i])) continue;
            var at = -1;
            for (var j = i + 1; j < shown.Count && at < 0; j++)
                if (Equals(shown[j], wanted[i])) at = j;
            if (at >= 0) shown.Move(at, i);
            else shown.Insert(i, wanted[i]);
        }
        while (shown.Count > wanted.Count) shown.RemoveAt(shown.Count - 1);
    }
}
