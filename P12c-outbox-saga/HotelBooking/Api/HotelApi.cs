using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HotelBooking.Reservations;
using HotelBooking.Rooms;

namespace HotelBooking.Api;

// Runs one request's work with a BookingService, then saves whatever changed (the unit of work). P11: in one
// transaction, committed only when the answer is not an error. P12c: a cancel uses it; a booking is a saga of
// several transactions (BookingSaga), and the idempotency keys went with it.
public delegate IResult UnitOfWork(Func<BookingService, IResult> work);

// The HTTP API: three endpoints that turn HTTP requests into BookingService calls and back, and
// GET /stats with what the searches cost (P08) and, in the running app, P10's queue counters (0 since P12c).
// It lives outside the four modules and uses only their public contracts; Program.cs decides
// which store the endpoints use, through the unit of work. Each endpoint reads the request,
// checks only what BookingService cannot know (the shape of the request, whether the room
// exists), calls BookingService once and turns its answer into HTTP.
public static class HotelApi
{
    // P12: which database answered a read, primary or replica. For watching the replica in the lab.
    public const string ReadFromHeader = "Hotel-Read-From";

    private static readonly string[] Fields = ["guestName", "guestEmail", "room", "checkIn", "checkOut"];
    private const string BodyDetail = "The body must be JSON with guestName, guestEmail, room, checkIn and checkOut.";
    private const string DateDetail = "checkIn and checkOut must be dates such as 2026-11-12.";

    // P12c Step 5: the special request.
    public const int SpecialRequestLimit = 200;
    private const string EditDetail = "The body must be JSON with specialRequest (1 to 200 characters, or null) and basedOn "
        + "(an object of machine names, 1 to 20 characters, to whole numbers from 0).";

    // Problem details (RFC 9457): every error has the same three keys; clients compare the title.
    public static IResult Problem(int status, string title, string detail) =>
        Results.Json(new { title, status, detail }, contentType: "application/problem+json", statusCode: status);

