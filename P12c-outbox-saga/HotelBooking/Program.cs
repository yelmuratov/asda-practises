// P12c hotel booking: the P06 modular monolith behind an HTTP API on http://localhost:5080, with its
// reservations in PostgreSQL and the free-room search cached in Redis (first: docker compose up -d).
// This file is the wiring: the only app file that names the Internal classes of the modules.
//   dotnet run --project HotelBooking            -> the API on http://localhost:5080
//   dotnet run --project HotelBooking -- --demo  -> demo of the requirement examples (data in lists)
//   dotnet run --project HotelBooking -- --race  -> Maya and Omar book R7 at the same moment (data in lists)
// Two switches for the P09 race experiments, for this laptop only:
//   HOTEL_SLOW_STEP=1   every booking waits 1 s between its overlap check and its save
//   HOTEL_PORT=5081     a second copy of the app on another port, against the same database
// P10, also for experiments:
//   HOTEL_EMAIL_SECONDS=1   the confirmation email takes 1 s, like a real mail server
// P11: POST /reservations accepts an Idempotency-Key header (ADR-005); keys older than 24 hours are deleted hourly.
// P12: reads that may be a moment old go to the replica on 15433 (HOTEL_REPLICA_PORT).
// P12b: a booking takes its deposit in the payments database on 15434 (HOTEL_PAYMENTS_PORT), and the two
// commit together with two-phase commit (ADR-007). For the Step 5 experiment only:
//   HOTEL_CRASH_BETWEEN_PHASES=1   the app kills itself after a decision is written, before either database is told
// P12c: the confirmation is a note in the outbox, written in the booking's transaction. A relay hands it to
// the broker (a second Redis on 16380, HOTEL_BROKER_PORT) and the email service sends it, once per note.
// For the Step 2 experiment only:
//   HOTEL_CRASH_BEFORE_MARK=1   the app kills itself after the relay published a note, before marking it sent
using System.Diagnostics;
using System.Globalization;
using HotelBooking.Api;
using HotelBooking.Notifications.Internal;
using HotelBooking.Payments.Internal;
using HotelBooking.Reservations;
using HotelBooking.Reservations.Internal;
using HotelBooking.Rooms;
using HotelBooking.Rooms.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using StackExchange.Redis;

var r7 = new Room("R7", "Standard");
var r8 = new Room("R8", "Deluxe");
var maya = new Guest("Maya", "maya@example.com");
var omar = new Guest("Omar", "omar@example.com");
var nora = new Guest("Nora", "nora@example.com");

// Rooms keeps the list of rooms; BookingService only receives the list, never the catalog class.
var catalog = new InMemoryRoomCatalog([r7, r8]);

if (args.Contains("--race")) RunRace();
else if (args.Contains("--demo")) RunDemo();
else RunApi();

