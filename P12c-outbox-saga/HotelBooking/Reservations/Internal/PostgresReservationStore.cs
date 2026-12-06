using System.Text.Json;
using HotelBooking.Rooms;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace HotelBooking.Reservations.Internal;

// One row of the reservations table in db/init.sql. The store builds the domain Reservation from it,
// so Reservation itself stays free of database code.
public class ReservationRow
{
    public required string Id { get; set; }
    public required string GuestName { get; set; }
    public required string GuestEmail { get; set; }
    public required string Room { get; set; }
    public DateOnly CheckIn { get; set; }
    public DateOnly CheckOut { get; set; }
    public required string Status { get; set; }
    public string? SpecialRequest { get; set; }   // P12c Step 5
    public string Version { get; set; } = "{}";    // jsonb, as text: {"A":1}
}

// P12c Step 5: a reservation's status, special request and version as the locking SELECT reads them.
public class SpecialRequestRow
{
    public required string Status { get; init; }
    public string? Text { get; init; }
    public required string Version { get; init; }
}

// The tables the Reservations module owns: the reservations and, since P11, the idempotency keys.
public class ReservationsDb(DbContextOptions<ReservationsDb> options) : DbContext(options)
{
    public DbSet<ReservationRow> Reservations => Set<ReservationRow>();
    public DbSet<IdempotencyKeyRow> IdempotencyKeys => Set<IdempotencyKeyRow>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<ReservationRow>(table =>
        {
            table.ToTable("reservations");
            table.Property(row => row.Id).HasColumnName("id");
            table.Property(row => row.GuestName).HasColumnName("guest_name");
            table.Property(row => row.GuestEmail).HasColumnName("guest_email");
            table.Property(row => row.Room).HasColumnName("room");
            table.Property(row => row.CheckIn).HasColumnName("check_in");
            table.Property(row => row.CheckOut).HasColumnName("check_out");
            table.Property(row => row.Status).HasColumnName("status");
            table.Property(row => row.SpecialRequest).HasColumnName("special_request");
            table.Property(row => row.Version).HasColumnName("version").HasColumnType("jsonb");
        });
        model.Entity<IdempotencyKeyRow>(table =>
        {
            table.ToTable("idempotency_keys");
            table.HasKey(row => row.Key);
            table.Property(row => row.Key).HasColumnName("key");
            table.Property(row => row.RequestHash).HasColumnName("request_hash");
            table.Property(row => row.ReservationId).HasColumnName("reservation_id");
            table.Property(row => row.NotificationFailed).HasColumnName("notification_failed");
        });
    }
}

// Keeps the store promise with PostgreSQL. Program.cs creates one per request (a unit of work):
// it remembers the reservations it hands out, and SaveChanges writes what changed at the end.
// P09: the overlap promise of Save is kept by the exclusion constraint in db/init.sql.
// P11: the request runs in one transaction, which the idempotency keys share through the same DbContext.
public class PostgresReservationStore(ReservationsDb db, IReadOnlyList<Room> rooms) : IReservationStore
{
    // SQLSTATE 23P01 means "a row conflicts with an exclusion constraint"; the name says which one.
    private const string ExclusionViolation = "23P01";
    private const string NoOverlapConstraint = "reservations_no_overlap";
    private const string Deadlock = "40P01";

    private readonly List<(ReservationRow Row, Reservation Reservation)> loaded = [];

    // SELECT count(*).
    public int Count => db.Reservations.Count();

    // One question per room: a search asks it for every room.
    public bool HasOverlap(Room room, DateRange stay) => Holding(room, stay).Any();

