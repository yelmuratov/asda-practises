using System.Net;
using System.Net.Http.Json;
using HotelBooking.Api;
using HotelBooking.Notifications;
using HotelBooking.Notifications.Internal;
using HotelBooking.Payments;
using HotelBooking.Payments.Internal;
using HotelBooking.Reservations;
using HotelBooking.Reservations.Internal;
using HotelBooking.Rooms;
using HotelBooking.Rooms.Internal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;

namespace HotelBooking.Tests;

// The API tests: HTTP in, HTTP out, with the reservations in a list. ASP.NET Core's test server
// runs the web app inside the test, so they need no running server, no network and no database.
// P07 wrote four, P08 added two for the cache and P09 one for two bookings at the same moment.
// P11 adds the ones for a booking sent again with the same Idempotency-Key, P12 the ones for the booking page and the replica,
// P12b the ones for the deposit. P12c: a booking is a saga, run here over lists.
public class ApiTests
{
    private static readonly Room[] Rooms = [new("R7", "Standard"), new("R8", "Deluxe")];
    private const string Search = "/rooms/availability?checkIn=2026-11-12&checkOut=2026-11-14";
    private static readonly object Maya = new { guestName = "Maya", guestEmail = "maya@example.com", room = "R7", checkIn = "2026-11-12", checkOut = "2026-11-14" };
    private static readonly object Omar = new { guestName = "Omar", guestEmail = "omar@example.com", room = "R7", checkIn = "2026-11-13", checkOut = "2026-11-15" };
    private const string BothFree = """{"checkIn":"2026-11-12","checkOut":"2026-11-14","rooms":[{"number":"R7","type":"Standard"},{"number":"R8","type":"Deluxe"}],"next":null}""";
    private const string OnlyR8 = """{"checkIn":"2026-11-12","checkOut":"2026-11-14","rooms":[{"number":"R8","type":"Deluxe"}],"next":null}""";