void RunApi()
{
    // The wiring for the web app: PostgreSQL and Redis from docker-compose.yml, published on 15432 and 16379
    // on this laptop (HOTEL_DB_PORT and HOTEL_REDIS_PORT override them, e.g. 5432 and 6379 where those are free).
    var builder = WebApplication.CreateBuilder(args);
    var connection = $"Host=localhost;Port={Environment.GetEnvironmentVariable("HOTEL_DB_PORT") ?? "15432"};Database=hotel;Username=hotel;Password=hotel";
    // P12: the replica, same user and password, beside the primary (HOTEL_REPLICA_PORT overrides it).
    var replicaConnection = $"Host=localhost;Port={Environment.GetEnvironmentVariable("HOTEL_REPLICA_PORT") ?? "15433"};Database=hotel;Username=hotel;Password=hotel";
    // P12b: the payments database, a second PostgreSQL that commits on its own. Timeout=2 is for
    // connecting: a stopped payments database refuses the booking in about 2 s instead of hanging it.
    // Pooling=false gives each request a fresh connection: Npgsql's pool hands out a connection without
    // checking it, so after the payments database was restarted a pooled one would fail the next booking.
    var paymentsConnection = $"Host=localhost;Port={Environment.GetEnvironmentVariable("HOTEL_PAYMENTS_PORT") ?? "15434"};Database=payments;Username=hotel;Password=hotel;Timeout=2;Pooling=false";
    builder.Services.AddDbContextFactory<RoomsDb>(options => options.UseNpgsql(connection));
    builder.Services.AddDbContextFactory<ReservationsDb>(options => options.UseNpgsql(connection));
    var app = builder.Build();

    // The rooms are read once, when the app starts; the reservations are read and written per request.
    var rooms = new PostgresRoomCatalog(app.Services.GetRequiredService<IDbContextFactory<RoomsDb>>()).All();
    var databases = app.Services.GetRequiredService<IDbContextFactory<ReservationsDb>>();
    // P12: the same tables on the replica. A second factory, not a second registration: the container
    // holds one factory per DbContext type.
    var replicaDatabases = new PooledDbContextFactory<ReservationsDb>(new DbContextOptionsBuilder<ReservationsDb>().UseNpgsql(replicaConnection).Options);
    var paymentsDatabases = new PooledDbContextFactory<PaymentsDb>(new DbContextOptionsBuilder<PaymentsDb>().UseNpgsql(paymentsConnection).Options);
    // P12b: the coordinator's own way in to each database, for the decision and for COMMIT PREPARED: they
    // never wait for a connection a request is holding. Pooling=false: each statement gets a fresh
    // connection, so a database that was restarted is simply connected to afresh.
    var hotelFinishing = NpgsqlDataSource.Create($"{connection};Pooling=false");
    var paymentsFinishing = NpgsqlDataSource.Create(paymentsConnection);
    var coordinator = new TwoPhaseCommit(new PostgresDecisionLog(hotelFinishing), BetweenPhases);

    // P12b Step 5: the coordinator dies after the decision is written and before anybody is told. Kill
    // stops the process at once, the way a crash does: nothing unwinds and nothing more is sent, so both
    // databases just see their connections disappear.
    static void BetweenPhases(string transaction)
    {
        if (Environment.GetEnvironmentVariable("HOTEL_CRASH_BETWEEN_PHASES") != "1") return;
        Console.WriteLine($"HOTEL_CRASH_BETWEEN_PHASES: booking-{transaction} and payment-{transaction} are prepared "
            + "and the decision is written; stopping before either database is told.");
        Console.Out.Flush();
        Process.GetCurrentProcess().Kill();
    }
    // The mail server, used only by the email service below (HOTEL_EMAIL_SECONDS makes it slow).
    var email = new EmailNotificationSender(double.Parse(Environment.GetEnvironmentVariable("HOTEL_EMAIL_SECONDS") ?? "0", CultureInfo.InvariantCulture));

    // P12c: the relay and the email service each run a short transaction per pass, on connections of their
    // own. Pooling=false: a hotel database that was restarted is simply connected to afresh.
    var hotelLoops = NpgsqlDataSource.Create($"{connection};Pooling=false");
    // The broker: unlike the cache, the app starts without it and keeps trying (FailFast: a command answers
    // at once while it is down). A booking never waits for it; only the email does.
    var broker = new RedisStreamBroker(ConnectionMultiplexer.Connect(
        RedisStreamBroker.FailFast($"localhost:{Environment.GetEnvironmentVariable("HOTEL_BROKER_PORT") ?? "16380"}")));
    var relay = new OutboxRelay(hotelLoops, broker, BeforeMark);
    var emailService = new EmailServiceLoop(hotelLoops, broker, email);

    // P12c Step 2: the relay dies after the broker took a note and before the note is marked sent.
    static void BeforeMark(long noteId)
    {
        if (Environment.GetEnvironmentVariable("HOTEL_CRASH_BEFORE_MARK") != "1") return;
        Console.WriteLine($"HOTEL_CRASH_BEFORE_MARK: note {noteId} is published and still unsent - stopping now.");
        Console.Out.Flush();
        Process.GetCurrentProcess().Kill();
    }
    var stats = new Stats();
    // Connect stops the app here if Redis is not running.
    var redis = ConnectionMultiplexer.Connect($"localhost:{Environment.GetEnvironmentVariable("HOTEL_REDIS_PORT") ?? "16379"}");
    // P12: how long after a write reads stay on the primary: a guest's own reads (the cookie), and every
    // new copy in the search cache. It must be far longer than the lag measured in Step 2 (about 150 ms
    // at most); HOTEL_READ_YOUR_WRITES_SECONDS changes it.
    var writeWindow = TimeSpan.FromSeconds(double.Parse(Environment.GetEnvironmentVariable("HOTEL_READ_YOUR_WRITES_SECONDS") ?? "5", CultureInfo.InvariantCulture));
    var cache = new AvailabilityCache(new RedisKeyValueStore(redis.GetDatabase()), writeWindow);
    // P09: the gap between check and save is always there; HOTEL_SLOW_STEP only makes it wide enough to aim at.
    var slowStepMs = int.Parse(Environment.GetEnvironmentVariable("HOTEL_SLOW_STEP") ?? "0") * 1000;

    // One request: a fresh store over its own DbContext, counted for GET /stats; save what changed at the end.
    // P11: all of it in one transaction, shared by the reservations and the idempotency keys, committed
    // only when the answer is not an error. A refused booking leaves no key behind, and a crash midway
    // leaves neither the key nor the booking. An exception rolls back too (the transaction is disposed).
    // P12b: a second transaction, in the payments database, begun only when a deposit is taken. A request
    // that changed both databases commits them together or not at all, with two-phase commit (ADR-007).
    IResult UnitOfWork(Func<BookingService, IIdempotencyStore, IResult> work)
    {
        using var db = databases.CreateDbContext();
        using var paymentsDb = paymentsDatabases.CreateDbContext();
        using var transaction = db.Database.BeginTransaction();
        var store = new PostgresReservationStore(db, rooms);
        var keys = new PostgresIdempotencyStore(db);
        var deposits = new PostgresPaymentService(paymentsDb);
        // P12c: the confirmation goes into the outbox, on this request's own DbContext and transaction.
        var result = work(new BookingService(rooms, new CountingReservationStore(store, stats), deposits, new OutboxNotificationSender(db), slowStepMs), keys);
        store.SaveChanges();
        if (result is IStatusCodeHttpResult { StatusCode: >= 400 })
        {
            transaction.Rollback(); // and the payments transaction, if any, when its DbContext is disposed
            return result;
        }
        if (deposits.TakenFor is null)
        {
            // A cancel, or a retry answered from its key: only the hotel database changed.
            transaction.Commit();
            return result;
        }
        // Two databases changed: both promise, the decision is written, both commit. Neither transaction is
        // committed or rolled back here afterwards: PREPARE TRANSACTION has ended both, and disposing them
        // is enough. Disposing also rolls back a transaction that was never asked to prepare.
        var outcome = coordinator.Commit(deposits.TakenFor,
        [
            new PostgresParticipant("booking", db.Database.GetDbConnection(), hotelFinishing),
            new PostgresParticipant("payment", paymentsDb.Database.GetDbConnection(), paymentsFinishing),
        ]);
        return outcome == Outcome.Aborted
            ? HotelApi.Problem(503, "NotBooked", "The two databases could not both promise to commit, so nothing was booked.")
            : result;
    }

    // P12: one read, on the database the API asked for. No transaction and nothing to save. If the replica
    // does not answer (stopped, starting, refusing connections), the read is asked again on the primary,
    // which always has the answer, and the answer says so.
    ReadAnswer Reads(ReadFrom wanted, Func<BookingService, IResult> work)
    {
        if (wanted == ReadFrom.Replica)
        {
            try
            {
                return new ReadAnswer(ReadOn(replicaDatabases, work), ReadFrom.Replica);
            }
            catch (Exception error) when (CameFromPostgres(error))
            {
                Console.WriteLine($"The replica did not answer ({error.GetBaseException().Message}); reading from the primary.");
            }
        }
        return new ReadAnswer(ReadOn(databases, work), ReadFrom.Primary);
    }

    // P12b: a read never takes a deposit, so it gets a payment service with no accounts, which would decline any.
    var noDeposits = new InMemoryPaymentService(new Dictionary<string, decimal>());

    IResult ReadOn(IDbContextFactory<ReservationsDb> factory, Func<BookingService, IResult> work)
    {
        using var db = factory.CreateDbContext();
        var store = new PostgresReservationStore(db, rooms);
        // A read never books, so it never writes a note (on the replica it could not).
        return work(new BookingService(rooms, new CountingReservationStore(store, stats), noDeposits, new OutboxNotificationSender(db)));
    }

    // Npgsql's errors, wherever EF Core has wrapped them: a refused connection, "the database system is starting up".
    static bool CameFromPostgres(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
            if (error is NpgsqlException) return true;
        return false;
    }

    var ownWrites = new ReadYourWrites(TimeProvider.System, writeWindow);

    HotelApi.Map(app, rooms, UnitOfWork, Reads, ownWrites, stats, cache, notificationCounters: true);

    // P11: idempotency keys are kept 24 hours, far longer than any client keeps retrying, then deleted:
    // once when the app starts and every hour after, so a key lives 24 to 25 hours. A failed cleanup is
    // only written down; the next one tries again (an exception here would stop the whole app).
    var keyCleanup = new Timer(_ =>
    {
        try
        {
            using var db = databases.CreateDbContext();
            var deleted = PostgresIdempotencyStore.DeleteOlderThan(db, TimeSpan.FromHours(24));
            Console.WriteLine($"Idempotency keys older than 24 hours deleted: {deleted}");
        }
        catch (Exception error)
        {
            Console.WriteLine($"Idempotency key cleanup failed, trying again in an hour: {error.Message}");
        }
    }, null, TimeSpan.Zero, TimeSpan.FromHours(1));
    app.Lifetime.ApplicationStopping.Register(() => keyCleanup.Dispose());

    // P12c: nothing to drain on the way out any more (P10's Step 6). What is owed is in the outbox and the
    // broker, on disk, and the next start carries it on: a polite stop and a kill leave the same thing behind.
    relay.Start();
    emailService.Start();
    app.Lifetime.ApplicationStopping.Register(() =>
    {
        relay.Dispose();
        emailService.Dispose();
    });
    app.Run($"http://localhost:{Environment.GetEnvironmentVariable("HOTEL_PORT") ?? "5080"}");
}

