using System.Data.Common;
using Npgsql;

namespace HotelBooking.Api;

// P12b: one database in a two-phase commit, holding one request's open transaction.
public interface IParticipant
{
    // "booking" or "payment": the first half of every global transaction name, booking-R101.
    string Name { get; }

    // Phase one: keep the work, keep the locks, and promise to finish it. False is a no.
    bool Prepare(string gid);

    // Phase two: finish a promise. False when the database could not be told; it is then finished by
    // hand, never undone.
    bool CommitPrepared(string gid);

    // Undo a promise, or do nothing if there is none under this name.
    void RollbackPrepared(string gid);
}

// P12b: the coordinator's notebook. Write answers whether the decision is certainly written.
public interface IDecisionLog
{
    bool Write(string transaction, string decision);
}

public enum Outcome
{
    Committed,
    Aborted,
}

// P12b: the decision may or may not be written, so nobody may finish the two promises but a person who
// has read the decisions table.
public class DecisionNotWrittenException(string transaction)
    : Exception($"The decision for {transaction} may not be written; both databases stay prepared.");

// P12b: the app as the coordinator of a two-phase commit (ADR-007).
//
// betweenPhases runs after the decision is written and before anybody is told; Program.cs uses it to
// crash the app on purpose (HOTEL_CRASH_BETWEEN_PHASES, Step 5).
public class TwoPhaseCommit(IDecisionLog log, Action<string>? betweenPhases = null)
{
    // Commits the work every participant holds for this transaction (the reservation id, R101), or none
    // of it. Each participant's global transaction is "<its name>-<transaction>": booking-R101.
    public Outcome Commit(string transaction, IReadOnlyList<IParticipant> participants)
    {
        // Phase one: everybody promises, or nobody commits.
        var asked = new List<IParticipant>();
        foreach (var participant in participants)
        {
            asked.Add(participant);
            if (!participant.Prepare(Gid(participant, transaction)))
            {
                Abort(transaction, asked);
                return Outcome.Aborted;
            }
        }

        // The decision, in a transaction of its own, before anybody is told. From here on it cannot change.
        // If it cannot be written, nobody knows whether it was: both stay prepared, and a person decides.
        if (!log.Write(transaction, "commit"))
        {
            var names = string.Join(" and ", participants.Select(participant => Gid(participant, transaction)));
            Console.WriteLine($"Not finished: {names} are prepared and the decision for {transaction} may not be written; "
                + "read the decisions table and finish both by hand (docs/two-databases.md).");
            throw new DecisionNotWrittenException(transaction);
        }
        betweenPhases?.Invoke(transaction);

        // Phase two. A participant that promised may not refuse, and the decision may not be taken back:
        // one that cannot be told now is finished later, by hand, and never undone.
        foreach (var participant in participants)
        {
            var gid = Gid(participant, transaction);
            if (!participant.CommitPrepared(gid))
                Console.WriteLine($"Not finished: COMMIT PREPARED '{gid}' did not go through. The decision is commit, "
                    + "so finish it by hand (docs/two-databases.md).");
        }
        return Outcome.Committed;
    }

    private static string Gid(IParticipant participant, string transaction) => $"{participant.Name}-{transaction}";

    private void Abort(string transaction, List<IParticipant> asked)
    {
        // Nobody was told to commit, so undoing is safe. The row is for people reading the notebook; the
        // answer would be the same without it, because "commit" is always written before anybody is told.
        log.Write(transaction, "abort");
        // Every participant that was asked, the one that said no included: if its answer was lost on the
        // way back, its promise may have landed. A participant knows when it has nothing to undo.
        foreach (var participant in asked) participant.RollbackPrepared(Gid(participant, transaction));
    }
}

