#:property PublishAot=false
// (A file-based app is set up for native AOT by default, which makes `dotnet run` restore the ILCompiler
// packages. This tool never needs a native build, so the line above turns that off.)
// tools/race-http.cs (P09): Maya and Omar book R7 for the same nights at the same moment, through the
// running app, and the tool prints what each of them was told.
//   dotnet run tools/race-http.cs                          -> both bookings to http://localhost:5080
//   dotnet run tools/race-http.cs http://localhost:5081    -> Omar's booking to a second copy of the app
// Start the app with HOTEL_SLOW_STEP=1 first: every booking then waits 1 s between its check and its save,
// so both bookings are inside that gap together on every run instead of once in a few thousand.
// Omar is sent 0.5 s after Maya. That fixes who reaches the save first, so every run prints the same
// order; it is not what makes the double booking possible.
// The JSON bodies are written as text, so the tool needs only the standard library.
using System.Diagnostics;
using System.Text;

const string mayaApp = "http://localhost:5080";
var omarApp = args.Length > 0 ? args[0] : mayaApp;
const string maya = """{"guestName":"Maya","guestEmail":"maya@example.com","room":"R7","checkIn":"2026-11-12","checkOut":"2026-11-14"}""";
const string omar = """{"guestName":"Omar","guestEmail":"omar@example.com","room":"R7","checkIn":"2026-11-12","checkOut":"2026-11-14"}""";

using var client = new HttpClient();
// Warm-up: the first request to a freshly started app also pays for its connection pool and JIT, which
// could take longer than Maya's head start. GET /stats books nothing, so the race itself is unchanged.
await client.GetStringAsync($"{mayaApp}/stats");
if (omarApp != mayaApp) await client.GetStringAsync($"{omarApp}/stats");

Console.WriteLine("Maya and Omar book R7 for 2026-11-12 to 2026-11-14 at the same moment.");
if (omarApp != mayaApp) Console.WriteLine($"Maya -> {mayaApp}, Omar -> {omarApp}");
Console.WriteLine();

var clock = Stopwatch.StartNew();
// Both bookings are started before either answer is awaited: that is what "at the same moment" means here.
var mayaAnswer = Book(mayaApp, maya);
var omarAnswer = Later(500, () => Book(omarApp, omar));
var answers = await Task.WhenAll(mayaAnswer, omarAnswer);

Console.WriteLine($"Maya -> {answers[0]}");
Console.WriteLine($"Omar -> {answers[1]}");
Console.WriteLine();
var accepted = answers.Count(answer => answer.Contains(" 201 "));
Console.WriteLine($"Accepted bookings for R7 on 12-14 Nov: {accepted}");
Console.WriteLine(accepted > 1
    ? "DOUBLE BOOKED: R7 was sold twice for the same nights."
    : "CORRECT: one booking was accepted and the other was refused.");

async Task<string> Book(string app, string json)
{
    var response = await client.PostAsync($"{app}/reservations", new StringContent(json, Encoding.UTF8, "application/json"));
    var body = await response.Content.ReadAsStringAsync();
    return $"after {clock.Elapsed.TotalSeconds:0.00} s: {(int)response.StatusCode} {response.ReasonPhrase} {body}";
}

async Task<string> Later(int milliseconds, Func<Task<string>> book)
{
    await Task.Delay(milliseconds);
    return await book();
}
