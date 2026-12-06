using Npgsql;

namespace HotelBooking.Payments.Internal;

// P12c: the card company, played by the payments database (docker-compose.yml, 15434). Each call is one
// transaction on a connection of its own, committed before it answers: nothing waits for the hotel.
// The charges table is its memory: one row per request id, written with the money, so a repeat is
// answered from the row.
public class PostgresCardCompany(NpgsqlDataSource database) : ICardCompany
{
    public ChargeStatus Charge(string requestId, string reservationId, string guestEmail, decimal amount)
    {
        try
        {
            return InOneTransaction(connection =>
            {
                // The id first. Seen before (a charge, a decline, or a void a refund left): answer from it.
                if (!Claim(connection, requestId, reservationId, guestEmail, "charge", amount))
                    return Recorded(connection, requestId) == "charge" ? ChargeStatus.Charged : ChargeStatus.Declined;
                // Then the money: only from an open card that has enough.
                var taken = Execute(connection,
                    "UPDATE accounts SET balance = balance - @amount WHERE guest_email = @guest AND NOT closed AND balance >= @amount",
                    ("amount", amount), ("guest", guestEmail));
                if (taken == 1) return ChargeStatus.Charged;
                // A decline is kept under the id too, so the same id is declined for ever.
                Execute(connection, "UPDATE charges SET kind = 'declined', amount = 0 WHERE request_id = @id", ("id", requestId));
                return ChargeStatus.Declined;
            });
        }
        catch (Exception error) when (NoAnswer(error))
        {
            return ChargeStatus.Unavailable;
        }
    }

    public RefundStatus Refund(string requestId, string chargeRequest, string reservationId, string guestEmail, decimal amount)
    {
        try
        {
            return InOneTransaction(connection =>
            {
                // 1. Void the charge's id if it is not there. A charge still on its way then meets the void and
                //    is declined, so a refund can never come before a charge that lands after it.
                if (Claim(connection, chargeRequest, reservationId, guestEmail, "void", 0)) return RefundStatus.Refunded;
                if (Recorded(connection, chargeRequest) != "charge") return RefundStatus.Refunded; // nothing was taken
                // 2. The refund's own id: seen before means it was already given back.
                if (!Claim(connection, requestId, reservationId, guestEmail, "refund", amount)) return RefundStatus.Refunded;
                // 3. The money back, to an open card only. A closed one: no refund row may stay, so throw and roll back.
                var given = Execute(connection, "UPDATE accounts SET balance = balance + @amount WHERE guest_email = @guest AND NOT closed",
                    ("amount", amount), ("guest", guestEmail));
                if (given == 0) throw new RefundRefusedException();
                return RefundStatus.Refunded;
            });
        }
        catch (RefundRefusedException)
        {
            return RefundStatus.Refused;
        }
        catch (Exception error) when (NoAnswer(error))
        {
            return RefundStatus.Unavailable;
        }
    }

    private class RefundRefusedException : Exception;

    // Writes the decision for a new request id; false if the id was there already.
    private static bool Claim(NpgsqlConnection connection, string requestId, string reservationId, string guestEmail, string kind, decimal amount)
    {
        using var command = new NpgsqlCommand(
            "INSERT INTO charges (request_id, reservation_id, guest_email, kind, amount) VALUES (@id, @reservation, @guest, @kind, @amount)"
            + " ON CONFLICT (request_id) DO NOTHING", connection);
        command.Parameters.AddWithValue("id", requestId);
        command.Parameters.AddWithValue("reservation", reservationId);
        command.Parameters.AddWithValue("guest", guestEmail);
        command.Parameters.AddWithValue("kind", kind);
        command.Parameters.AddWithValue("amount", amount);
        return command.ExecuteNonQuery() == 1;
    }

    private static string? Recorded(NpgsqlConnection connection, string requestId)
    {
        using var command = new NpgsqlCommand("SELECT kind FROM charges WHERE request_id = @id", connection);
        command.Parameters.AddWithValue("id", requestId);
        return command.ExecuteScalar() as string;
    }

    private static int Execute(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command.ExecuteNonQuery();
    }

    // Committed when work returns; an exception leaves it uncommitted, and closing the connection rolls it back.
    private T InOneTransaction<T>(Func<NpgsqlConnection, T> work)
    {
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var answer = work(connection);
        transaction.Commit();
        return answer;
    }

    // No answer at all (no SQLSTATE: refused, timed out), or the server saying it cannot work right now
    // (class 08 connection, class 57 shutting down or starting up). Anything else is a real fault: a 500.
    private static bool NoAnswer(Exception error)
    {
        for (var cause = error; cause is not null; cause = cause.InnerException)
        {
            if (cause is NpgsqlException npgsql)
                return npgsql.SqlState is not { } state || state.StartsWith("08", StringComparison.Ordinal) || state.StartsWith("57", StringComparison.Ordinal);
        }
        return false;
    }
}
