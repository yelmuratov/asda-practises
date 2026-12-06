using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HotelBooking.Notifications;
using HotelBooking.Reservations;
using HotelBooking.Rooms;

namespace HotelBooking.Api;

// Runs one request's work with a BookingService and the idempotency keys, then saves whatever changed
// (the unit of work). P11: in one transaction, committed only when the answer is not an error.
public delegate IResult UnitOfWork(Func<BookingService, IIdempotencyStore, IResult> work);

// The HTTP API: three endpoints that turn HTTP requests into BookingService calls and back, and
// GET /stats with what the searches cost (P08) and, when the app has one, the confirmation queue's counters (P10).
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

    // Turns a booking answer into an HTTP status code and a JSON body (L04).
    private static IResult ToHttp(BookingResult result) => result.Outcome switch
    {
        "Accepted" => Results.Json(new { id = result.ReservationId, status = "Confirmed", notificationFailed = result.NotificationFailed }, statusCode: 201),
        "Unavailable" => Problem(409, "Unavailable", "The room is booked for at least one night of this stay."),
        // P12b: the deposit. Nothing is booked and nothing is taken in either case.
        "DepositDeclined" => Problem(402, "DepositDeclined", "The deposit for this stay could not be taken."),
        "PaymentsUnavailable" => Problem(503, "NotBooked", "The payments database did not answer, so nothing was booked."),
        _ => Problem(400, "InvalidDates", "checkOut must be after checkIn."),
    };

    // Says which database answered, then gives the answer.
    private static IResult Answered(HttpResponse response, ReadAnswer read)
    {
        response.Headers[ReadFromHeader] = read.From == ReadFrom.Primary ? "primary" : "replica";
        return read.Result;
    }

    public static void Map(WebApplication app, IReadOnlyList<Room> rooms, UnitOfWork unitOfWork, ReadWork reads, ReadYourWrites ownWrites,
        Stats stats, AvailabilityCache cache, ICountingNotificationSender? notifications = null)
    {
        // The contract itself, so a client can read it from the running app.
        app.MapGet("/openapi.yaml", () => Results.Text(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "openapi.yaml")), "application/yaml"));

        app.MapGet("/stats", () => Results.Json(stats.Answer(notifications?.Counts())));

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
            var guest = new Guest(Text("guestName")!, Text("guestEmail")!);
            var answer = unitOfWork((service, keys) =>
            {
                if (key is null) return ToHttp(service.Reserve(guest, room, new DateRange(start, end)));

                // 1. Claim the key, in the same transaction as the booking.
                var claim = keys.Claim(key, hash);
                if (!claim.Claimed)
                {
                    // Step 5: the same key on a different booking is a client bug (a key kept after the form
                    // changed, a retry loop that rebuilds the body). Say so, rather than answer the old booking
                    // as if it were this one, or book this one under a key that already means something else.
                    if (claim.StoredHash != hash)
                        return Problem(422, "IdempotencyKeyReused", "This Idempotency-Key was already used for a different booking.");
                    // Seen before: do not book again, answer what the first attempt was answered.
                    // In PostgreSQL a claimed key is only visible once its booking is committed (a second
                    // claim waits for the first transaction), so it always names a reservation.
                    if (claim.StoredReservationId is not { } storedId)
                        throw new InvalidOperationException($"The key {key} is claimed but names no booking.");
                    return ToHttp(new BookingResult("Accepted", storedId, claim.StoredNotificationFailed));
                }
                // 2. A new key: book exactly as P10 did.
                var booking = service.Reserve(guest, room, new DateRange(start, end));
                // 3. Store the answer under the key, or give the key back if the booking was refused.
                if (booking is { Outcome: "Accepted", ReservationId: { } id }) keys.Complete(key, id, booking.NotificationFailed);
                else keys.Release(key);
                return ToHttp(booking);
            });
            // Invalidate only after the unit of work, when the booking is saved in PostgreSQL. Raised earlier,
            // a search in between could store the old answer under the new version. 409 and 400 changed nothing.
            if (answer is IStatusCodeHttpResult { StatusCode: 201 })
            {
                cache.Invalidate();
                ownWrites.Remember(request.HttpContext.Response); // P12: her next reads go to the primary for a while
            }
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
                })
                : Problem(404, "NotFound", $"There is no reservation {id}."))));

        app.MapDelete("/reservations/{id}", (HttpResponse response, string id) =>
        {
            var answer = unitOfWork((service, _) => service.Cancel(id)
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