// P12b: one PostgreSQL database in a two-phase commit.
//
// connection is the request's own connection there, in the middle of its transaction: PREPARE TRANSACTION
// turns that transaction into a promise. finishing is the coordinator's own way in to the same database:
// COMMIT PREPARED may not run inside a transaction block, and must never wait for a connection a request
// is still holding.
public class PostgresParticipant(string name, DbConnection connection, NpgsqlDataSource finishing) : IParticipant
{
    // "prepared transaction ... does not exist": the promise never landed.
    private const string UndefinedObject = "42704";

    // True when PostgreSQL itself answered PREPARE with an error. Then this request made no promise, and
    // the name may even be somebody else's (42710, "already in use"), so it must not be undone.
    private bool _answeredNo;

    public string Name => name;

    public bool Prepare(string gid)
    {
        try
        {
            // gid is built from a reservation id the sequence handed out (R101), never from a request.
            using var command = connection.CreateCommand();
            command.CommandText = $"PREPARE TRANSACTION '{gid}'";
            command.ExecuteNonQuery();
            return true;
        }
        catch (NpgsqlException error)
        {
            // SQLSTATE classes 08 (connection) and 57 (operator intervention, e.g. shutting down) mean the
            // answer never really came; any other is PostgreSQL saying no.
            _answeredNo = error is PostgresException { SqlState: var state }
                && !state.StartsWith("08", StringComparison.Ordinal) && !state.StartsWith("57", StringComparison.Ordinal);
            Console.WriteLine($"{gid} did not promise ({PostgresMessages.OneLine(error)}).");
            return false;
        }
    }

    public bool CommitPrepared(string gid)
    {
        try
        {
            Finish($"COMMIT PREPARED '{gid}'");
            return true;
        }
        catch (NpgsqlException error)
        {
            Console.WriteLine($"COMMIT PREPARED '{gid}' failed ({PostgresMessages.OneLine(error)}).");
            return false;
        }
    }

    public void RollbackPrepared(string gid)
    {
        // A no said out loud means no promise of ours under this name. Only a lost answer can hide one.
        if (_answeredNo) return;
        try
        {
            Finish($"ROLLBACK PREPARED '{gid}'");
        }
        catch (NpgsqlException error)
        {
            if (error is PostgresException { SqlState: UndefinedObject }) return; // it never promised
            Console.WriteLine($"Not finished: ROLLBACK PREPARED '{gid}' failed ({PostgresMessages.OneLine(error)}); undo it by hand.");
        }
    }

    // One statement on a connection of the coordinator's own, outside any transaction block.
    private void Finish(string statement)
    {
        using var own = finishing.OpenConnection();
        using var command = new NpgsqlCommand(statement, own);
        command.ExecuteNonQuery();
    }
}

// P12b: the coordinator's notebook in the hotel database: the decisions table (db/init.sql). Each
// decision is its own short transaction on a connection of the coordinator's own, so it is committed,
// and readable by anybody, before either database is told to finish.
public class PostgresDecisionLog(NpgsqlDataSource notebook) : IDecisionLog
{
    public bool Write(string transaction, string decision)
    {
        try
        {
            using var connection = notebook.OpenConnection();
            using var command = new NpgsqlCommand("INSERT INTO decisions (reservation_id, decision) VALUES (@id, @decision)", connection);
            command.Parameters.AddWithValue("id", transaction);
            command.Parameters.AddWithValue("decision", decision);
            command.ExecuteNonQuery(); // one statement outside a transaction block: committed when it returns
            return true;
        }
        catch (NpgsqlException error)
        {
            Console.WriteLine($"The decision {decision} for {transaction} was not written ({PostgresMessages.OneLine(error)}).");
            return false;
        }
    }
}

// P12b: an Npgsql error as one line for the app's log: PostgreSQL's code and message when PostgreSQL
// answered, the deepest cause when it did not (a refused connection, a timeout).
public static class PostgresMessages
{
    public static string OneLine(Exception error) => error is PostgresException postgres
        ? $"{postgres.SqlState}: {postgres.MessageText}"
        : error.GetBaseException().Message.ReplaceLineEndings(" ");
}
