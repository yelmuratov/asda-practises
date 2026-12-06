using Microsoft.EntityFrameworkCore;
using Npgsql;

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
    // SQLSTATE 23505 means "this row already exists"; the name says it is the key and nothing else.
    private const string UniqueViolation = "23505";
    private const string KeyConstraint = "idempotency_keys_pkey";

    public KeyClaim Claim(string key, string requestHash)
    {
        var entry = db.IdempotencyKeys.Add(new IdempotencyKeyRow { Key = key, RequestHash = requestHash });
        try
        {
            db.SaveChanges(); // INSERT now: the primary key answers here
            return new KeyClaim(true);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException { SqlState: UniqueViolation, ConstraintName: KeyConstraint })
        {
            // Step 4: not a failure but the signal that this request was seen before. EF Core rolled back to the
            // savepoint it set, so the transaction is still usable; forget the refused row and read the stored one.
            entry.State = EntityState.Detached;
            var stored = db.IdempotencyKeys.AsNoTracking().Single(row => row.Key == key);
            return new KeyClaim(false, stored.RequestHash, stored.ReservationId);
        }
    }

    public void Complete(string key, string reservationId)
    {
        var row = db.IdempotencyKeys.Single(stored => stored.Key == key);
        row.ReservationId = reservationId;
        db.SaveChanges();
    }

    public void Release(string key)
    {
        if (db.IdempotencyKeys.Find(key) is not { } row) return;
        db.IdempotencyKeys.Remove(row);
        db.SaveChanges();
    }

    public void ReleaseFor(string reservationId) =>
        db.Database.ExecuteSql($"DELETE FROM idempotency_keys WHERE reservation_id = {reservationId}");

    // Deletes the keys first seen longer ago than maxAge and says how many (ADR-005: 24 hours). A key deleted
    // too early turns a late retry back into a new booking, which P09's rule then refuses with 409.
    public static int DeleteOlderThan(ReservationsDb db, TimeSpan maxAge) =>
        db.Database.ExecuteSql($"DELETE FROM idempotency_keys WHERE created_at < now() - {maxAge}");
}