    // Redis's three commands on a dictionary, so the tests need no Redis. The tests take far less than
    // 30 seconds, so the TTL can be ignored. One lock, because the P09 test sends two requests at once.
    private class InMemoryKeyValueStore : IKeyValueStore
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, string> _values = [];
        public string? Get(string key) { lock (_gate) return _values.GetValueOrDefault(key); }
        public void Set(string key, string value, TimeSpan ttl) { lock (_gate) _values[key] = value; }
        public void Increment(string key) { lock (_gate) _values[key] = (int.Parse(_values.GetValueOrDefault(key, "0")) + 1).ToString(); }
    }

    // The web app with the in-memory store, counted for GET /stats, and the cache in a dictionary.
    // slowStepMs widens the gap between check and save, as HOTEL_SLOW_STEP does for the real app.
    // P11: sender replaces the email sender, so a test can make every confirmation fail.
    // P12: replicaIsBehind gives the app a replica that never receives a write, like a real replica whose
    // replay is paused. Otherwise the replica is the primary's own store, a replica that is never behind,
    // which is what every test before P12 assumes.
    // clock moves the read-your-writes window by hand.
    // P12b: payments takes the deposits. P12c: card is the card company, with the four accounts of
    // db/payments.sql unless a test brings its own; afterCharge runs right after a charge (Step 4's crash).
    private static async Task<(HttpClient Client, InMemoryReservationStore Store)> NewClientWithStore(int slowStepMs = 0,
        INotificationSender? sender = null, bool replicaIsBehind = false, TimeProvider? clock = null, ICardCompany? card = null,
        Action<string>? afterCharge = null)
    {
        var stats = new Stats();
        var store = new InMemoryReservationStore();
        var service = new BookingService(Rooms, new CountingReservationStore(store, stats), new InMemoryFrontDesk(),
            sender ?? new EmailNotificationSender(), slowStepMs);
        var replica = replicaIsBehind
            ? new BookingService(Rooms, new CountingReservationStore(new InMemoryReservationStore(), stats), new InMemoryFrontDesk(), new EmailNotificationSender())
            : service;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var app = builder.Build();
        var keys = new InMemoryIdempotencyStore(); // one for the whole test, as one table serves the whole app
        var runs = new InMemorySagaLog();
        var cache = new AvailabilityCache(new InMemoryKeyValueStore());
        // A list in memory has nothing to commit, so every saga step simply runs.
        var saga = new BookingSaga(step => step(new HotelWork(service, keys, runs)), card ?? new InMemoryCardCompany(InMemoryCardCompany.StartingBalances),
            afterCharge, cache.Invalidate);
        HotelApi.Map(app, Rooms, saga,
            work => work(service), // a list in memory has nothing to save at the end of a request
            (wanted, work) => new ReadAnswer(work(wanted == ReadFrom.Primary ? service : replica), wanted),
            new ReadYourWrites(clock ?? TimeProvider.System, TimeSpan.FromSeconds(5)),
            stats, cache);
        await app.StartAsync();
        return (app.GetTestClient(), store);
    }

    private static async Task<HttpClient> NewClient() => (await NewClientWithStore()).Client;

    // P12: a clock the test moves by hand, for the read-your-writes window.
    private class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 12, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // P12: a GET that sends back the cookie an earlier answer set, the way a browser would.
    private static HttpRequestMessage Read(string path, HttpResponseMessage? after = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (after is not null && after.Headers.TryGetValues("Set-Cookie", out var cookies))
            request.Headers.Add("Cookie", cookies.Select(cookie => cookie.Split(';')[0]));
        return request;
    }

    // P12: which database answered a read.
    private static string AnsweredBy(HttpResponseMessage response) => response.Headers.GetValues(HotelApi.ReadFromHeader).Single();

    // P11: a POST carrying an Idempotency-Key header, as a client sends it on every attempt at one booking.
    private static HttpRequestMessage Booking(string key, object body) => new(HttpMethod.Post, "/reservations")
    {
        Content = JsonContent.Create(body),
        Headers = { { "Idempotency-Key", key } },
    };

    private static async Task<string?> Title(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<Dictionary<string, object>>())?["title"].ToString();

    [Fact]
    public async Task Search_answers_200_with_the_free_rooms()
    {
        var response = await (await NewClient()).GetAsync(Search);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("""{"checkIn":"2026-11-12","checkOut":"2026-11-14","rooms":[{"number":"R7","type":"Standard"},{"number":"R8","type":"Deluxe"}],"next":null}""",
            await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Booking_answers_201_then_409_for_a_shared_night()
    {
        var client = await NewClient();
        var first = await client.PostAsJsonAsync("/reservations", Maya);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal("""{"id":"R101","status":"Confirmed","notificationFailed":false}""", await first.Content.ReadAsStringAsync());
        var second = await client.PostAsJsonAsync("/reservations", Omar);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("Unavailable", await Title(second));
    }

    [Fact]
    public async Task Wrong_dates_answer_400_with_problem_details()
    {
        var response = await (await NewClient()).PostAsJsonAsync("/reservations",
            new { guestName = "Maya", guestEmail = "maya@example.com", room = "R7", checkIn = "2026-11-12", checkOut = "2026-11-12" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("""{"title":"InvalidDates","status":400,"detail":"checkOut must be after checkIn."}""", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Cancel_answers_204_then_404()
    {
        var client = await NewClient();
        await client.PostAsJsonAsync("/reservations", Maya);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/reservations/R101")).StatusCode);
        var second = await client.DeleteAsync("/reservations/R101");
        Assert.Equal(HttpStatusCode.NotFound, second.StatusCode);
        Assert.Equal("NotFound", await Title(second));
    }

    // P08: the second search for the same stay is answered from the copy, without the database.
    [Fact]
    public async Task The_second_search_is_answered_by_the_cache()
    {
        var client = await NewClient();
        var first = await client.GetStringAsync(Search);
        Assert.Equal(first, await client.GetStringAsync(Search));
        Assert.Equal("""{"searches":2,"databaseQueries":2,"cacheHits":1,"cacheMisses":1}""", await client.GetStringAsync("/stats"));
    }

    // P08: a booking and a cancel raise the version, so the next search asks the store again.
    [Fact]
    public async Task A_booking_and_a_cancel_make_the_next_search_fresh()
    {
        var client = await NewClient();
        Assert.Equal(BothFree, await client.GetStringAsync(Search));
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/reservations", Maya)).StatusCode);
        Assert.Equal(OnlyR8, await client.GetStringAsync(Search));
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/reservations/R101")).StatusCode);
        Assert.Equal(BothFree, await client.GetStringAsync(Search));
    }

    // P09: the race tool as a test. Both bookings are sent before either answer is awaited, so both pass
    // the check during the 300 ms slow step; only the store's Save can stop the second one.
    [Fact]
    public async Task Two_bookings_at_the_same_moment_give_the_room_one_reservation()
    {
        var (client, store) = await NewClientWithStore(slowStepMs: 300);
        var omarSameNights = new { guestName = "Omar", guestEmail = "omar@example.com", room = "R7", checkIn = "2026-11-12", checkOut = "2026-11-14" };
        var answers = await Task.WhenAll(client.PostAsJsonAsync("/reservations", Maya), client.PostAsJsonAsync("/reservations", omarSameNights));
        Assert.Equal(new[] { HttpStatusCode.Created, HttpStatusCode.Conflict }, answers.Select(answer => answer.StatusCode).Order());
        Assert.Equal(1, store.CountHolding(Rooms[0], new DateRange(new DateOnly(2026, 11, 12), new DateOnly(2026, 11, 14))));
    }

    // P11 Step 1: Maya's first answer is lost (the test reads it only to compare later) and her
    // phone sends the same booking again with the same key. Counting reservations would prove
    // nothing: P09's rule already keeps it at 1. What is wrong is the answer the retry gets.
    [Fact]
    public async Task The_same_key_twice_makes_one_booking_and_returns_the_same_id()
    {
        var (client, store) = await NewClientWithStore();

        var first = await client.SendAsync(Booking("k-7f3a", Maya));
        var retry = await client.SendAsync(Booking("k-7f3a", Maya));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await retry.Content.ReadAsStringAsync());
        Assert.Equal(1, store.Count); // the retry did not book again
    }

    // P11 Step 5: the key k-7f3a was used for R7; the same key on a booking for R8 is refused, not
    // answered with R7 and not booked.
    [Fact]
    public async Task The_same_key_on_a_different_booking_answers_422()
    {
        var (client, store) = await NewClientWithStore();
        var otherRoom = new { guestName = "Maya", guestEmail = "maya@example.com", room = "R8", checkIn = "2026-11-12", checkOut = "2026-11-14" };

        var first = await client.SendAsync(Booking("k-7f3a", Maya));
        var reused = await client.SendAsync(Booking("k-7f3a", otherRoom));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reused.StatusCode);
        Assert.Equal("IdempotencyKeyReused", await Title(reused));
        Assert.Equal(1, store.Count); // R8 was not booked
    }

    // P11 check: the keys must not get in the way of ordinary bookings. Two keys are two intentions.
    [Fact]
    public async Task Two_different_keys_make_two_bookings()
    {
        var (client, store) = await NewClientWithStore();
        var r8 = new { guestName = "Maya", guestEmail = "maya@example.com", room = "R8", checkIn = "2026-11-12", checkOut = "2026-11-14" };

        var first = await client.SendAsync(Booking("k-7f3a", Maya));
        var second = await client.SendAsync(Booking("k-91c2", r8));

        Assert.Equal("""{"id":"R101","status":"Confirmed","notificationFailed":false}""", await first.Content.ReadAsStringAsync());
        Assert.Equal("""{"id":"R102","status":"Confirmed","notificationFailed":false}""", await second.Content.ReadAsStringAsync());
        Assert.Equal(2, store.Count);
    }

    // P12 Step 3: the booking page answers the booking, or 404 for an id nobody booked.
    [Fact]
    public async Task A_booking_can_be_read_back()
    {
        var client = await NewClient();
        await client.PostAsJsonAsync("/reservations", Maya);

        var page = await client.GetAsync("/reservations/R101");
        var missing = await client.GetAsync("/reservations/R999");

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("""{"id":"R101","room":"R7","checkIn":"2026-11-12","checkOut":"2026-11-14","status":"Confirmed","specialRequest":null,"version":{}}""",
            await page.Content.ReadAsStringAsync()); // the last two since P12c Step 5
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("NotFound", await Title(missing));
    }

    // P12: Maya books and opens her booking page at once, while the replica has not replayed her booking.
    // She must see it, answered by the primary. Until her reads are routed (Step 4) this gets the replica's 404.
    [Fact]
    public async Task A_guest_sees_her_own_booking_while_the_replica_is_behind()
    {
        var (client, _) = await NewClientWithStore(replicaIsBehind: true);
        var booked = await client.PostAsJsonAsync("/reservations", Maya);

        var page = await client.SendAsync(Read("/reservations/R101", after: booked));

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("primary", AnsweredBy(page));
    }

    // P12 Step 4: someone with no cookie (Omar, or Maya on her laptop) reads the replica, which is truthfully behind.
    [Fact]
    public async Task Someone_who_has_not_written_reads_the_replica()
    {
        var (client, _) = await NewClientWithStore(replicaIsBehind: true);
        await client.PostAsJsonAsync("/reservations", Maya);

        var page = await client.GetAsync("/reservations/R101");

        Assert.Equal(HttpStatusCode.NotFound, page.StatusCode);
        Assert.Equal("replica", AnsweredBy(page));
    }

    // P12 Step 4: the window ends, and her reads go back to the replica.
    [Fact]
    public async Task Her_reads_go_back_to_the_replica_when_the_window_ends()
    {
        var clock = new TestClock();
        var (client, _) = await NewClientWithStore(replicaIsBehind: true, clock: clock);
        var booked = await client.PostAsJsonAsync("/reservations", Maya);

        clock.Now += TimeSpan.FromSeconds(4.9);
        Assert.Equal("primary", AnsweredBy(await client.SendAsync(Read("/reservations/R101", after: booked))));

        clock.Now += TimeSpan.FromSeconds(0.2); // 5.1 s after the booking: the window has ended
        Assert.Equal("replica", AnsweredBy(await client.SendAsync(Read("/reservations/R101", after: booked))));
    }

    // P12: a booking drops every cached search; the next search fills the cache again for everybody. While
    // the replica is behind, that copy must come from the primary, or Redis would keep the old answer
    // (R7 free) for 30 seconds. Omar has no cookie: the marker in the cache is what sends him to the primary.
    [Fact]
    public async Task A_search_right_after_a_booking_does_not_cache_the_replicas_old_answer()
    {
        var (client, _) = await NewClientWithStore(replicaIsBehind: true);
        await client.PostAsJsonAsync("/reservations", Maya);

        var first = await client.GetAsync(Search);
        var second = await client.GetAsync(Search); // from the cache now

        Assert.Equal("primary", AnsweredBy(first));
        Assert.Equal(OnlyR8, await first.Content.ReadAsStringAsync());
        Assert.Equal(OnlyR8, await second.Content.ReadAsStringAsync());
    }

    // P12b: a booking takes its deposit from the guest's account. Maya's two nights on R7 cost 240 (120 a
    // night, Rooms); Payments takes 30% of that (card 6): 72. P12c: at the card company, under c-R101.
    [Fact]
    public async Task A_booking_takes_the_deposit()
    {
        var card = new InMemoryCardCompany(InMemoryCardCompany.StartingBalances);
        var (client, _) = await NewClientWithStore(card: card);

        var booked = await client.PostAsJsonAsync("/reservations", Maya); // R7, 12-14 November: two nights

        Assert.Equal(HttpStatusCode.Created, booked.StatusCode);
        Assert.Equal(new Dictionary<string, (string, decimal)> { ["c-R101"] = ("charge", 72m) }, card.Charges);
        Assert.Equal(428, card.Balances["maya@example.com"]); // 500 - 72
    }

    // P12b: a guest who cannot pay the deposit books nothing and pays nothing. P12c: the saga held the room
    // first, so a Cancelled reservation is left as history; nothing holds the room.
    [Fact]
    public async Task A_declined_deposit_books_nothing()
    {
        var card = new InMemoryCardCompany(InMemoryCardCompany.StartingBalances);
        var (client, store) = await NewClientWithStore(card: card);

        // Ali has 100 EUR. Three nights cost 360, so the deposit is 108.
        var refused = await client.PostAsJsonAsync("/reservations",
            new { guestName = "Ali", guestEmail = "ali@example.com", room = "R7", checkIn = "2026-11-12", checkOut = "2026-11-15" });

        Assert.Equal(HttpStatusCode.PaymentRequired, refused.StatusCode);
        Assert.Equal("DepositDeclined", await Title(refused));
        Assert.Equal(0, store.CountHolding(Rooms[0], new DateRange(new DateOnly(2026, 11, 12), new DateOnly(2026, 11, 15)))); // the room is free
        Assert.Equal(ReservationStatus.Cancelled, store.Find("R101")?.Status);
        Assert.Equal(100, card.Balances["ali@example.com"]); // and no money was taken
    }

    // Stands in for the app dying right after the card company took the money.
    private class CrashForTest(string message) : Exception(message);

    // P12c Step 4: Maya's first attempt dies after the charge, so her booking is still being made (Pending,
    // its run at room_reserved). Her phone sends the same booking with the same key: it must not book again,
    // and there is no answer to repeat yet, so it is told to come back.
    [Fact]
    public async Task A_repeat_while_the_booking_is_unfinished_is_told_to_wait()
    {
        var (client, store) = await NewClientWithStore(afterCharge: request => throw new CrashForTest(request));
        await Assert.ThrowsAsync<CrashForTest>(() => client.SendAsync(Booking("k-7f3a", Maya)));

        var repeat = await client.SendAsync(Booking("k-7f3a", Maya));

        Assert.Equal(HttpStatusCode.Conflict, repeat.StatusCode);
        Assert.Equal("BookingInProgress", await Title(repeat));
        Assert.Equal("1", repeat.Headers.GetValues("Retry-After").Single());
        Assert.Equal(1, store.Count); // still the one Pending reservation
    }

    // P12c Step 5: an edit of R101's special request, based on the version the client's copy had.
    private static Task<HttpResponseMessage> EditRequest(HttpClient client, string? text, Dictionary<string, int> basedOn) =>
        client.PutAsJsonAsync("/reservations/R101/special-request", new { specialRequest = text, basedOn });

    [Fact]
    public async Task An_edit_based_on_the_stored_version_is_accepted_and_counted()
    {
        var client = await NewClient();
        await client.PostAsJsonAsync("/reservations", Maya);

        var accepted = await EditRequest(client, "late checkout", []);

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal("""{"id":"R101","specialRequest":"late checkout","version":{"A":1}}""", await accepted.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_edit_based_on_an_older_version_is_refused()
    {
        var client = await NewClient();
        await client.PostAsJsonAsync("/reservations", Maya);
        await EditRequest(client, "late checkout", []);

        var stale = await EditRequest(client, "early check-in", []); // her phone's copy, from before the late checkout

        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("VersionStale", await Title(stale));
    }

    [Fact]
    public async Task Two_edits_that_never_saw_each_other_are_both_kept()
    {
        var (client, store) = await NewClientWithStore();
        await client.PostAsJsonAsync("/reservations", Maya);
        await EditRequest(client, "late checkout", []); // machine A: now {"A":1}

        var clash = await EditRequest(client, "extra bed", new() { ["B"] = 1 }); // the tablet, machine B, offline

        Assert.Equal(HttpStatusCode.Conflict, clash.StatusCode);
        Assert.Equal("EditClash", await Title(clash));
        var kept = Assert.Single(store.Clashes);
        Assert.Equal(("R101", "late checkout", "extra bed"), (kept.ReservationId, kept.KeptRequest, kept.OtherRequest));
        Assert.Equal(new Dictionary<string, int> { ["A"] = 1 }, kept.KeptVersion);
        Assert.Equal(new Dictionary<string, int> { ["B"] = 1 }, kept.OtherVersion);
        var page = await client.GetFromJsonAsync<Dictionary<string, object>>("/reservations/R101");
        Assert.Equal("late checkout", page?["specialRequest"].ToString()); // the reservation keeps what it had
    }
}
