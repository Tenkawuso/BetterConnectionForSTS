#if BC_M5_LOBBY
using System.Security.Cryptography;
using System.Text.Json;

namespace BetterConnection.M5Relay;

// The catalog serializes reads and writes. Store only recovery proof hashes;
// the M4 checkpoint and its seat credentials remain with the game peers.
internal sealed record SavedRelaySeat(ulong Peer, byte[] Proof);

internal sealed class RelaySeatStore(string directory, Guid run)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);
    private const string Pattern = "*.relay-seats";
    private readonly string _path = Path.Combine(directory, run.ToString("N") + ".relay-seats");

    public bool IsExpired(DateTimeOffset now) =>
        File.Exists(_path) && File.GetLastWriteTimeUtc(_path) <= now.UtcDateTime - Lifetime;

    public SavedRelaySeat[] Read(DateTimeOffset now)
    {
        if (!File.Exists(_path) || IsExpired(now)) return [];
        try
        {
            if (new FileInfo(_path).Length > 4096) return [];
            var seats = JsonSerializer.Deserialize<SavedRelaySeat[]>(File.ReadAllBytes(_path));
            return seats is { Length: <= LobbyProtocol.MaxCapacity - 1 } &&
                seats.All(seat => seat is { Peer: >= 2, Proof.Length: 32 }) &&
                seats.Select(seat => seat.Peer).Distinct().Count() == seats.Length ? seats : [];
        }
        catch (JsonException) { return []; }
    }

    public void Save(IEnumerable<SavedRelaySeat> seats) =>
        PrivateLobbyIdentity.WritePrivate(_path, JsonSerializer.SerializeToUtf8Bytes(seats), File.Exists(_path));

    public bool TrySave(IEnumerable<SavedRelaySeat> seats)
    {
        try { Save(seats); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public void KeepAlive(DateTimeOffset now)
    {
        try
        {
            if (!File.Exists(_path)) return;
            var stamp = File.GetLastWriteTimeUtc(_path);
            if (stamp > now.UtcDateTime - Lifetime && stamp < now.UtcDateTime.AddHours(-1))
                File.SetLastWriteTimeUtc(_path, now.UtcDateTime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Storage maintenance must not interrupt the room's live lease.
        }
    }

    public static bool Matches(SavedRelaySeat seat, byte[] proof) =>
        CryptographicOperations.FixedTimeEquals(seat.Proof, proof);

    public static void Prune(string directory, DateTimeOffset now, Func<Guid, bool> isActive)
    {
        foreach (string path in Directory.EnumerateFiles(directory, Pattern))
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out Guid run) &&
                !isActive(run) && File.GetLastWriteTimeUtc(path) <= now.UtcDateTime - Lifetime)
                File.Delete(path);
    }
}
#endif