void RunDemo()
{
    // The one place that chooses the real store and sender (the composition root).
    var store = new InMemoryReservationStore();
    var email = new EmailNotificationSender();
    // P12b: the deposits come from the four accounts in a dictionary.
    var service = new BookingService(catalog.All(), store, new InMemoryPaymentService(InMemoryPaymentService.StartingBalances), email);

    Console.WriteLine($"Free rooms 12-14 Nov: {Names(service.FindFreeRooms(Nov(12, 14)))}");
    Console.WriteLine($"Maya books R7 12-14 Nov: {service.Reserve(maya, r7, Nov(12, 14))}");
    Console.WriteLine($"Omar books R7 13-15 Nov: {service.Reserve(omar, r7, Nov(13, 15))}");
    Console.WriteLine($"Nora books R7 14-16 Nov: {service.Reserve(nora, r7, Nov(14, 16))}");
    Console.WriteLine($"Omar books R8 15-15 Nov: {service.Reserve(omar, r8, Nov(15, 15))}");
    Console.WriteLine($"Free rooms 12-14 Nov: {Names(service.FindFreeRooms(Nov(12, 14)))}");
    Console.WriteLine($"Maya cancels R101: {service.Cancel("R101")}");
    Console.WriteLine($"Free rooms 12-14 Nov: {Names(service.FindFreeRooms(Nov(12, 14)))}");
    Console.WriteLine($"Confirmation emails sent: {email.Sent}");
}

