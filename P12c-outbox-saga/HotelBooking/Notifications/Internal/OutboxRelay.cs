using Npgsql;
using StackExchange.Redis;

namespace HotelBooking.Notifications.Internal;

// P12c: where the relay finds notes. LockNextUnsent locks the note it hands out until the pass ends.
public interface IOutbox
{
    Note? LockNextUnsent();
    void MarkSent(long noteId);
}

// P12c: where the relay puts them: the broker.
public interface IPublisher
{
    void Publish(Note note);
}

public static class Relay
{
    // One note, in this order: hand it to the broker, then mark it sent. A relay that dies in between has
    // published a note that still says unsent, so the next pass publishes it again: a note may reach the
    // broker twice, but never zero times. The other order (mark, then publish) could lose it.
    // beforeMark is where Step 2's crash switch stops the app. False: nothing was waiting.
    public static bool RelayOne(IOutbox outbox, IPublisher publisher, Action<long> beforeMark)
    {
        if (outbox.LockNextUnsent() is not { } note) return false;
        publisher.Publish(note);
        beforeMark(note.Id);
        outbox.MarkSent(note.Id);
        return true;
    }
}

// P12c: the outbox table, inside the transaction that is open on connection.
public class PostgresOutbox(NpgsqlConnection connection) : IOutbox
{
    // SKIP LOCKED: a second relay (a second copy of the app) takes the next note instead of waiting for
    // this one, and neither publishes a note the other is holding.
    public Note? LockNextUnsent()
    {
        using var command = new NpgsqlCommand(
            "SELECT id, event, reservation_id, payload::text FROM outbox WHERE NOT sent ORDER BY id LIMIT 1 FOR UPDATE SKIP LOCKED", connection);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new Note(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)) : null;
    }

    public void MarkSent(long noteId)
    {
        using var command = new NpgsqlCommand("UPDATE outbox SET sent = true WHERE id = @id", connection);
        command.Parameters.AddWithValue("id", noteId);
        command.ExecuteNonQuery();
    }
}

// P12c: the relay, on a thread of its own: one note per pass, each pass one short transaction on a
// connection of its own. Every 200 ms when the outbox is empty; at once while notes are waiting. When the
// broker or the database does not answer, it says so once and tries again every second.
public sealed class OutboxRelay(NpgsqlDataSource hotel, IPublisher publisher, Action<long> beforeMark) : IDisposable
{
    private readonly CancellationTokenSource _stopping = new();

    public void Start() => new Thread(Run) { IsBackground = true, Name = "outbox relay" }.Start();

    public void Dispose() => _stopping.Cancel();

    // One pass: true if a note was published and marked.
    public bool PassOnce()
    {
        using var connection = hotel.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var moved = Relay.RelayOne(new PostgresOutbox(connection), publisher, beforeMark);
        transaction.Commit();
        return moved;
    }

    private void Run()
    {
        var failing = false;
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                var moved = PassOnce();
                if (failing) Console.WriteLine("Relay: working again.");
                failing = false;
                if (!moved) _stopping.Token.WaitHandle.WaitOne(200);
            }
            catch (Exception error)
            {
                // The note's transaction is rolled back with its connection: it is still unsent, and still there.
                if (!failing) Console.WriteLine($"Relay: {Describe(error)} - trying again every second.");
                failing = true;
                _stopping.Token.WaitHandle.WaitOne(1000);
            }
        }
    }

    public static string Describe(Exception error) => error switch
    {
        RedisConnectionException or RedisTimeoutException => "the broker did not answer",
        NpgsqlException => "the hotel database did not answer",
        _ => error.GetBaseException().Message.ReplaceLineEndings(" "),
    };
}
