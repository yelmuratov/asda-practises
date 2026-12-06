#:property PublishAot=false
// (A file-based app is set up for native AOT by default, which makes `dotnet run` restore the ILCompiler
// packages. This tool never needs a native build, so the line above turns that off.)
// tools/burst.cs (P10): 30 bookings to the running app, one after another and as fast as it can, then
// GET /stats, to see what happens to 30 confirmation emails.
//   dotnet run tools/burst.cs              -> R7 and R8, one night each, 1-16 December 2026
//   dotnet run tools/burst.cs 2027-02      -> the same nights in another month
// Every booking is for a different room and night, so the booking rule (P09) refuses none of them:
// whatever goes wrong here happens to the emails, not to the rooms. Each run needs a month the earlier
// runs have not used, or every booking is a 409.
// Start the app with HOTEL_EMAIL_SECONDS=1 first, so the email takes as long as a real mail server.
// Only the standard library: the JSON is written as text and read with JsonDocument.
using System.Diagnostics;
using System.Text;
using System.Text.Json;

const string app = "http://localhost:5080";
const int bookings = 30;
var month = args.Length > 0 ? args[0] : "2026-12";

using var client = new HttpClient();
Console.WriteLine($"Sending {bookings} bookings for {month}, one after another...");
Console.WriteLine();

int accepted = 0, refused = 0, noEmail = 0;
var slowest = TimeSpan.Zero;
var total = Stopwatch.StartNew();
for (var number = 0; number < bookings; number++)
{
    var night = 1 + number / 2;
    var room = number % 2 == 0 ? "R7" : "R8";
    var json = $$"""{"guestName":"Guest {{night}}{{room}}","guestEmail":"guest{{night}}{{room}}@example.com","room":"{{room}}","checkIn":"{{month}}-{{night:00}}","checkOut":"{{month}}-{{night + 1:00}}"}""";
    var one = Stopwatch.StartNew();
    var response = await client.PostAsync($"{app}/reservations", new StringContent(json, Encoding.UTF8, "application/json"));
    var body = await response.Content.ReadAsStringAsync();
    one.Stop();
    if (one.Elapsed > slowest) slowest = one.Elapsed;
    if ((int)response.StatusCode == 201)
    {
        accepted++;
        // From P10 Step 4: a booking whose email the queue refused is still a 201, and says so.
        if (JsonDocument.Parse(body).RootElement.GetProperty("notificationFailed").GetBoolean()) noEmail++;
    }
    else
    {
        refused++;
        Console.WriteLine($"  {room} {month}-{night:00}: {(int)response.StatusCode} {body}");
    }
}
total.Stop();

Console.WriteLine($"Accepted: {accepted} (of them told notificationFailed: {noEmail})");
Console.WriteLine($"Refused:  {refused}");
Console.WriteLine($"Slowest booking: {slowest.TotalMilliseconds:0} ms");
Console.WriteLine($"Total: {total.Elapsed.TotalSeconds:0.0} s");
Console.WriteLine();
Console.WriteLine("GET /stats");
Console.WriteLine(await client.GetStringAsync($"{app}/stats"));
