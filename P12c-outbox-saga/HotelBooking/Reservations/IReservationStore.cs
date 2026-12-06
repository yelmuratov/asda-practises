using HotelBooking.Rooms;

namespace HotelBooking.Reservations;

// What BookingService needs from storage. Today a list in memory; from P07 a database.
public interface IReservationStore
{
    int Count { get; }
    bool HasOverlap(Room room, DateRange stay);

    // P09: the id for the next reservation. Only the store can hand out an id that no other request
    // gets at the same moment; R{101 + Count} gave R101 to two requests that counted before either saved.
    string NextReservationId();

    // Writes the reservation, or throws OverlapRejectedException if the room is already held (Pending or
    // Confirmed, since P12c) for a night of it. BookingService checks first (HasOverlap) and usually answers
    // from that; this promise is what keeps the rule when two requests pass that check at the same moment.
    void Save(Reservation reservation);
    Reservation? Find(string id);

    // P12c: how many reservations hold the room (Pending or Confirmed) for a night of the stay. Was
    // CountConfirmed until Pending held rooms too.
    int CountHolding(Room room, DateRange stay);

    // P12c Step 5: the special request and its version, locked until the transaction ends, so two edits of one
    // booking at the same moment are compared one after the other. Null if there is no such reservation.
    SpecialRequestState? LockSpecialRequest(string reservationId);
    void WriteSpecialRequest(string reservationId, string? text, IReadOnlyDictionary<string, int> version);

    // Keeps both sides of a clash. The same clash sent twice is kept once.
    void KeepClash(string reservationId, SpecialRequestState kept, string? otherText, IReadOnlyDictionary<string, int> otherVersion);
}
