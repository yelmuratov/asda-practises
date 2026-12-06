using System.ComponentModel.DataAnnotations.Schema;
using HotelBooking.Payments;
using HotelBooking.Reservations;
using HotelBooking.Rooms;
using Microsoft.EntityFrameworkCore;

namespace HotelBooking.Api;

// P12c: the states of a booking saga, as saga_runs.state spells them.
public static class SagaStates
{
    // A booking that goes well passes through these, in order...
    public const string RoomReserved = "room_reserved";
    public const string Charged = "charged";
    public const string Done = "done";

    // ...and one that was not made ends in these. They are about the money only: the hold was let go in the
    // transaction that decided "not booked".
    public const string Compensating = "compensating"; // a refund is owed and not given yet
    public const string Compensated = "compensated";
    public const string Stuck = "stuck";               // the card company refused the refund: a person must act

    // What a start drives on: everything that is neither finished nor waiting for a person.
    public static readonly IReadOnlyList<string> Unfinished = [RoomReserved, Charged, Compensating];
}

// P12c: what the guest is told, written down with the decision, so a repeat is told the same.
public enum Outcome
{
    Booked,
    DepositDeclined,
    // A charge followed by a refund is not "nothing was taken", which P12b's 409 Unavailable and 503 NotBooked
    // promised, so these two have titles of their own.
    RoomWithdrawn,
    DepositUnconfirmed,
}

// P12c: one row of saga_runs.
public record SagaRun(string ReservationId, string State, string GuestEmail, decimal Amount, string ChargeRequest,
    string? RefundRequest = null, Outcome? Outcome = null, string? Note = null);

// P12c: what a booking request is told. Exactly one of Outcome, InProgress, KeyReused and Refused is set.
public record SagaAnswer(string? ReservationId = null, Outcome? Outcome = null, bool InProgress = false, bool KeyReused = false,
    string? Refused = null)
{
    // The demo prints these: "Accepted R101", "Unavailable", "DepositDeclined R103".
    public override string ToString() =>
        Refused ?? (KeyReused ? "IdempotencyKeyReused"
            : InProgress ? $"BookingInProgress {ReservationId}"
            : Outcome == Api.Outcome.Booked ? $"Accepted {ReservationId}" : $"{Outcome} {ReservationId}");
}

// P12c: where the runs are kept, inside the step's own hotel transaction.
public interface ISagaLog
{
    void Start(SagaRun run);

    // The compare-and-set: writes run only if the stored state is still fromState. False: another driver moved it.
    bool Move(SagaRun run, string fromState);

    SagaRun? Find(string reservationId);
    IReadOnlyList<SagaRun> Unfinished();
}

// P12c: what one saga step works with: the reservations, the keys and the runs, all on one hotel transaction.
public record HotelWork(BookingService Service, IIdempotencyStore Keys, ISagaLog Runs);

// P12c: runs one step in one hotel transaction: committed when step returns, rolled back if it throws.
public delegate void Hotel(Action<HotelWork> step);

// P12c: another driver moved the run first; this one stops, and the run's row has the answer.
public class LostRaceException(string message) : Exception(message);

// P12c: the booking saga, orchestrated here (ADR-008). Three steps, each committed on its own system:
//   1. hold     the reservation as Pending, its run (room_reserved) and its key: one hotel transaction
//   2. charge   the deposit at the card company, under the request id c-R<n> made in step 1
//   3. confirm  Confirmed, the run done and the confirmation note: one hotel transaction
// When a later step is refused, the hold is let go and the key freed in the transaction that decides "not
// booked", and only then is the money put right: a refund r-R<n>, which may succeed, wait, or be refused.
// afterCharge is where Step 4's crash switch stops the app; roomsChanged is called after every committed step
// that held a room or let one go (the search cache).
public class BookingSaga(Hotel hotel, ICardCompany card, Action<string>? afterCharge = null, Action? roomsChanged = null)
{
    public SagaAnswer Book(Guest guest, Room room, DateRange stay, string? key = null, string requestHash = "")
    {
        var (run, answer) = InHotel(work => Hold(work, guest, room, stay, key, requestHash));
        if (run is null) return answer!; // refused, or a repeat: nothing to drive
        roomsChanged?.Invoke();
        Drive(run);
        return InHotel(work => Answer(work.Runs.Find(run.ReservationId), run.ReservationId));
    }

    // When the app starts, before it takes a request: every unfinished run, driven on from the state it is in,
    // by the same code a request runs. (reservation, state found, state now) for each.
    public IReadOnlyList<(string ReservationId, string Found, string Ended)> ResumeUnfinished()
    {
        var resumed = new List<(string, string, string)>();
        foreach (var run in InHotel(work => work.Runs.Unfinished()))
        {
            Drive(run);
            var now = InHotel(work => work.Runs.Find(run.ReservationId))
                ?? throw new InvalidOperationException($"The run of {run.ReservationId} is gone from saga_runs.");
            resumed.Add((run.ReservationId, run.State, now.State));
        }
        return resumed;
    }

