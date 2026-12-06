using Microsoft.EntityFrameworkCore;

namespace HotelBooking.Reservations.Internal;

// One row of the idempotency_keys table in db/init.sql (created_at is filled in by the database).
public class IdempotencyKeyRow
{
    public required string Key { get; set; }
    public required string RequestHash { get; set; }
    public string? ReservationId { get; set; }
    public bool NotificationFailed { get; set; }
}

// Keeps idempotency keys in PostgreSQL, on the same DbContext as the reservations, and so inside the
// same transaction: the key and the booking are committed together or not at all.
public class PostgresIdempotencyStore(ReservationsDb db) : IIdempotencyStore
{
    public KeyClaim Claim(string key, string requestHash)
    {
        db.IdempotencyKeys.Add(new IdempotencyKeyRow { Key = key, RequestHash = requestHash });
        db.SaveChanges(); // INSERT now: the primary key answers here. Step 3: a repeated key fails with 23505.
        return new KeyClaim(true);
    }

    public void Complete(string key, string reservationId, bool notificationFailed)
    {
        var row = db.IdempotencyKeys.Single(stored => stored.Key == key);
        row.ReservationId = reservationId;
        row.NotificationFailed = notificationFailed;
        db.SaveChanges();
    }

    public void Release(string key)
    {
        if (db.IdempotencyKeys.Find(key) is not { } row) return;
        db.IdempotencyKeys.Remove(row);
        db.SaveChanges();
    }
}
