namespace HotelBooking.Reservations.Internal;

// Keeps idempotency keys in a dictionary, as InMemoryReservationStore keeps reservations in a list.
// The tests use it; the real app uses PostgresIdempotencyStore.
public class InMemoryIdempotencyStore : IIdempotencyStore
{
    private record Entry(string RequestHash, string? ReservationId, bool NotificationFailed);

    private readonly Dictionary<string, Entry> _keys = [];

    // The dictionary is the whole table here, so checking and adding under one lock is this
    // store's version of the primary key: two claims of one key cannot both succeed.
    private readonly Lock _gate = new();

    public KeyClaim Claim(string key, string requestHash)
    {
        lock (_gate)
        {
            // Step 3: a repeated key is an error here, as the duplicate key is in PostgreSQL. Step 4 answers it.
            if (_keys.ContainsKey(key)) throw new InvalidOperationException($"The idempotency key {key} is already claimed.");
            _keys[key] = new Entry(requestHash, null, false);
            return new KeyClaim(true);
        }
    }

    public void Complete(string key, string reservationId, bool notificationFailed)
    {
        lock (_gate) _keys[key] = _keys[key] with { ReservationId = reservationId, NotificationFailed = notificationFailed };
    }

    // In PostgreSQL the rolled-back transaction removes the key as well; here it has to be explicit.
    public void Release(string key)
    {
        lock (_gate) _keys.Remove(key);
    }
}
