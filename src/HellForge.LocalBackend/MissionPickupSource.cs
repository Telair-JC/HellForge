using HellForge.Core;

namespace HellForge.LocalBackend;

// The pile amounts a pickup pays (backend --mission-pickups <file>). The file is read again once its write time changes, so a
// hand edit of it counts without a restart.
public sealed class MissionPickupSource(string? path, Action<string> log)
{
    readonly object gate = new();
    MissionPickupTable table = new();
    DateTime stamp = DateTime.MinValue;
    bool loaded;

    public MissionPickupTable Current
    {
        get
        {
            lock (gate)
            {
                var now = path != null && File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
                if (loaded && now == stamp) return table;
                (loaded, stamp) = (true, now);
                table = MissionPickupTable.Load(path, log);
                if (path != null && now != DateTime.MinValue) log(table.IsDefault ? "Mission pickups: the defaults." : "Mission pickups: the player's changes are in use.");
                return table;
            }
        }
    }

    // A pile this machine paid, for the pickups log.
    public void Note(string message) => log(message);
}
