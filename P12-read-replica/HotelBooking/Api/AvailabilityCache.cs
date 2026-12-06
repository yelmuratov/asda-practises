using StackExchange.Redis;

namespace HotelBooking.Api;

// The three Redis commands the cache needs: GET, SET with a time to live, and INCR.
// The app gives AvailabilityCache the Redis version; the tests give it a dictionary.
public interface IKeyValueStore
{
    string? Get(string key);
    void Set(string key, string value, TimeSpan ttl);
    void Increment(string key);
}

// The three commands, sent to Redis.
public class RedisKeyValueStore(IDatabase redis) : IKeyValueStore
{
    public string? Get(string key) => (string?)redis.StringGet(key);
    public void Set(string key, string value, TimeSpan ttl) => redis.StringSet(key, value, ttl);
    public void Increment(string key) => redis.StringIncrement(key);
}

// The cache for the free-room search (P08): cache-aside in Redis, with a TTL and a version.
// PostgreSQL is the source of truth. Redis keeps copies of search answers for 30 seconds: the free
// room numbers for one stay, such as "R7,R8". Booking and cancelling never read the cache.
// P12: writeWindow is how long after a booking or a cancel a new copy must come from the primary.
public class AvailabilityCache(IKeyValueStore store, TimeSpan? writeWindow = null)
{
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);
    public const string VersionKey = "availability:version";
    public const string WrittenKey = "availability:written";

    // The version is part of the key, so raising it makes every older copy unreachable at once.
    public string Key(string checkIn, string checkOut) => $"availability:v{store.Get(VersionKey) ?? "0"}:{checkIn}:{checkOut}";

    public string? Get(string key) => store.Get(key);

    public void Set(string key, string roomNumbers) => store.Set(key, roomNumbers, Ttl);

    // A booking or a cancel changed what is free: every cached search is now out of date.
    // P12: and for a few seconds the replica may not have the change yet, so the next copy must not come
    // from it, or Redis would keep the old answer for 30 seconds (measured in P12). The marker is set
    // before the version is raised, so no search can miss under the new version without seeing it.
    public void Invalidate()
    {
        store.Set(WrittenKey, "1", writeWindow ?? TimeSpan.FromSeconds(5));
        store.Increment(VersionKey);
    }

    // True for a few seconds after a booking or a cancel anywhere: a copy made now must come from the primary.
    public bool WrittenRecently() => store.Get(WrittenKey) is not null;
}