    // ---- step 1, in the request's own transaction

    private static (SagaRun? Run, SagaAnswer? Answer) Hold(HotelWork work, Guest guest, Room room, DateRange stay, string? key, string requestHash)
    {
        if (key is not null)
        {
            var claim = work.Keys.Claim(key, requestHash);
            if (!claim.Claimed)
            {
                // P11: the same key on a different booking is a client bug; the same booking is a repeat.
                if (claim.StoredHash != requestHash) return (null, new SagaAnswer(KeyReused: true));
                var stored = claim.StoredReservationId ?? throw new InvalidOperationException($"The key {key} is claimed but names no booking.");
                return (null, Answer(work.Runs.Find(stored), stored));
            }
        }
        var held = work.Service.Hold(guest, room, stay);
        if (held.ReservationId is not { } id)
        {
            if (key is not null) work.Keys.Release(key); // refused before anything was written: a later attempt may try
            return (null, new SagaAnswer(Refused: held.Outcome));
        }
        // The amount and the charge's request id are decided once, here, and every retry sends the same.
        var run = new SagaRun(id, SagaStates.RoomReserved, guest.Email, Deposit.For(room.NightlyPrice * stay.Nights()), ChargeRequest: $"c-{id}");
        work.Runs.Start(run);
        if (key is not null) work.Keys.Complete(key, id);
        return (run, null);
    }

    // ---- steps 2 and 3, and the amends

    private void Drive(SagaRun run)
    {
        // Each step hands on the run as it now stands, so the next one starts from what this one decided.
        try
        {
            if (run.State == SagaStates.RoomReserved) run = Charge(run);
            if (run.State == SagaStates.Charged) run = Confirm(run);
            if (run.State == SagaStates.Compensating) Refund(run);
        }
        catch (LostRaceException)
        {
            // Another driver has this run; what it decided is in saga_runs.
        }
    }

    private SagaRun Charge(SagaRun run)
    {
        switch (card.Charge(run.ChargeRequest, run.ReservationId, run.GuestEmail, run.Amount))
        {
            case ChargeStatus.Charged:
                afterCharge?.Invoke(run.ChargeRequest);
                var charged = run with { State = SagaStates.Charged };
                hotel(work => Move(work, charged, SagaStates.RoomReserved));
                return charged;
            case ChargeStatus.Declined:
                // Nothing was taken, so nothing is owed: straight to compensated.
                return NotBooked(run with { State = SagaStates.Compensated, Outcome = Outcome.DepositDeclined }, SagaStates.RoomReserved);
            default:
                // No answer: nobody knows whether the money moved. The amends assume it did; a refund of a charge
                // the card company never received voids it instead.
                return NotBooked(run with { State = SagaStates.Compensating, Outcome = Outcome.DepositUnconfirmed, RefundRequest = $"r-{run.ReservationId}" },
                    SagaStates.RoomReserved);
        }
    }

    private SagaRun Confirm(SagaRun run)
    {
        var (decided, letGo) = InHotel(work =>
        {
            if (work.Service.CanConfirm(run.ReservationId))
            {
                var booked = run with { State = SagaStates.Done, Outcome = Outcome.Booked };
                Move(work, booked, SagaStates.Charged); // the step's first write
                work.Service.Confirm(run.ReservationId); // Confirmed, and the outbox note
                return (booked, false);
            }
            // The front desk says no: the room went out of service while the deposit was being taken.
            var withdrawn = run with { State = SagaStates.Compensating, Outcome = Outcome.RoomWithdrawn, RefundRequest = $"r-{run.ReservationId}" };
            DecideNotBooked(work, withdrawn, SagaStates.Charged);
            return (withdrawn, true);
        });
        if (letGo) roomsChanged?.Invoke();
        return decided;
    }

    private void Refund(SagaRun run)
    {
        var refundRequest = run.RefundRequest ?? $"r-{run.ReservationId}";
        switch (card.Refund(refundRequest, run.ChargeRequest, run.ReservationId, run.GuestEmail, run.Amount))
        {
            case RefundStatus.Refunded:
                hotel(work => Move(work, run with { State = SagaStates.Compensated }, SagaStates.Compensating));
                break;
            case RefundStatus.Refused:
                // Asking again will not help. Written down, so the in-tray shows it to a person.
                var note = $"refund {refundRequest} refused: the card is closed";
                hotel(work => Move(work, run with { State = SagaStates.Stuck, Note = note }, SagaStates.Compensating));
                break;
            default:
                // No answer: the run stays compensating, and the next start asks again with the same id.
                break;
        }
    }

    private SagaRun NotBooked(SagaRun decided, string fromState)
    {
        hotel(work => DecideNotBooked(work, decided, fromState));
        roomsChanged?.Invoke();
        return decided;
    }