    // P09: SELECT nextval('reservation_ids'). The sequence does not wait for, and does not roll back with,
    // the transaction that asked, so two bookings at the same moment get two different numbers.
    // EF Core reads a single value from a column called "Value".
    public string NextReservationId() =>
        $"R{db.Database.SqlQuery<long>($"SELECT nextval('reservation_ids') AS \"Value\"").AsEnumerable().Single()}";

    public void Save(Reservation reservation)
    {
        var entry = db.Reservations.Add(new ReservationRow
        {
            Id = reservation.Id, GuestName = reservation.Guest.Name, GuestEmail = reservation.Guest.Email,
            Room = reservation.Room.Number, CheckIn = reservation.Stay.CheckIn, CheckOut = reservation.Stay.CheckOut,
            Status = reservation.Status.ToString(),
        });
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // INSERT now: the constraint answers here, not at the end of the request. Inside the request's
                // transaction EF Core sets a savepoint first, so a refused INSERT undoes only itself.
                db.SaveChanges();
                return;
            }
            catch (DbUpdateException error) when (IsOverlapRefusal(error))
            {
                // Forget the refused row, or the SaveChanges at the end of the request would send it again.
                entry.State = EntityState.Detached;
                throw new OverlapRejectedException($"{reservation.Room.Number} is already held for these nights.");
            }
            catch (Exception error) when (attempt == 1 && HasSqlState(error, Deadlock))
            {
                // P11: two INSERTs for the same room and nights at the same instant each wait for the other
                // while checking the exclusion constraint, and PostgreSQL ends the deadlock by failing one of
                // them (seen in P11 Step 3: a 500 instead of a 409). The other has gone ahead, so asking once
                // more waits for it to finish and then gets the ordinary answer: 23P01, the room is taken.
            }
        }
    }

    // EF Core wraps an error PostgreSQL calls transient (a deadlock is one) in one more exception, so look down the chain.
    private static bool HasSqlState(Exception? error, string sqlState)
    {
        for (; error is not null; error = error.InnerException)
            if (error is PostgresException postgres && postgres.SqlState == sqlState) return true;
        return false;
    }

    // Only this one refusal means "the room is taken". A duplicate id (23505) or any other error is a real
    // fault, so it is not turned into a 409 that would hide it.
    private static bool IsOverlapRefusal(DbUpdateException error) =>
        error.InnerException is PostgresException { SqlState: ExclusionViolation, ConstraintName: NoOverlapConstraint };

    // SELECT ... WHERE id = ...: builds the Reservation and remembers it until the end of the request.
    public Reservation? Find(string id)
    {
        var row = db.Reservations.Find(id);
        if (row is null) return null;
        var reservation = new Reservation(row.Id, new Guest(row.GuestName, row.GuestEmail),
            rooms.First(room => room.Number == row.Room), new DateRange(row.CheckIn, row.CheckOut), Enum.Parse<ReservationStatus>(row.Status))
        {
            SpecialRequest = row.SpecialRequest,
            Version = ReadVersion(row.Version),
        };
        loaded.Add((row, reservation));
        return reservation;
    }

    public int CountHolding(Room room, DateRange stay) => Holding(room, stay).Count();

    // P12c Step 5. FOR UPDATE: a second edit of the same booking waits here until the first commits, and is
    // then compared with what the first left, never with the same old version. AsEnumerable keeps EF Core
    // from wrapping the statement in a query of its own.
    public SpecialRequestState? LockSpecialRequest(string reservationId)
    {
        var row = db.Database.SqlQuery<SpecialRequestRow>(
                $"SELECT status AS \"Status\", special_request AS \"Text\", version::text AS \"Version\" FROM reservations WHERE id = {reservationId} FOR UPDATE")
            .AsEnumerable().FirstOrDefault();
        return row is null ? null : new SpecialRequestState(Enum.Parse<ReservationStatus>(row.Status), row.Text, ReadVersion(row.Version));
    }

    public void WriteSpecialRequest(string reservationId, string? text, IReadOnlyDictionary<string, int> version) =>
        db.Database.ExecuteSql(
            $"UPDATE reservations SET special_request = {text}, version = CAST({JsonSerializer.Serialize(version)} AS jsonb) WHERE id = {reservationId}");

    // ON CONFLICT DO NOTHING: the tablet sending the same edit twice is still one clash.
    public void KeepClash(string reservationId, SpecialRequestState kept, string? otherText, IReadOnlyDictionary<string, int> otherVersion) =>
        db.Database.ExecuteSql(
            $"""
            INSERT INTO clashes (reservation_id, kept_request, kept_version, other_request, other_version)
            VALUES ({reservationId}, {kept.Text}, CAST({JsonSerializer.Serialize(kept.Version)} AS jsonb), {otherText}, CAST({JsonSerializer.Serialize(otherVersion)} AS jsonb))
            ON CONFLICT DO NOTHING
            """);

    private static IReadOnlyDictionary<string, int> ReadVersion(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, int>>(json) ?? [];

    // The end of the request (or of a saga step): copy each loaded reservation's status to its row; EF Core
    // runs an UPDATE only for the rows that changed (a cancel, a confirm, a hold let go), and nothing after a search.
    public void SaveChanges()
    {
        foreach (var (row, reservation) in loaded) row.Status = reservation.Status.ToString();
        db.SaveChanges();
    }

    // Reservations that hold this room (P12c: Pending or Confirmed) and share at least one night with the
    // stay (half-open dates). The same rule as reservations_no_overlap.
    private IQueryable<ReservationRow> Holding(Room room, DateRange stay) =>
        db.Reservations.Where(row => row.Room == room.Number && (row.Status == "Pending" || row.Status == "Confirmed")
            && row.CheckIn < stay.CheckOut && stay.CheckIn < row.CheckOut);
}