    // P11: what a booking request asks for, as md5 of its five fields joined with |. Nothing that changes
    // between attempts (a time, an attempt number) is in it, so every retry of one booking has the same hash.
    private static string RequestHash(params string[] fields) =>
        Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(string.Join('|', fields))));

    // A date written exactly like 2026-11-12, otherwise null.
    private static DateOnly? ParseDate(string? text) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    // Turns the saga's answer into an HTTP status code and a JSON body (L04).
    private static IResult ToHttp(SagaAnswer answer, HttpResponse response)
    {
        switch (answer.Outcome)
        {
            case Outcome.Booked:
                // P12c: the confirmation is a note in the same commit as the booking, so it cannot fail apart.
                return Results.Json(new { id = answer.ReservationId, status = "Confirmed", notificationFailed = false }, statusCode: 201);
            case Outcome.DepositDeclined:
                return Problem(402, "DepositDeclined", "The card company declined the deposit for this stay. Nothing was taken.");
            case Outcome.RoomWithdrawn:
                return Problem(409, "RoomWithdrawn", "The room went out of service before the booking could be confirmed. Any deposit taken is being refunded.");
            case Outcome.DepositUnconfirmed:
                return Problem(503, "DepositUnconfirmed", "The card company did not answer, so nothing was booked. Any deposit it took will be refunded.");
        }
        if (answer.InProgress)
        {
            response.Headers.RetryAfter = "1";
            return Problem(409, "BookingInProgress", "This booking is still being made. Send the same request again in a moment.");
        }
        if (answer.KeyReused) return Problem(422, "IdempotencyKeyReused", "This Idempotency-Key was already used for a different booking.");
        return answer.Refused == "Unavailable"
            ? Problem(409, "Unavailable", "The room is booked, or out of service, for at least one night of this stay.")
            : Problem(400, "InvalidDates", "checkOut must be after checkIn.");
    }

    // P12c Step 5: what happened to one edit of a special request.
    private static IResult EditToHttp(SpecialRequestEdit edit, string reservationId) => edit.Outcome switch
    {
        "Applied" => Results.Json(new { id = reservationId, specialRequest = edit.Text, version = edit.Version }, statusCode: 200),
        "Stale" => Problem(409, "VersionStale", "Your copy is older than the reservation's: read it again, then make your change."),
        "Clash" => Problem(409, "EditClash", "This change and the reservation's were made without seeing each other. "
            + "Both are kept; the front desk will decide."),
        "Ahead" => Problem(400, "InvalidRequest", $"basedOn counts changes on machine {Versions.Machine} that machine {Versions.Machine} never made."),
        _ => Problem(404, "NotFound", $"There is no confirmed reservation {reservationId}."),
    };

    // P12c Step 5: the special request and the version it was based on, or null when the body is not that.
    private static (string? Text, IReadOnlyDictionary<string, int> BasedOn)? ParseEdit(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("specialRequest", out var text)
            || !body.TryGetProperty("basedOn", out var basedOn) || basedOn.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        // null is the only way to say "nothing": an empty text is refused, not kept as a second "nothing". The
        // length is counted in characters, as PostgreSQL's char_length does, so an emoji counts once.
        if (text.ValueKind != JsonValueKind.Null
            && (text.ValueKind != JsonValueKind.String || text.GetString()!.EnumerateRunes().Count() is < 1 or > SpecialRequestLimit))
        {
            return null;
        }
        var version = new Dictionary<string, int>();
        foreach (var machine in basedOn.EnumerateObject())
        {
            // A counter is a whole number from 0 that fits in 32 bits: TryGetInt32 refuses 1.5 and 1e10.
            if (machine.Name.Length is < 1 or > 20 || machine.Value.ValueKind != JsonValueKind.Number
                || !machine.Value.TryGetInt32(out var count) || count < 0)
            {
                return null;
            }
            version[machine.Name] = count;
        }
        return (text.ValueKind == JsonValueKind.Null ? null : text.GetString(), version);
    }

    // Says which database answered, then gives the answer.
    private static IResult Answered(HttpResponse response, ReadAnswer read)
    {
        response.Headers[ReadFromHeader] = read.From == ReadFrom.Primary ? "primary" : "replica";
        return read.Result;
    }

    public static void Map(WebApplication app, IReadOnlyList<Room> rooms, BookingSaga saga, UnitOfWork unitOfWork, ReadWork reads,
        ReadYourWrites ownWrites, Stats stats, AvailabilityCache cache, bool notificationCounters = false)
    {
        // The contract itself, so a client can read it from the running app.
        app.MapGet("/openapi.yaml", () => Results.Text(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "openapi.yaml")), "application/yaml"));

        app.MapGet("/stats", () => Results.Json(stats.Answer(notificationCounters)));

        app.MapGet("/rooms/availability", (HttpRequest request, HttpResponse response, string? checkIn, string? checkOut, string? limit, string? after) =>
        {
            if (ParseDate(checkIn) is not { } start || ParseDate(checkOut) is not { } end) return Problem(400, "InvalidDates", DateDetail);
            var stay = new DateRange(start, end);
            if (!stay.IsValid()) return Problem(400, "InvalidDates", "checkOut must be after checkIn.");
            limit ??= "20";
            if (!Regex.IsMatch(limit, @"^[0-9]{1,3}\z") || int.Parse(limit) is < 1 or > 100)
                return Problem(400, "InvalidRequest", "limit must be a whole number from 1 to 100.");

            stats.AddSearch();
            // Cache-aside (L04): Redis first; only on a miss ask PostgreSQL, then keep a copy for 30 s.
            // The key is built once, before PostgreSQL is asked.
            var key = cache.Key(checkIn!, checkOut!);
            if (cache.Get(key) is { } cached)
            {
                stats.AddCacheHit();
                var numbers = cached.Split(',');
                return Page(rooms.Where(room => numbers.Contains(room.Number))); // no unit of work, no database
            }
            stats.AddCacheMiss();
            // P12: a search may be a moment old, so a miss reads the replica (a read: no transaction),
            // unless this client has just booked or cancelled, or anybody has in the last few seconds:
            // this answer is about to be copied into Redis for everyone, so it must not be older than the
            // last booking.
            var from = cache.WrittenRecently() ? ReadFrom.Primary : ownWrites.Choose(request);
            return Answered(response, reads(from, service =>
            {
                var free = service.FindFreeRooms(stay);
                cache.Set(key, string.Join(",", free.Select(room => room.Number).Order(StringComparer.Ordinal)));
                return Page(free);
            }));

            // Paging works on the copy, so one copy serves every page (limit and after).
            IResult Page(IEnumerable<Room> free)
            {
                // Cursor pagination (L04): the rooms after the last one the client has seen, in text order.
                var rest = free.Where(room => string.CompareOrdinal(room.Number, after ?? "") > 0)
                    .OrderBy(room => room.Number, StringComparer.Ordinal).ToList();
                var page = rest.Take(int.Parse(limit)).ToList();
                return Results.Json(new
                {
                    checkIn, checkOut,
                    rooms = page.Select(room => new { number = room.Number, type = room.Type }),
                    next = rest.Count > page.Count ? page[^1].Number : null,
                });
            }
        });

        app.MapPost("/reservations", async (HttpRequest request) =>
        {
            if (!request.HasJsonContentType()) return Problem(400, "InvalidRequest", BodyDetail);
            JsonElement body;
            try
            {
                body = (await JsonDocument.ParseAsync(request.Body)).RootElement;
            }
            catch (JsonException)
            {
                return Problem(400, "InvalidRequest", BodyDetail);
            }
            string? Text(string field) => body.ValueKind == JsonValueKind.Object && body.TryGetProperty(field, out var value)
                && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;
            if (Fields.Any(field => Text(field) is null)) return Problem(400, "InvalidRequest", BodyDetail);
            if (ParseDate(Text("checkIn")) is not { } start || ParseDate(Text("checkOut")) is not { } end) return Problem(400, "InvalidDates", DateDetail);
            if (rooms.FirstOrDefault(room => room.Number == Text("room")) is not { } room) return Problem(400, "UnknownRoom", $"There is no room {Text("room")}.");

            // P11: a client may send Idempotency-Key, made once per booking and repeated on every attempt.
            // Without it the endpoint behaves exactly as in P10.
            var key = request.Headers["Idempotency-Key"].FirstOrDefault();
            if (key is { Length: 0 or > 100 }) return Problem(400, "InvalidRequest", "Idempotency-Key must be 1 to 100 characters.");
            var hash = RequestHash(Text("guestName")!, Text("guestEmail")!, Text("room")!, Text("checkIn")!, Text("checkOut")!);

            // Overlaps and dates in the wrong order are still decided by BookingService: the rule lives in one place.
            // P12c: the booking is a saga (hold, charge, confirm). It claims the key in its first step, in the same
            // transaction as the hold (P11's rules, Step 5's 422 included), and it empties the search cache itself
            // after each committed step that held a room or let one go.
            var guest = new Guest(Text("guestName")!, Text("guestEmail")!);
            var answer = ToHttp(saga.Book(guest, room, new DateRange(start, end), key, hash), request.HttpContext.Response);
            if (answer is IStatusCodeHttpResult { StatusCode: 201 })
                ownWrites.Remember(request.HttpContext.Response); // P12: her next reads go to the primary for a while
            return answer;
        });

        // P12: one reservation, the guest's booking page. It may be a moment old, so it reads the replica,
        // except for a guest who has just written: she reads the primary, which certainly has her change.
        // No guest name or email in it: an id is easy to guess (R101, R102, ...).
        app.MapGet("/reservations/{id}", (HttpRequest request, HttpResponse response, string id) =>
            Answered(response, reads(ownWrites.Choose(request), service => service.FindReservation(id) is { } found
                ? Results.Json(new
                {
                    id = found.Id,
                    room = found.Room.Number,
                    checkIn = found.Stay.CheckIn,
                    checkOut = found.Stay.CheckOut,
                    status = found.Status.ToString(),
                    specialRequest = found.SpecialRequest, // P12c Step 5
                    version = found.Version,
                })
                : Problem(404, "NotFound", $"There is no reservation {id}."))));

        // P12c Step 5: the guest's special request, with the version the client's copy was based on. Machine A
        // (this app) counts every change it accepts; a stale copy is refused and a clash is kept for the front desk.
        app.MapPut("/reservations/{id}/special-request", async (HttpRequest request, HttpResponse response, string id) =>
        {
            if (!request.HasJsonContentType()) return Problem(400, "InvalidRequest", EditDetail);
            JsonElement body;
            try
            {
                body = (await JsonDocument.ParseAsync(request.Body)).RootElement;
            }
            catch (JsonException)
            {
                return Problem(400, "InvalidRequest", EditDetail);
            }
            if (ParseEdit(body) is not { } edit) return Problem(400, "InvalidRequest", EditDetail);
            var answer = unitOfWork(service => EditToHttp(service.EditSpecialRequest(id, edit.Text, edit.BasedOn), id));
            if (answer is IStatusCodeHttpResult { StatusCode: 200 })
                ownWrites.Remember(response); // P12: her next read must show the new version, not the replica's old one
            return answer;
        });

        app.MapDelete("/reservations/{id}", (HttpResponse response, string id) =>
        {
            var answer = unitOfWork(service => service.Cancel(id)
                ? Results.NoContent()
                : Problem(404, "NotFound", $"There is no confirmed reservation {id}."));
            if (answer is IStatusCodeHttpResult { StatusCode: 204 })
            {
                cache.Invalidate(); // after the cancel is saved
                ownWrites.Remember(response); // a cancel is a write too
            }
            return answer;
        });
    }
}
