using HotelBooking.Api;

namespace HotelBooking.Tests;

// P12b: a database in a two-phase commit that only writes down, as SQL, what it was asked, and votes as told.
public class RecordingDatabase(string name, List<string> events, bool votesYes = true) : IParticipant
{
    public string Name => name;

    public bool Prepare(string gid)
    {
        events.Add($"PREPARE TRANSACTION '{gid}'");
        return votesYes;
    }

    public bool CommitPrepared(string gid)
    {
        events.Add($"COMMIT PREPARED '{gid}'");
        return true;
    }

    public void RollbackPrepared(string gid) => events.Add($"ROLLBACK PREPARED '{gid}'");
}

// P12b: the coordinator's notebook as a list.
public class RecordingLog(List<string> events) : IDecisionLog
{
    public bool Write(string transaction, string decision)
    {
        events.Add($"decisions: {transaction} {decision}");
        return true;
    }
}

// P12b: the protocol itself, in order, with no database. The order is the whole point: every promise
// before the decision, the decision before anybody is told, and nobody told to commit after a no.
public class TwoPhaseCommitTests
{
    [Fact]
    public void The_decision_is_written_before_anybody_is_told_to_commit()
    {
        var events = new List<string>();
        var coordinator = new TwoPhaseCommit(new RecordingLog(events));

        var outcome = coordinator.Commit("R101", [new RecordingDatabase("booking", events), new RecordingDatabase("payment", events)]);

        Assert.Equal(Outcome.Committed, outcome);
        Assert.Equal(
        [
            "PREPARE TRANSACTION 'booking-R101'",
            "PREPARE TRANSACTION 'payment-R101'",
            "decisions: R101 commit",
            "COMMIT PREPARED 'booking-R101'",
            "COMMIT PREPARED 'payment-R101'",
        ], events);
    }

    [Fact]
    public void A_no_from_payments_undoes_the_promise_of_bookings()
    {
        var events = new List<string>();
        var coordinator = new TwoPhaseCommit(new RecordingLog(events));

        var outcome = coordinator.Commit("R101",
            [new RecordingDatabase("booking", events), new RecordingDatabase("payment", events, votesYes: false)]);

        Assert.Equal(Outcome.Aborted, outcome);
        // Payments is asked to undo too: its answer may have been lost on the way back after its promise
        // landed. Nobody is ever told to commit.
        Assert.Equal(
        [
            "PREPARE TRANSACTION 'booking-R101'",
            "PREPARE TRANSACTION 'payment-R101'",
            "decisions: R101 abort",
            "ROLLBACK PREPARED 'booking-R101'",
            "ROLLBACK PREPARED 'payment-R101'",
        ], events);
    }
}
