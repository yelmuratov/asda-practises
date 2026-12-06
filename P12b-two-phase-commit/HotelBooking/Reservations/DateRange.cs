namespace HotelBooking.Reservations;

// A stay. The check-in night counts, the check-out day does not (half-open range).
public readonly record struct DateRange(DateOnly CheckIn, DateOnly CheckOut)
{
    public bool IsValid() => CheckOut > CheckIn;

    // P12b: how many nights the stay has: 12-14 November is two (the 12th and the 13th).
    public int Nights() => CheckOut.DayNumber - CheckIn.DayNumber;

    // The only place where the "share a night" rule is written.
    public bool Overlaps(DateRange other) =>
        CheckIn < other.CheckOut && other.CheckIn < CheckOut;
}
