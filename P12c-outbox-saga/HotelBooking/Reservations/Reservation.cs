using HotelBooking.Rooms;

namespace HotelBooking.Reservations;

public class Reservation
{
    // P12c: the statuses that hold a room. Pending is the saga's hold (a semantic lock): the database does not
    // know what it means, so every question "is this room free?" has to count it, the exclusion constraint too.
    public static readonly IReadOnlyList<ReservationStatus> HoldsTheRoom = [ReservationStatus.Pending, ReservationStatus.Confirmed];

    // P12c: a new reservation is Pending; the saga holds the room before it takes the deposit. A store that
    // reads one back passes the status it has.
    public Reservation(string id, Guest guest, Room room, DateRange stay, ReservationStatus status = ReservationStatus.Pending)
    {
        Id = id;
        Guest = guest;
        Room = room;
        Stay = stay;
        Status = status;
    }

    public string Id { get; }
    public Guest Guest { get; }
    public Room Room { get; }
    public DateRange Stay { get; }
    public ReservationStatus Status { get; private set; }

    // P12c Step 5: what the guest asked for (null: nothing), and the version: one counter per machine that
    // changed it. Changed only through BookingService.EditSpecialRequest.
    public string? SpecialRequest { get; set; }
    public IReadOnlyDictionary<string, int> Version { get; set; } = new Dictionary<string, int>();

    // A reservation that holds the same room and shares a night blocks a request.
    public bool Blocks(Room room, DateRange stay) =>
        HoldsTheRoom.Contains(Status) && Room == room && Stay.Overlaps(stay);

    // P12c: the saga's last step. Only a held reservation can be confirmed.
    public bool Confirm() => Move(ReservationStatus.Pending, ReservationStatus.Confirmed);

    // P12c: the saga decided "not booked", so the hold is let go. It is kept as Cancelled, as history.
    public bool Release() => Move(ReservationStatus.Pending, ReservationStatus.Cancelled);

    // The guest's own cancel, of a Confirmed reservation only; a Pending one belongs to its saga.
    // The reservation stays in the store as history.
    public bool Cancel() => Move(ReservationStatus.Confirmed, ReservationStatus.Cancelled);

    private bool Move(ReservationStatus from, ReservationStatus to)
    {
        if (Status != from) return false;
        Status = to;
        return true;
    }
}
