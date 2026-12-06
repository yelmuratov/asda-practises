namespace HotelBooking.Reservations;

// What the store found when a request tried to claim its Idempotency-Key.
//   Claimed = true       nobody had used this key: a new request, so do the booking
//   Claimed = false      the key was used before: what was stored under it is the first answer
public record KeyClaim(bool Claimed, string? StoredHash = null, string? StoredReservationId = null);

// P11: the idempotency keys. They live in the Reservations module, next to the reservations,
// because a key and the booking it produced must be written in the same transaction, and only
// the module that owns the reservations table can promise that.
public interface IIdempotencyStore
{
    // Claims the key for this request. In PostgreSQL the key is the primary key, so a second
    // claim collides in the database, and a second claim made while the first request is still
    // running waits for it to finish before it finds out.
    KeyClaim Claim(string key, string requestHash);

    // The booking was made: store the reservation under the key. P12c: "made" means held, in the saga's
    // first step; the answer itself is read from the saga's run (notification_failed is no longer written).
    void Complete(string key, string reservationId);

    // The booking was refused: the key must not stay, so a later attempt is free to try again.
    void Release(string key);

    // P12c: the saga decided "not booked" after the hold: the key that names this reservation is freed, so the
    // same request with the same key later is a new attempt (P11's rule for a refusal).
    void ReleaseFor(string reservationId);
}
