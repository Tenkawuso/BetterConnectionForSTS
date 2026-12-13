#if BC_M5_LOBBY
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;

namespace BetterConnection.M5Relay;

// The directory holds its catalog lock during all operations on a room.
internal sealed class MultiLobbyRoom
{
    private sealed class Seat(RelayTicket route)
    {
        public RelayTicket Route = route;
        public Reservation? Guest;
    }

    private sealed record Reservation(SavedRelaySeat Seat, DateTimeOffset Until)
    {
        public bool Confirmed;
        public bool ProofExpired;
    }

    private static readonly TimeSpan ReservationWindow = TimeSpan.FromSeconds(20);
    private readonly RelayServer _relay;
    private readonly RelaySeatStore? _store;
    private readonly List<Seat> _seats = [];
    private bool _inRun;
    private bool _pendingRosterSave;

    public MultiLobbyRoom(RelayServer relay, int capacity, RelaySeatStore? store, SavedRelaySeat[]? restored, bool inRun)
    {
        _relay = relay;
        _store = store;
        _inRun = inRun;
        try
        {
            for (int i = 1; i < capacity; i++) _seats.Add(new Seat(relay.OpenManagedRoom().Host));
            if (restored != null)
            {
                for (int i = 0; i < restored.Length; i++)
                    _seats[i].Guest = new Reservation(restored[i], DateTimeOffset.MinValue) { Confirmed = true };
            }
        }
        catch (InvalidOperationException)
        {
            Close("directory-allocation-failed");
            throw;
        }
    }

    public int Capacity => _seats.Count + 1;
    public RelayTicket FirstRoute => _seats[0].Route;
    public RelayTicket[] Routes => _seats.Where(seat => _relay.IsRouteActive(seat.Route.Room)).Select(seat => seat.Route).ToArray();
    public bool AllClosed => _seats.All(seat => !_relay.IsRouteActive(seat.Route.Room));
    public bool HostsOnline => _seats.All(HostOnline);
    public bool AnyHostOnline => _seats.Any(HostOnline);
    public bool CanList => !_inRun;
    public int Available(DateTimeOffset now) => _seats.Count(seat => HostOnline(seat) && !IsReserved(seat, now));

    public string? Close(string reason)
    {
        string? result = null;
        foreach (var seat in _seats)
            if (_relay.CloseRoute(seat.Route.Room, reason) == reason) result = reason;
        return result;
    }

    public void Repair(Guid[] requested)
    {
        foreach (var seat in _seats)
        {
            Guid previous = seat.Route.Room;
            if (!requested.Contains(previous) && _relay.IsRouteActive(previous)) continue;

            // Replace only the failed host route, keeping its guest reservation.
            _relay.CloseRoute(previous, "directory-route-repaired");
            try { seat.Route = _relay.OpenManagedRoom().Host; }
            catch (InvalidOperationException)
            {
                // Report usable host tickets and retry this missing route on the next heartbeat.
            }
        }
    }

    public void Observe(ulong[] roster, bool inRun, DateTimeOffset now)
    {
        ExpireProofs(now);
        bool starting = inRun && !_inRun;
        _inRun |= inRun;
        foreach (var seat in _seats)
        {
            if (seat.Guest is not { } guest) continue;

            // Only the native host roster confirms a reservation. Started runs retain
            // their roster even when a seat disconnects.
            bool present = roster.Contains(guest.Seat.Peer);
            if (present)
                guest.Confirmed = true;
            else if (starting)
            {
                // Revoke even live pregame bridges absent from the first run roster.
                Revoke(seat);
                _pendingRosterSave = _store != null;
            }
            else if (!_inRun && (guest.Confirmed || !IsReserved(seat, now)))
                Release(seat);
        }
        // Persist the whole transition once. On a storage outage keep valid
        // players online, retry on heartbeat and never renew stale proofs.
        if (_pendingRosterSave)
        {
            _pendingRosterSave = !_store!.TrySave(MembersExcept(null));
            return;
        }
        _store?.KeepAlive(now);
    }

    public IResult Join(JoinRoom request, bool listed, DateTimeOffset now)
    {
        ExpireProofs(now);
        if (request.Recovery != null)
        {
            if (!LobbyCatalog.TryKey(request.Recovery, out var key)) return Results.NotFound();
            var proof = SHA256.HashData(key);
            var original = _seats.Find(seat => seat.Guest is { ProofExpired: false } guest && IsReserved(seat, now) &&
                (_store == null || guest.Seat.Peer == request.PeerId) && RelaySeatStore.Matches(guest.Seat, proof));
            if (original == null) return _store == null ? Results.NotFound() : Results.StatusCode(410);
            if (!HostOnline(original) || Issue(original, key) is not { } refreshed)
                return _store == null ? Results.NotFound() : Results.StatusCode(503);

            if (original.Guest is { Confirmed: false } pending)
                original.Guest = pending with { Until = now + ReservationWindow };
            return Results.Ok(refreshed);
        }

        if (request.PeerId is not >= 2) return Results.BadRequest();
        if (!listed || _inRun) return Results.StatusCode(409);

        foreach (var seat in _seats)
            if (seat.Guest != null && !IsReserved(seat, now)) Release(seat);

        if (_seats.Any(seat => seat.Guest?.Seat.Peer == request.PeerId)) return Results.StatusCode(409);
        var available = _seats.Find(seat => seat.Guest == null && HostOnline(seat));
        if (available == null) return Results.StatusCode(409);

        var recovery = RandomNumberGenerator.GetBytes(32);
        if (Issue(available, recovery) is not { } joined) return Results.NotFound();
        var member = new SavedRelaySeat(request.PeerId.Value, SHA256.HashData(recovery));
        if (_store?.TrySave(MembersExcept(available).Append(member)) == false)
            return Results.StatusCode(503);
        available.Guest = new Reservation(member, now + ReservationWindow);
        return Results.Ok(joined);
    }

    // A bridge may authenticate before native ENet finishes joining. Expire an
    // unconfirmed reservation only once that bridge is no longer live.
    private bool IsReserved(Seat seat, DateTimeOffset now) => seat.Guest is { } guest &&
        (guest.Confirmed || guest.Until > now || _relay.HasLivePeer(seat.Route.Room, Role.Guest));

    private bool HostOnline(Seat seat) => _relay.IsRouteActive(seat.Route.Room) && _relay.HasLivePeer(seat.Route.Room, Role.Host);

    private JoinedRoom? Issue(Seat seat, byte[] recovery)
    {
        try { return new JoinedRoom(_relay.ReplaceGuest(seat.Route.Room), Convert.ToHexString(recovery)); }
        catch (InvalidOperationException) { return null; }
    }

    private IEnumerable<SavedRelaySeat> MembersExcept(Seat? except) =>
        _seats.Where(seat => seat != except && seat.Guest is { ProofExpired: false }).Select(seat => seat.Guest!.Seat);

    private void ExpireProofs(DateTimeOffset now)
    {
        // A later save must not copy expired proofs back into a fresh record.
        if (_store?.IsExpired(now) != true) return;
        foreach (var seat in _seats)
            if (seat.Guest != null) seat.Guest.ProofExpired = true;
        _pendingRosterSave = false;
    }

    private void Release(Seat seat)
    {
        if (_store?.TrySave(MembersExcept(seat)) == false) return;
        Revoke(seat);
    }

    private void Revoke(Seat seat)
    {
        seat.Guest = null;
        try { _relay.ReplaceGuest(seat.Route.Room); }
        catch (InvalidOperationException) { }
    }
}
#endif
