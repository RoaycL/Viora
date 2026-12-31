using System;
using System.Threading.Tasks;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

/// <summary>One detail view. Buttons preview intent, but only confirmed writes change the item.</summary>
internal sealed class DetailMarks
{
    internal sealed class Field
    {
        public bool? Pending { get; private set; }
        public int Revision { get; private set; }

        // Serialize rapid reversals of the same flag. Favorite and played may finish independently.
        public async Task Set(bool value, Func<bool> current, Func<bool, Task> send, Action<bool> commit, Action render)
        {
            var running = Pending.HasValue;
            Pending = value;
            if (running) { render(); return; }
            try
            {
                render();
                while (Pending is bool wanted && current())
                {
                    try { await send(wanted); }
                    catch (Exception e) when (e is not OutOfMemoryException && Pending != wanted)
                    {
                        // Even if the previous reply timed out, send the user's latest intent.
                        continue;
                    }
                    if (!current()) return;
                    Revision++;
                    commit(wanted);
                    if (Pending == wanted) return;
                }
            }
            finally
            {
                Pending = null;
                render();
            }
        }
    }

    public Field Favorite { get; } = new();
    public Field Played { get; } = new();
    public (int Favorite, int Played) Revision => (Favorite.Revision, Played.Revision);

    // A detail fetch started before a successful write may still carry the old flags.
    public UserData? Merge((int Favorite, int Played) started, UserData? current, UserData? fresh)
    {
        if (started == Revision || current is null) return fresh;
        var data = fresh ?? new UserData(0, false, false);
        if (started.Favorite != Favorite.Revision) data = data with { Favorite = current.Favorite };
        if (started.Played != Played.Revision) data = data with { Played = current.Played, PositionMs = current.PositionMs };
        return data;
    }

    public UserData Apply(Field field, UserData? current, bool value)
    {
        var data = current ?? new UserData(0, false, false);
        return field == Favorite ? data with { Favorite = value } : data with { Played = value, PositionMs = 0 };
    }
}
