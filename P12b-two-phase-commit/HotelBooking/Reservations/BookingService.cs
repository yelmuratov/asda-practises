using HotelBooking.Notifications;
using HotelBooking.Rooms;

namespace HotelBooking.Reservations;

// Owns the booking rule (Reservations module). Runs each request in the order of the sequence diagram:
// check dates, check overlap, save, notify, answer. Uses only the public contracts of Rooms and
// Notifications; Program decides which store and sender are plugged in.
public class BookingService(IReadOnlyList<Room> rooms, IReservationStore store, INotificationSender notifications, int slowStepMs = 0)
{
    public IReadOnlyList<Room> FindFreeRooms(DateRange stay) =>
        rooms.Where(room => !store.HasOverlap(room, stay)).ToList();

    public BookingResult Reserve(Guest guest, Room room, DateRange stay)
    {
        if (!stay.IsValid()) return new("InvalidDates");
        if (store.HasOverlap(room, stay)) return new("Unavailable");

        Thread.Sleep(slowStepMs); // 0 normally; the race (and HOTEL_SLOW_STEP) widens the gap between check and save

        var reservation = new Reservation(store.NextReservationId(), guest, room, stay);
        try
        {
            store.Save(reservation);
        }
        catch (OverlapRejectedException)
        {
            // P09: another booking for this room was saved after our check and before our save. The check
            // was true when it ran; the guest gets the same answer as if it had seen that booking.
            return new("Unavailable");
        }
        try
        {
            // Notifications gets its own message with the five fields it needs, not the Reservation.
            notifications.SendConfirmation(new Confirmation(reservation.Id, guest.Email, room.Number, stay.CheckIn, stay.CheckOut));
        }
        catch (Exception)
        {
            // R6: the booking is already saved, so a failed message must not undo or hide it.
            return new("Accepted", reservation.Id, NotificationFailed: true);
        }
        return new("Accepted", reservation.Id);
    }

    public bool Cancel(string reservationId) => store.Find(reservationId)?.Cancel() ?? false;

    // P12: one reservation, Confirmed or Cancelled, for the guest's booking page; null if there is none.
    public Reservation? FindReservation(string reservationId) => store.Find(reservationId);
}
