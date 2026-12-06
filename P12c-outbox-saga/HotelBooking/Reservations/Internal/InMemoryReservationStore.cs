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
                throw new OverlapRejectedException($"{reservation.Room.Number} is already held for these nights.");
            _rows.Add(reservation);
        }
    }

    public Reservation? Find(string id)
    {
        lock (_gate) return _rows.FirstOrDefault(row => row.Id == id);
    }

    public int CountHolding(Room room, DateRange stay)
    {
        lock (_gate) return _rows.Count(row => row.Blocks(room, stay));
    }

    // P12c Step 5: the clashes table, in a list.
    public List<Clash> Clashes { get; } = [];

    public SpecialRequestState? LockSpecialRequest(string reservationId)
    {
        lock (_gate)
            return _rows.FirstOrDefault(row => row.Id == reservationId) is { } found
                ? new SpecialRequestState(found.Status, found.SpecialRequest, found.Version)
                : null;
    }

    public void WriteSpecialRequest(string reservationId, string? text, IReadOnlyDictionary<string, int> version)
    {
        lock (_gate)
        {
            var reservation = _rows.First(row => row.Id == reservationId);
            reservation.SpecialRequest = text;
            reservation.Version = version;
        }
    }

    public void KeepClash(string reservationId, SpecialRequestState kept, string? otherText, IReadOnlyDictionary<string, int> otherVersion)
    {
        lock (_gate)
        {
            var clash = new Clash(reservationId, kept.Text, kept.Version, otherText, otherVersion);
            // The same edit from the same machine is one clash (UNIQUE in the clashes table).
            if (!Clashes.Any(seen => seen.ReservationId == reservationId && seen.OtherRequest == otherText
                    && seen.OtherVersion.OrderBy(pair => pair.Key).SequenceEqual(otherVersion.OrderBy(pair => pair.Key))))
                Clashes.Add(clash);
        }
    }
}
