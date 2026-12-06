using HotelBooking.Reservations;

namespace HotelBooking.Api;

// P12: the two databases a read can go to. The primary takes every write and always has the latest
// answer; the replica copies the primary a moment later (1-3 ms for a booking, up to about 150 ms after
// a large burst, docs/replica-lag.md) and takes the reads that may be a moment old.
public enum ReadFrom
{
    Replica,
    Primary,
}

// What a read answered, and which database really answered it: Program.cs sends a read to the primary
// when the replica cannot be reached.
public record ReadAnswer(IResult Result, ReadFrom From);

// Runs one read on the database it is asked for: no transaction and nothing saved, because a read
// changes nothing. Writes keep the unit of work, on the primary.
public delegate ReadAnswer ReadWork(ReadFrom wanted, Func<BookingService, IResult> work);
