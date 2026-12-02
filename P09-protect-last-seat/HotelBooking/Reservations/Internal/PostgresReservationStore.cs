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
}

// The table the Reservations module owns.
public class ReservationsDb(DbContextOptions<ReservationsDb> options) : DbContext(options)
{
    public DbSet<ReservationRow> Reservations => Set<ReservationRow>();

    protected override void OnModelCreating(ModelBuilder model) => model.Entity<ReservationRow>(table =>
    {
        table.ToTable("reservations");
        table.Property(row => row.Id).HasColumnName("id");
        table.Property(row => row.GuestName).HasColumnName("guest_name");
        table.Property(row => row.GuestEmail).HasColumnName("guest_email");
        table.Property(row => row.Room).HasColumnName("room");
        table.Property(row => row.CheckIn).HasColumnName("check_in");
        table.Property(row => row.CheckOut).HasColumnName("check_out");
        table.Property(row => row.Status).HasColumnName("status");
    });
}

// Keeps the store promise with PostgreSQL. Program.cs creates one per request (a unit of work):
// it remembers the reservations it hands out, and SaveChanges writes what changed at the end.
// P09: the overlap promise of Save is kept by the exclusion constraint in db/init.sql.
public class PostgresReservationStore(ReservationsDb db, IReadOnlyList<Room> rooms) : IReservationStore
{
    // SQLSTATE 23P01 means "a row conflicts with an exclusion constraint"; the name says which one.
    private const string ExclusionViolation = "23P01";
    private const string NoOverlapConstraint = "reservations_no_overlap";

    private readonly List<(ReservationRow Row, Reservation Reservation)> loaded = [];

    // SELECT count(*).
    public int Count => db.Reservations.Count();

    // One question per room: a search asks it for every room.
    public bool HasOverlap(Room room, DateRange stay) => Confirmed(room, stay).Any();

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
        try
        {
            db.SaveChanges(); // INSERT now: the constraint answers here, not at the end of the request
        }
        catch (DbUpdateException error) when (IsOverlapRefusal(error))
        {
            // Forget the refused row, or the SaveChanges at the end of the request would send it again.
            entry.State = EntityState.Detached;
            throw new OverlapRejectedException($"{reservation.Room.Number} already has a confirmed reservation for these nights.");
        }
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
            rooms.First(room => room.Number == row.Room), new DateRange(row.CheckIn, row.CheckOut));
        if (row.Status == "Cancelled") reservation.Cancel();
        loaded.Add((row, reservation));
        return reservation;
    }

    public int CountConfirmed(Room room, DateRange stay) => Confirmed(room, stay).Count();

    // The end of the request: copy each loaded reservation's status to its row; EF Core runs an UPDATE
    // only for the rows that changed (a cancel), and nothing at all after a search.
    public void SaveChanges()
    {
        foreach (var (row, reservation) in loaded) row.Status = reservation.Status.ToString();
        db.SaveChanges();
    }

    // Confirmed reservations of this room that share at least one night with the stay (half-open dates).
    private IQueryable<ReservationRow> Confirmed(Room room, DateRange stay) =>
        db.Reservations.Where(row => row.Room == room.Number && row.Status == "Confirmed"
            && row.CheckIn < stay.CheckOut && stay.CheckIn < row.CheckOut);
}
