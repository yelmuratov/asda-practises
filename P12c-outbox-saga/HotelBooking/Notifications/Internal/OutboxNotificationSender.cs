using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace HotelBooking.Notifications.Internal;

// P12c: one note in the outbox: the confirmation a booking owes, with the id the outbox gave it.
public record Note(long Id, string Event, string ReservationId, string Payload);

// P12c: how a Confirmation is written into a note and read back out of one.
public static class ConfirmationNote
{
    public const string Event = "BookingConfirmed";

    // camelCase, and dates as 2026-11-12: {"reservationId":"R101","guestEmail":...,"checkOut":"2026-11-14"}
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Payload(Confirmation confirmation) => JsonSerializer.Serialize(confirmation, Json);

    public static Confirmation Read(Note note) =>
        JsonSerializer.Deserialize<Confirmation>(note.Payload, Json)
        ?? throw new InvalidOperationException($"Note {note.Id} has no confirmation in it.");
}

// P12c: keeps the INotificationSender promise by writing the confirmation into the outbox table, on the
// DbContext of the request's own transaction. Nothing is sent here: the note commits with the booking or
// not at all, and the relay carries it on afterwards. It takes any DbContext (the one it gets belongs to
// Reservations, which Notifications may not name) and maps no tables: one INSERT of its own.
public class OutboxNotificationSender(DbContext db) : INotificationSender
{
    public void SendConfirmation(Confirmation confirmation) =>
        db.Database.ExecuteSql(
            $"INSERT INTO outbox (event, reservation_id, payload) VALUES ({ConfirmationNote.Event}, {confirmation.ReservationId}, CAST({ConfirmationNote.Payload(confirmation)} AS jsonb))");
}
