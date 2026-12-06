namespace HotelBooking.Reservations;

// What the store found when a request tried to claim its Idempotency-Key.
//   Claimed = true       nobody had used this key: a new request, so do the booking
//   Claimed = false      the key was used before: what was stored under it is the first answer
public record KeyClaim(bool Claimed, string? StoredHash = null, string? StoredReservationId = null, bool StoredNotificationFailed = false);

// P11: the idempotency keys. They live in the Reservations module, next to the reservations,
// because a key and the booking it produced must be written in the same transaction, and only
// the module that owns the reservations table can promise that.
public interface IIdempotencyStore
{
    // Claims the key for this request. In PostgreSQL the key is the primary key, so a second
    // claim collides in the database, and a second claim made while the first request is still
    // running waits for it to finish before it finds out.
    KeyClaim Claim(string key, string requestHash);

    // The booking was made: store the rest of its answer under the key.
    void Complete(string key, string reservationId, bool notificationFailed);

    // The booking was refused: the key must not stay, so a later attempt is free to try again.
    void Release(string key);
}
