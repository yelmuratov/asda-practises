using Npgsql;

namespace HotelBooking.Notifications.Internal;

// P12c: the email service's memory of which notes it has handled.
public interface IEmailLog
{
    // True: this note id is new, and is now recorded. False: it was handled before.
    bool Record(long noteId, string reservationId);
}

// P12c: the emails table, inside the transaction open on connection. The INSERT claims the note id: a second
// delivery of the same note collides with the row and gets nothing back.
public class PostgresEmailLog(NpgsqlConnection connection) : IEmailLog
{
    public bool Record(long noteId, string reservationId)
    {
        using var command = new NpgsqlCommand(
            "INSERT INTO emails (note_id, reservation_id) VALUES (@note, @reservation) ON CONFLICT (note_id) DO NOTHING RETURNING note_id",
            connection);
        command.Parameters.AddWithValue("note", noteId);
        command.Parameters.AddWithValue("reservation", reservationId);
        return command.ExecuteScalar() is not null;
    }
}

public static class EmailService
{
    // The idempotent receiver: one email per note id, however often the note is delivered. Record and send
    // share one transaction, which the caller commits after this returns and before it acknowledges the
    // delivery. A send that throws rolls the record back, and the delivery stays pending for the next pass.
    public static bool Handle(Delivery delivery, IEmailLog log, INotificationSender email)
    {
        var note = delivery.Note;
        if (!log.Record(note.Id, note.ReservationId))
        {
            Console.WriteLine($"Note {note.Id} again: already handled, no second email.");
            return false;
        }
        email.SendConfirmation(ConfirmationNote.Read(note));
        Console.WriteLine($"Email for {note.ReservationId} sent (note {note.Id}).");
        return true;
    }
}

// P12c: the email service, on a thread of its own in the same process (its own consumer of the broker,
// its own table, its own transactions). Every 200 ms: read, handle each delivery in its own transaction,
// commit, then acknowledge. It dies between commit and acknowledge? The note comes again and is skipped.
public sealed class EmailServiceLoop(NpgsqlDataSource hotel, RedisStreamBroker broker, INotificationSender email) : IDisposable
{
    private readonly CancellationTokenSource _stopping = new();

    public void Start() => new Thread(Run) { IsBackground = true, Name = "email service" }.Start();

    public void Dispose() => _stopping.Cancel();

    private void Run()
    {
        var failing = false;
        var groupReady = false;
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                if (!groupReady) broker.EnsureGroup();
                groupReady = true;
                foreach (var delivery in broker.Read())
                {
                    using (var connection = hotel.OpenConnection())
                    using (var transaction = connection.BeginTransaction())
                    {
                        EmailService.Handle(delivery, new PostgresEmailLog(connection), email);
                        transaction.Commit();
                    }
                    broker.Acknowledge(delivery.EntryId);
                }
                if (failing) Console.WriteLine("Email service: working again.");
                failing = false;
                _stopping.Token.WaitHandle.WaitOne(200);
            }
            catch (Exception error)
            {
                if (!failing) Console.WriteLine($"Email service: {OutboxRelay.Describe(error)} - trying again every second.");
                failing = true;
                groupReady = false;
                _stopping.Token.WaitHandle.WaitOne(1000);
            }
        }
    }
}