    // "Not booked", in one transaction: the run's new state, the hold let go, the key freed. The room does not
    // wait for the refund: that is the card company's business, may take a while, and may be refused.
    private static void DecideNotBooked(HotelWork work, SagaRun decided, string fromState)
    {
        Move(work, decided, fromState);
        work.Service.Release(decided.ReservationId);
        work.Keys.ReleaseFor(decided.ReservationId);
    }

    // The compare-and-set, always a step's first write: if another driver got there first, the whole step
    // rolls back and this driver stops.
    private static void Move(HotelWork work, SagaRun run, string fromState)
    {
        if (!work.Runs.Move(run, fromState)) throw new LostRaceException($"{run.ReservationId} is no longer {fromState}.");
    }

    // What a request, or a repeat with the same key, is told about one run.
    private static SagaAnswer Answer(SagaRun? run, string reservationId) =>
        run is null ? new SagaAnswer(reservationId, Outcome.Booked) // a key from before the saga: P11's answer
        : run.Outcome is { } outcome ? new SagaAnswer(reservationId, outcome)
        : new SagaAnswer(reservationId, InProgress: true);

    // One hotel transaction that hands back an answer.
    private T InHotel<T>(Func<HotelWork, T> step)
    {
        T answer = default!;
        hotel(work => answer = step(work));
        return answer;
    }
}

// P12c: saga_runs in the hotel database, on the DbContext of the step's transaction. It takes any DbContext:
// it maps no tables and writes saga_runs with SQL of its own.
public class PostgresSagaLog(DbContext db) : ISagaLog
{
    private const string Columns = "reservation_id, state, guest_email, amount, charge_request, refund_request, outcome, note";

    public void Start(SagaRun run) =>
        db.Database.ExecuteSql(
            $"INSERT INTO saga_runs (reservation_id, state, guest_email, amount, charge_request) VALUES ({run.ReservationId}, {run.State}, {run.GuestEmail}, {run.Amount}, {run.ChargeRequest})");

    public bool Move(SagaRun run, string fromState) =>
        db.Database.ExecuteSql(
            $"""
            UPDATE saga_runs SET state = {run.State}, refund_request = {run.RefundRequest}, outcome = {run.Outcome?.ToString()}, note = {run.Note},
                updated_at = now()
            WHERE reservation_id = {run.ReservationId} AND state = {fromState}
            """) == 1;

    // AsEnumerable keeps EF Core from wrapping the SQL in a query of its own.
    public SagaRun? Find(string reservationId) =>
        db.Database.SqlQueryRaw<SagaRunRow>($"SELECT {Columns} FROM saga_runs WHERE reservation_id = {{0}}", reservationId)
            .AsEnumerable().Select(ToRun).FirstOrDefault();

    public IReadOnlyList<SagaRun> Unfinished() =>
        db.Database.SqlQueryRaw<SagaRunRow>($"SELECT {Columns} FROM saga_runs WHERE state IN ('room_reserved', 'charged', 'compensating') ORDER BY reservation_id")
            .AsEnumerable().Select(ToRun).ToList();

    private static SagaRun ToRun(SagaRunRow row) =>
        new(row.ReservationId, row.State, row.GuestEmail, row.Amount, row.ChargeRequest, row.RefundRequest,
            row.Outcome is null ? null : Enum.Parse<Outcome>(row.Outcome), row.Note);
}

// P12c: one row of saga_runs as EF Core's SqlQuery reads it.
public class SagaRunRow
{
    [Column("reservation_id")] public required string ReservationId { get; init; }
    [Column("state")] public required string State { get; init; }
    [Column("guest_email")] public required string GuestEmail { get; init; }
    [Column("amount")] public decimal Amount { get; init; }
    [Column("charge_request")] public required string ChargeRequest { get; init; }
    [Column("refund_request")] public string? RefundRequest { get; init; }
    [Column("outcome")] public string? Outcome { get; init; }
    [Column("note")] public string? Note { get; init; }
}

// P12c: saga_runs in a dictionary, for the demo, the race and the tests.
public class InMemorySagaLog : ISagaLog
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, SagaRun> _runs = [];

    public void Start(SagaRun run)
    {
        lock (_gate) _runs.Add(run.ReservationId, run);
    }

    public bool Move(SagaRun run, string fromState)
    {
        lock (_gate)
        {
            if (!_runs.TryGetValue(run.ReservationId, out var stored) || stored.State != fromState) return false;
            _runs[run.ReservationId] = run;
            return true;
        }
    }

    public SagaRun? Find(string reservationId)
    {
        lock (_gate) return _runs.GetValueOrDefault(reservationId);
    }

    public IReadOnlyList<SagaRun> Unfinished()
    {
        lock (_gate) return _runs.Values.Where(run => SagaStates.Unfinished.Contains(run.State)).OrderBy(run => run.ReservationId, StringComparer.Ordinal).ToList();
    }
}
