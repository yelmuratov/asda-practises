#:property PublishAot=false
#:project ../HotelBooking/HotelBooking.csproj
// (The first line turns off native AOT, as in the other tools. The second gives the tool Npgsql, the
// PostgreSQL driver the app already uses, so nothing new is downloaded.)
// tools/commit-cost.cs (P12b Step 4): what two-phase commit costs on this laptop.
//
// The same small job, one row in the hotel database and one row in the payments database, done 200
// times each way, on scratch tables of its own:
//   one after the other   INSERT, COMMIT on hotel; then INSERT, COMMIT on payments
//   two-phase commit      INSERT on both; PREPARE TRANSACTION on both; the decision row; COMMIT PREPARED on both
// The two ways take turns, so a laptop that slows down halfway slows both alike. The first 20 of each are
// a warm-up and are not counted. The scratch tables are dropped at the end; the hotel's own tables are
// never touched.
//   dotnet run tools/commit-cost.cs     (HOTEL_DB_PORT and HOTEL_PAYMENTS_PORT override 15432 and 15434)
using System.Diagnostics;
using System.Globalization;
using Npgsql;

const int Rounds = 200;
const int WarmUp = 20;
var culture = CultureInfo.InvariantCulture;

// No transaction objects: every statement, BEGIN and COMMIT included, goes to the server as written, so
// what is timed is exactly the SQL below.
NpgsqlConnection Connect(string portVariable, string defaultPort, string database)
{
    var connection = new NpgsqlConnection(
        $"Host=localhost;Port={Environment.GetEnvironmentVariable(portVariable) ?? defaultPort};Database={database};Username=hotel;Password=hotel");
    connection.Open();
    return connection;
}

void Run(NpgsqlConnection connection, string sql, int? job = null)
{
    using var command = new NpgsqlCommand(sql, connection);
    if (job is not null) command.Parameters.AddWithValue("job", job.Value);
    command.ExecuteNonQuery();
}

void OneAfterTheOther(NpgsqlConnection hotel, NpgsqlConnection payments, int job)
{
    Run(hotel, "BEGIN");
    Run(hotel, "INSERT INTO cost_bookings VALUES (@job)", job);
    Run(hotel, "COMMIT");
    Run(payments, "BEGIN");
    Run(payments, "INSERT INTO cost_payments VALUES (@job)", job);
    Run(payments, "COMMIT");
}

void TwoPhase(NpgsqlConnection hotel, NpgsqlConnection payments, int job)
{
    Run(hotel, "BEGIN");
    Run(hotel, "INSERT INTO cost_bookings VALUES (@job)", job);
    Run(payments, "BEGIN");
    Run(payments, "INSERT INTO cost_payments VALUES (@job)", job);
    Run(hotel, $"PREPARE TRANSACTION 'cost-booking-{job}'");
    Run(payments, $"PREPARE TRANSACTION 'cost-payment-{job}'");
    Run(hotel, "INSERT INTO cost_decisions VALUES (@job, 'commit')", job);
    Run(hotel, $"COMMIT PREPARED 'cost-booking-{job}'");
    Run(payments, $"COMMIT PREPARED 'cost-payment-{job}'");
}

// A run stopped halfway can leave a promise behind, and a promise holds its table: DROP TABLE would wait
// for it for ever. Undo any the last run left.
void ForgetOldRuns(NpgsqlConnection connection)
{
    var gids = new List<string>();
    using (var command = new NpgsqlCommand("SELECT gid FROM pg_prepared_xacts WHERE gid LIKE 'cost-%'", connection))
    using (var reader = command.ExecuteReader())
        while (reader.Read()) gids.Add(reader.GetString(0));
    foreach (var gid in gids) Run(connection, $"ROLLBACK PREPARED '{gid}'");
}

// The median, and the 95th percentile: the time 190 of the 200 jobs stayed under.
(double Median, double P95) Summary(List<double> milliseconds)
{
    var ordered = milliseconds.Order().ToList();
    var middle = ordered.Count / 2;
    return ((ordered[middle - 1] + ordered[middle]) / 2, ordered[ordered.Count * 95 / 100 - 1]);
}

using var hotel = Connect("HOTEL_DB_PORT", "15432", "hotel");
using var payments = Connect("HOTEL_PAYMENTS_PORT", "15434", "payments");
ForgetOldRuns(hotel);
ForgetOldRuns(payments);
Run(hotel, "DROP TABLE IF EXISTS cost_bookings, cost_decisions");
Run(hotel, "CREATE TABLE cost_bookings (id int PRIMARY KEY)");
Run(hotel, "CREATE TABLE cost_decisions (id int PRIMARY KEY, decision text NOT NULL)");
Run(payments, "DROP TABLE IF EXISTS cost_payments");
Run(payments, "CREATE TABLE cost_payments (id int PRIMARY KEY)");

(string Name, Action<NpgsqlConnection, NpgsqlConnection, int> Job)[] ways = [("one after the other", OneAfterTheOther), ("two-phase commit", TwoPhase)];
var timings = ways.ToDictionary(way => way.Name, _ => new List<double>());
var job = 0;
for (var turn = 0; turn < WarmUp + Rounds; turn++)
{
    foreach (var (name, work) in ways)
    {
        job++;
        var started = Stopwatch.GetTimestamp();
        work(hotel, payments, job);
        if (turn >= WarmUp) timings[name].Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }
}

Run(hotel, "DROP TABLE cost_bookings, cost_decisions");
Run(payments, "DROP TABLE cost_payments");

Console.WriteLine($"Booking and deposit, {Rounds} times each way, after {WarmUp} to warm up:");
var medians = new Dictionary<string, double>();
foreach (var (name, _) in ways)
{
    var (median, p95) = Summary(timings[name]);
    medians[name] = median;
    Console.WriteLine($"  {name,-20} median {median.ToString("F1", culture)} ms   95th percentile {p95.ToString("F1", culture)} ms");
}
var extra = medians["two-phase commit"] - medians["one after the other"];
Console.WriteLine($"Two-phase commit adds {extra.ToString("F1", culture)} ms to the median booking ({(medians["two-phase commit"] / medians["one after the other"]).ToString("F1", culture)} times).");
