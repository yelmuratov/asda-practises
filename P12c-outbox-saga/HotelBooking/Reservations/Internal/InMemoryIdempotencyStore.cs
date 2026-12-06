namespace HotelBooking.Reservations.Internal;

// Keeps idempotency keys in a dictionary, as InMemoryReservationStore keeps reservations in a list.
// The tests use it; the real app uses PostgresIdempotencyStore.
public class InMemoryIdempotencyStore : IIdempotencyStore
{
    private record Entry(string RequestHash, string? ReservationId);

    private readonly Dictionary<string, Entry> _keys = [];

    // The dictionary is the whole table here, so checking and adding under one lock is this
    // store's version of the primary key: two claims of one key cannot both succeed.
    private readonly Lock _gate = new();

    public KeyClaim Claim(string key, string requestHash)
    {
        lock (_gate)
        {
            if (_keys.TryGetValue(key, out var stored))
                return new KeyClaim(false, stored.RequestHash, stored.ReservationId);
            _keys[key] = new Entry(requestHash, null);
            return new KeyClaim(true);
        }
    }

    public void Complete(string key, string reservationId)
    {
        lock (_gate) _keys[key] = _keys[key] with { ReservationId = reservationId };
    }

    // In PostgreSQL the rolled-back transaction removes the key as well; here it has to be explicit.
    public void Release(string key)
    {
        lock (_gate) _keys.Remove(key);
    }

    public void ReleaseFor(string reservationId)
    {
        lock (_gate)
            foreach (var key in _keys.Where(pair => pair.Value.ReservationId == reservationId).Select(pair => pair.Key).ToList())
                _keys.Remove(key);
    }
}
