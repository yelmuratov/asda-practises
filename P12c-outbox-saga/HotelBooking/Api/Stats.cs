using HotelBooking.Reservations;
using HotelBooking.Rooms;

namespace HotelBooking.Api;

// The four counters of GET /stats. ASP.NET Core runs requests on several threads at once,
// so Interlocked makes every +1 exact (two plain ++ at the same moment could lose one).
public class Stats
{
    private long _searches, _databaseQueries, _cacheHits, _cacheMisses;

    public void AddSearch() => Interlocked.Increment(ref _searches);
    public void AddDatabaseQuery() => Interlocked.Increment(ref _databaseQueries);
    public void AddCacheHit() => Interlocked.Increment(ref _cacheHits);
    public void AddCacheMiss() => Interlocked.Increment(ref _cacheMisses);

    // P10 added the confirmation queue's five counters after the four of P08. P12c: the queue in memory
    // is gone (the outbox replaced it), so they are always 0. The running app still sends them, so a client
    // written for contract 1.5.0, which requires them, keeps working; 1.6.0 marks them deprecated.
    public object Answer(bool notificationCounters = false) => notificationCounters
        ? new
        {
            searches = Interlocked.Read(ref _searches), databaseQueries = Interlocked.Read(ref _databaseQueries),
            cacheHits = Interlocked.Read(ref _cacheHits), cacheMisses = Interlocked.Read(ref _cacheMisses),
            notificationsAccepted = 0, notificationsRejected = 0, notificationsCompleted = 0, notificationsFailed = 0, notificationsQueued = 0,
        }
        : new
        {
            searches = Interlocked.Read(ref _searches), databaseQueries = Interlocked.Read(ref _databaseQueries),
            cacheHits = Interlocked.Read(ref _cacheHits), cacheMisses = Interlocked.Read(ref _cacheMisses),
        };
}

// A decorator (P04 idea): keeps the same store promise as the store inside it, passes every call on,
// and counts it. Each call is one question to the database, so BookingService needs no change.
public class CountingReservationStore(IReservationStore store, Stats stats) : IReservationStore
{
    public int Count
    {
        get
        {
            stats.AddDatabaseQuery();
            return store.Count;
        }
    }

    public bool HasOverlap(Room room, DateRange stay)
    {
        stats.AddDatabaseQuery();
        return store.HasOverlap(room, stay);
    }

    public string NextReservationId()
    {
        stats.AddDatabaseQuery();
        return store.NextReservationId();
    }

    public void Save(Reservation reservation)
    {
        stats.AddDatabaseQuery();
        store.Save(reservation);
    }

    public Reservation? Find(string id)
    {
        stats.AddDatabaseQuery();
        return store.Find(id);
    }

    public int CountHolding(Room room, DateRange stay)
    {
        stats.AddDatabaseQuery();
        return store.CountHolding(room, stay);
    }

    public SpecialRequestState? LockSpecialRequest(string reservationId)
    {
        stats.AddDatabaseQuery();
        return store.LockSpecialRequest(reservationId);
    }

    public void WriteSpecialRequest(string reservationId, string? text, IReadOnlyDictionary<string, int> version)
    {
        stats.AddDatabaseQuery();
        store.WriteSpecialRequest(reservationId, text, version);
    }

    public void KeepClash(string reservationId, SpecialRequestState kept, string? otherText, IReadOnlyDictionary<string, int> otherVersion)
    {
        stats.AddDatabaseQuery();
        store.KeepClash(reservationId, kept, otherText, otherVersion);
    }
}