void RunRace()
{
    var store = new InMemoryReservationStore();
    // Every request now waits half a second between the check and the save.
    var service = new BookingService(catalog.All(), store, new InMemoryPaymentService(InMemoryPaymentService.StartingBalances),
        new EmailNotificationSender(), slowStepMs: 500);
    var stay = Nov(12, 14);
    BookingResult? mayaResult = null, omarResult = null;

    Console.WriteLine("Maya and Omar both book R7 for 12-14 Nov at the same moment...");
    var mayaRequest = new Thread(() => mayaResult = service.Reserve(maya, r7, stay));
    var omarRequest = new Thread(() => omarResult = service.Reserve(omar, r7, stay));
    mayaRequest.Start();
    Thread.Sleep(100); // Omar presses Book 0.1 s after Maya
    omarRequest.Start();
    mayaRequest.Join();
    omarRequest.Join();

    Console.WriteLine($"Maya: {mayaResult}");
    Console.WriteLine($"Omar: {omarResult}");
    var confirmed = store.CountConfirmed(r7, stay);
    Console.WriteLine($"Confirmed reservations for R7 on 12-14 Nov: {confirmed}");
    Console.WriteLine(confirmed > 1
        ? "Double booking! Both requests checked before either one saved."
        : "Only one guest has R7.");
}

DateRange Nov(int checkIn, int checkOut) =>
    new(new DateOnly(2026, 11, checkIn), new DateOnly(2026, 11, checkOut));

string Names(IEnumerable<Room> rooms) => string.Join(", ", rooms.Select(room => room.Number));
