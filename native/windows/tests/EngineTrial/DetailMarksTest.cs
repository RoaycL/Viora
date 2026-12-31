using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;

internal static class DetailMarksTest
{
    public static async Task Run(Action<bool, string> check)
    {
        var marks = new DetailMarks();
        var item = new UserData(123000, false, false, 500);
        var revision = marks.Revision;
        bool sameAccount = true;
        Task Write(DetailMarks.Field field, bool value, Func<bool, Task> send) =>
            field.Set(value, () => sameAccount, send, v => item = marks.Apply(field, item, v), () => { });
        var late = new TaskCompletionSource();
        var favorite = Write(marks.Favorite, true, _ => late.Task);
        await Write(marks.Played, true, _ => Task.CompletedTask);
        late.SetException(new IOException());
        try { await favorite; throw new Exception("favorite error not surfaced"); }
        catch (IOException) { }
        check(item == new UserData(0, true, false, 500) && marks.Favorite.Pending is null,
            "failed favorite cannot undo a successful played mark or restore its old position");
        var fresh = marks.Merge(revision, item, new UserData(123000, false, true, 600));
        check(fresh == new UserData(0, true, true, 600),
            "stale detail fetch retains the confirmed mark and accepts unrelated server changes");

        var calls = new List<bool>();
        var first = new TaskCompletionSource();
        Task Send(bool value)
        {
            calls.Add(value);
            return calls.Count == 1 ? first.Task : Task.FromException(new IOException());
        }
        var turningOn = Write(marks.Favorite, true, Send);
        await Write(marks.Favorite, false, Send);
        check(calls.SequenceEqual([true]) && marks.Favorite.Pending == false,
            "quick reversal is visible while the previous write is still running");
        first.SetResult();
        try { await turningOn; throw new Exception("reverse write error not surfaced"); }
        catch (IOException) { }
        check(calls.SequenceEqual([true, false]) && item.Favorite && marks.Favorite.Pending is null,
            "a failed reversal falls back to the most recent confirmed value");

        calls.Clear();
        first = new TaskCompletionSource();
        var switching = Write(marks.Favorite, false, Send);
        await Write(marks.Favorite, true, Send);
        sameAccount = false;
        first.SetResult();
        await switching;
        check(calls.SequenceEqual([false]) && marks.Favorite.Pending is null && item.Favorite,
            "a queued reversal cannot be replayed against the next account on the server");
    }
}
