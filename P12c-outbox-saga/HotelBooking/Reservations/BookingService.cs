using HotelBooking.Notifications;
using HotelBooking.Rooms;

namespace HotelBooking.Reservations;

// Owns the booking rule (Reservations module). P12c: a booking is a saga of three steps, each committed on
// its own (the saga in Api/BookingSaga.cs drives them): hold the room as Pending; take the deposit at the card
// company; confirm, with the confirmation note in the same transaction. This class does the hotel's part of
// the first and the last, and lets a hold go when the saga decides "not booked". It knows nothing of money.
// Uses only the public contracts of Rooms and Notifications; Program decides what is plugged in.
public class BookingService(IReadOnlyList<Room> rooms, IReservationStore store, IFrontDesk frontDesk,
    INotificationSender notifications, int slowStepMs = 0)
{
    // A room is free when it is in service and nothing holds it for a night of the stay.
    public IReadOnlyList<Room> FindFreeRooms(DateRange stay) =>
        rooms.Where(room => frontDesk.InService(room) && !store.HasOverlap(room, stay)).ToList();

    // Saga step 1: save the reservation as Pending, which holds the room. Nothing is paid yet.
    public BookingResult Hold(Guest guest, Room room, DateRange stay)
    {
        if (!stay.IsValid()) return new("InvalidDates");
        if (!frontDesk.InService(room) || store.HasOverlap(room, stay)) return new("Unavailable");

        Thread.Sleep(slowStepMs); // 0 normally; the race (and HOTEL_SLOW_STEP) widens the gap between check and save

        var reservation = new Reservation(store.NextReservationId(), guest, room, stay); // Pending
        try
        {
            store.Save(reservation);
        }
        catch (OverlapRejectedException)
        {
            // P09: another booking held this room after our check and before our save. The check was true
            // when it ran; the guest gets the same answer as if it had seen that booking.
            return new("Unavailable");
        }
        return new("Held", reservation.Id);
    }

    // Saga step 3, asked first: is the held room still in service? The front desk has the last word.
    public bool CanConfirm(string reservationId) =>
        store.Find(reservationId) is { Status: ReservationStatus.Pending } reservation && frontDesk.InService(reservation.Room);

    // Saga step 3: Confirmed, and the confirmation note written in the same transaction (the outbox, P12c
    // Step 2). A note that cannot be written fails the step, and the transaction takes both back.
    public void Confirm(string reservationId)
    {
        var reservation = store.Find(reservationId);
        if (reservation is null || !reservation.Confirm())
            throw new InvalidOperationException($"There is no held reservation {reservationId} to confirm.");
        // Notifications gets its own message with the five fields it needs, not the Reservation.
        notifications.SendConfirmation(new Confirmation(reservation.Id, reservation.Guest.Email, reservation.Room.Number,
            reservation.Stay.CheckIn, reservation.Stay.CheckOut));
    }

    // The saga decided "not booked": the hold is let go. A hold already let go is fine.
    public void Release(string reservationId) => store.Find(reservationId)?.Release();

    public bool Cancel(string reservationId) => store.Find(reservationId)?.Cancel() ?? false;

    // P12c Step 5: an edit of the special request says which version it was based on, and that is compared
    // with the stored version counter by counter. Only a Confirmed reservation has a request to edit.
    public SpecialRequestEdit EditSpecialRequest(string reservationId, string? text, IReadOnlyDictionary<string, int> basedOn)
    {
        var current = store.LockSpecialRequest(reservationId);
        if (current is not { Status: ReservationStatus.Confirmed }) return new("NotFound");
        // Only this machine counts its own changes: an edit that claims more of them than were made is wrong.
        if (basedOn.GetValueOrDefault(Versions.Machine) > current.Version.GetValueOrDefault(Versions.Machine)) return new("Ahead");
        switch (Versions.Compare(basedOn, current.Version))
        {
            case Comparison.Same or Comparison.Newer:
                var version = Versions.Advance(basedOn, current.Version);
                store.WriteSpecialRequest(reservationId, text, version);
                return new("Applied", text, version);
            case Comparison.Older:
                // The same edit again after its answer was lost: it is already stored, so say so. Anything
                // else missed a change, and writing it would wipe that change out without a word.
                return current.Text == text ? new("Applied", current.Text, current.Version) : new("Stale");
            default:
                // Neither saw the other. A clock would pick one and drop the other; both are kept instead.
                store.KeepClash(reservationId, current, text, basedOn);
                return new("Clash");
        }
    }

    // P12: one reservation for the guest's booking page; null if there is none.
    public Reservation? FindReservation(string reservationId) => store.Find(reservationId);
}
