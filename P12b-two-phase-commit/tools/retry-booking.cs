#:property PublishAot=false
#:project ../HotelBooking/HotelBooking.csproj
// (A file-based app is set up for native AOT by default, which makes `dotnet run` restore the ILCompiler
// packages. This tool never needs a native build, so the first line turns that off. The second lets it use
// the app's own Retry helper, so the tool retries exactly as ADR-005 tells a client to.)
// tools/retry-booking.cs (P11): Maya's phone in a tunnel. It books once, gives up on an answer after
// 0.5 s, and tries again with backoff and jitter, always with the same Idempotency-Key, until it has an
// answer or 10 s have passed.
//   dotnet run tools/retry-booking.cs               -> Maya, R7, 12-14 November 2027
//   dotnet run tools/retry-booking.cs 2027-11-20    -> the same two nights from another day
// Start the app with HOTEL_SLOW_STEP=1 first, so every booking takes longer than the phone waits.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using HotelBooking.Api;

const string app = "http://localhost:5080";
var checkIn = DateOnly.ParseExact(args.Length > 0 ? args[0] : "2027-11-12", "yyyy-MM-dd", CultureInfo.InvariantCulture);
var json = $$"""{"guestName":"Maya","guestEmail":"maya@example.com","room":"R7","checkIn":"{{checkIn:yyyy-MM-dd}}","checkOut":"{{checkIn.AddDays(2):yyyy-MM-dd}}"}""";
// Made once, when Maya presses Book, and sent unchanged with every attempt at this booking.
var key = $"k-{Guid.NewGuid().ToString("N")[..8]}";

using var phone = new HttpClient { Timeout = TimeSpan.FromSeconds(0.5) };
var clock = Stopwatch.StartNew();
var attempt = 0;
Console.WriteLine($"Maya books R7 from {checkIn:yyyy-MM-dd} for two nights, Idempotency-Key {key}; the phone waits 0.5 s for an answer.");

var answer = Retry.WithBackoff(() =>
    {
        attempt++;
        var sentAt = clock.Elapsed.TotalSeconds;
        var request = new HttpRequestMessage(HttpMethod.Post, $"{app}/reservations")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
            Headers = { { "Idempotency-Key", key } },
        };
        try
        {
            var response = phone.Send(request);
            var body = new StreamReader(response.Content.ReadAsStream()).ReadToEnd();
            var line = $"attempt {attempt} sent at {sentAt:0.00} s: {(int)response.StatusCode} at {clock.Elapsed.TotalSeconds:0.00} s {body}";
            // A 5xx may be gone next time; a 4xx is a wrong request and would be wrong again.
            if ((int)response.StatusCode >= 500) throw new HttpRequestException(line);
            return line;
        }
        catch (TaskCanceledException)
        {
            Console.WriteLine($"attempt {attempt} sent at {sentAt:0.00} s: no answer by {clock.Elapsed.TotalSeconds:0.00} s");
            throw new TimeoutException("no answer");
        }
    },
    deadlineMs: 10_000,
    retryOn: failure => failure is TimeoutException or HttpRequestException,
    sleep: ms => { Console.WriteLine($"  waiting {ms} ms (random, up to the ceiling)"); Thread.Sleep(ms); });

Console.WriteLine(answer);
Console.WriteLine($"Answered after {attempt} attempt(s), {clock.Elapsed.TotalSeconds:0.00} s.");
