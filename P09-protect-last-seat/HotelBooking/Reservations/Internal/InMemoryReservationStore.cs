using HotelBooking.Rooms;

namespace HotelBooking.Reservations.Internal;

// Keeps reservations in a list in memory. P07 adds a PostgreSQL store behind the same interface.
public class InMemoryReservationStore : IReservationStore
{
    private readonly List<Reservation> _rows = [];
    private int _lastNumber = 100;

    public int Count => _rows.Count;

    public bool HasOverlap(Room room, DateRange stay) => _rows.Any(row => row.Blocks(room, stay));

    // Works like the database sequence: every caller gets the next number, and a number is never
    // given twice, even when a booking that asked for one is refused afterwards.
    public string NextReservationId() => $"R{Interlocked.Increment(ref _lastNumber)}";

    public void Save(Reservation reservation) => _rows.Add(reservation);

    public Reservation? Find(string id) => _rows.FirstOrDefault(row => row.Id == id);

    public int CountConfirmed(Room room, DateRange stay) => _rows.Count(row => row.Blocks(room, stay));
}
