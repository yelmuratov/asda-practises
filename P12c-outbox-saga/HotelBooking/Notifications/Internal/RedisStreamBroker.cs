using StackExchange.Redis;

namespace HotelBooking.Notifications.Internal;

// P12c: one note as the broker delivered it. EntryId is the broker's own id for this delivery: the same
// note published twice arrives as two entries with two entry ids and one note id.
public record Delivery(string EntryId, Note Note);

// P12c: the broker, a Redis stream on the second Redis (docker-compose.yml, 16380). The relay appends;
// the email service reads as consumer "hotel" in the group "email". Redis keeps every entry it delivered
// to the group as pending until it is acknowledged, so an entry read by a service that died before
// acknowledging it is delivered again.
public class RedisStreamBroker(IConnectionMultiplexer redis) : IPublisher
{
    public const string Stream = "notes";
    public const string Group = "email";
    public const string Consumer = "hotel";

    private IDatabase Db => redis.GetDatabase();

    public void Publish(Note note) =>
        Db.StreamAdd(Stream, [new("note", note.Id), new("event", note.Event), new("reservation", note.ReservationId), new("payload", note.Payload)]);

    // The group starts at "0", the beginning of the stream: notes the relay published before the group
    // existed are delivered too. A group that exists already answers BUSYGROUP, which is fine.
    public void EnsureGroup()
    {
        try
        {
            Db.StreamCreateConsumerGroup(Stream, Group, "0", createStream: true);
        }
        catch (RedisServerException error) when (error.Message.StartsWith("BUSYGROUP", StringComparison.Ordinal))
        {
        }
    }

    // First what was delivered to this consumer and never acknowledged ("0"); only when there is none,
    // new entries (">"). Up to 10 at a time.
    public IReadOnlyList<Delivery> Read()
    {
        var entries = Db.StreamReadGroup(Stream, Group, Consumer, "0", count: 10);
        if (entries.Length == 0) entries = Db.StreamReadGroup(Stream, Group, Consumer, ">", count: 10);
        return entries.Select(entry => new Delivery(entry.Id!, new Note((long)entry["note"], (string)entry["event"]!,
            (string)entry["reservation"]!, (string)entry["payload"]!))).ToList();
    }

    public void Acknowledge(string entryId) => Db.StreamAcknowledge(Stream, Group, entryId);

    // P12c: a connection that answers at once when the broker is down, instead of waiting or queuing the
    // command, and that keeps reconnecting by itself: the app starts with the broker stopped, and a booking
    // never depends on it.
    public static ConfigurationOptions FailFast(string endpoint) => new()
    {
        EndPoints = { endpoint },
        AbortOnConnectFail = false,
        ConnectRetry = 0,
        ConnectTimeout = 2000,
        SyncTimeout = 2000,
        AsyncTimeout = 2000,
        BacklogPolicy = BacklogPolicy.FailFast,
    };
}
