using HotelBooking.Rooms;

namespace HotelBooking.Reservations.Internal;

// Keeps reservations in a list in memory. P07 adds a PostgreSQL store behind the same interface.
// P09: requests run on several threads at once, so every use of the list holds one lock, and Save
// checks for an overlap and appends while holding it: no other thread can add a row in between.
// The lock protects this process only; a second copy of the app has its own list and its own lock.
public class InMemoryReservationStore : IReservationStore
{
    private readonly Lock _gate = new();
    private readonly List<Reservation> _rows = [];
    private int _lastNumber = 100;

    public int Count
    {
        get { lock (_gate) return _rows.Count; }
    }

    public bool HasOverlap(Room room, DateRange stay)
    {
        lock (_gate) return _rows.Any(row => row.Blocks(room, stay));
    }

    // Works like the database sequence: every caller gets the next number, and a number is never
    // given twice, even when a booking that asked for one is refused afterwards.
    public string NextReservationId() => $"R{Interlocked.Increment(ref _lastNumber)}";

    public void Save(Reservation reservation)
    {
        lock (_gate)
        {
            if (_rows.Any(row => row.Blocks(reservation.Room, reservation.Stay)))
                throw new OverlapRejectedException($"{reservation.Room.Number} already has a confirmed reservation for these nights.");
            _rows.Add(reservation);
        }
    }

    public Reservation? Find(string id)
    {
        lock (_gate) return _rows.FirstOrDefault(row => row.Id == id);
    }

    public int CountConfirmed(Room room, DateRange stay)
    {
        lock (_gate) return _rows.Count(row => row.Blocks(room, stay));
    }
}
