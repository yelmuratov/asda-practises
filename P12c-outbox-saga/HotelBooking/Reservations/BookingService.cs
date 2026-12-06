using HotelBooking.Notifications;
using HotelBooking.Payments;
using HotelBooking.Rooms;

namespace HotelBooking.Reservations;

// Owns the booking rule (Reservations module). Runs each request in the order of the sequence diagram:
// check dates, check overlap, take the deposit (P12b), save, write the confirmation (P12c: a note in the
// outbox, in the same transaction), answer. Uses only the public
// contracts of Rooms, Payments and Notifications; Program decides which store, payment service and
// sender are plugged in.
public class BookingService(IReadOnlyList<Room> rooms, IReservationStore store, IPaymentService payments,
    INotificationSender notifications, int slowStepMs = 0)
{
    public IReadOnlyList<Room> FindFreeRooms(DateRange stay) =>
        rooms.Where(room => !store.HasOverlap(room, stay)).ToList();

    public BookingResult Reserve(Guest guest, Room room, DateRange stay)
    {
        if (!stay.IsValid()) return new("InvalidDates");
        if (store.HasOverlap(room, stay)) return new("Unavailable");

        Thread.Sleep(slowStepMs); // 0 normally; the race (and HOTEL_SLOW_STEP) widens the gap between check and save

        var reservation = new Reservation(store.NextReservationId(), guest, room, stay);

        // P12b: the deposit comes before the save, so a guest who cannot pay leaves nothing behind. The
        // price comes from Rooms (card 5) and the 30% is Payments' rule (card 6). In PostgreSQL the deposit
        // and the booking are in two databases, and the unit of work in Program.cs commits both or neither.
        var paid = payments.TakeDeposit(reservation.Id, guest.Email, room.NightlyPrice * stay.Nights());
        if (paid == PaymentStatus.Declined) return new("DepositDeclined");
        if (paid == PaymentStatus.Unavailable) return new("PaymentsUnavailable");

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
        // Notifications gets its own message with the five fields it needs, not the Reservation.
        // P12c: no try/catch any more. The confirmation is a row in the booking's own transaction (the
        // outbox), so it cannot fail apart from the booking: a note that cannot be written fails the
        // booking, and the transaction takes both back. Sending the email is the email service's job, later.
        notifications.SendConfirmation(new Confirmation(reservation.Id, guest.Email, room.Number, stay.CheckIn, stay.CheckOut));
        return new("Accepted", reservation.Id);
    }

    public bool Cancel(string reservationId) => store.Find(reservationId)?.Cancel() ?? false;

    // P12: one reservation, Confirmed or Cancelled, for the guest's booking page; null if there is none.
    public Reservation? FindReservation(string reservationId) => store.Find(reservationId);
}
