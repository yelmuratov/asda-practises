using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace HotelBooking.Payments.Internal;

// P12b: the payments database (db/payments.sql). The service only runs SQL, so the context maps no
// tables: it is how a request gets its own connection and transaction there.
public class PaymentsDb(DbContextOptions<PaymentsDb> options) : DbContext(options);

// P12b: takes deposits in the payments database, on the request's own PaymentsDb.
//
// Program.cs creates one per request, as it does a PostgresReservationStore. Nothing here commits: the
// unit of work decides that, for both databases together.
public class PostgresPaymentService(PaymentsDb db) : IPaymentService
{
    // The reservation this request took a deposit for. The unit of work reads it to know that the
    // request changed two databases, and names the two-phase commit after it.
    public string? TakenFor { get; private set; }

    public PaymentStatus TakeDeposit(string reservationId, string guestEmail, decimal stayPrice)
    {
        var deposit = Deposit.For(stayPrice);
        try
        {
            // The request's transaction here begins with its deposit, so a request that takes none (a
            // cancel, a retry answered from its key) never connects to the payments database.
            if (db.Database.CurrentTransaction is null) db.Database.BeginTransaction();
            // Only an account with enough money matches, so a guest who cannot pay changes nothing. The
            // CHECK (balance >= 0) would refuse it too; this way it is an answer, not an error.
            var taken = db.Database.ExecuteSql(
                $"UPDATE accounts SET balance = balance - {deposit} WHERE guest_email = {guestEmail} AND balance >= {deposit}");
            if (taken == 0) return PaymentStatus.Declined;
            db.Database.ExecuteSql(
                $"INSERT INTO payments (reservation_id, guest_email, amount) VALUES ({reservationId}, {guestEmail}, {deposit})");
        }
        catch (Exception error) when (DidNotAnswer(error))
        {
            // Stopped, or stopped answering: nothing is known about the money, so no booking.
            return PaymentStatus.Unavailable;
        }
        TakenFor = reservationId;
        return PaymentStatus.Paid;
    }

    // Whether the payments database could not be reached or stopped answering. Npgsql calls such a
    // failure transient. A statement PostgreSQL refused is not (that is a bug), and is not caught. EF
    // Core may wrap the failure, so the whole chain is searched, as in P11.
    private static bool DidNotAnswer(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
            if (error is NpgsqlException { IsTransient: true }) return true;
        return false;
    }
}
