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

    // Writes the reservation, or throws OverlapRejectedException if the room already has a Confirmed
    // reservation sharing a night with it. BookingService checks first (HasOverlap) and usually answers
    // from that; this promise is what keeps the rule when two requests pass that check at the same moment.
    void Save(Reservation reservation);
    Reservation? Find(string id);
    int CountConfirmed(Room room, DateRange stay);
}
