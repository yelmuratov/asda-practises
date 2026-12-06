using HotelBooking.Reservations;

namespace HotelBooking.Tests;

// P12c Step 5: comparing two version vectors, counter by counter.
public class VersionTests
{
    private static Dictionary<string, int> V(params (string Machine, int Count)[] counters) =>
        counters.ToDictionary(counter => counter.Machine, counter => counter.Count);

    [Fact]
    public void An_edit_that_saw_exactly_what_is_stored_is_the_same() =>
        Assert.Equal(Comparison.Same, Versions.Compare(V(("A", 2), ("B", 1)), V(("A", 2), ("B", 1))));

    [Fact]
    public void An_edit_that_missed_a_stored_change_is_older() =>
        Assert.Equal(Comparison.Older, Versions.Compare(V(("A", 1), ("B", 1)), V(("A", 2), ("B", 1))));

    [Fact]
    public void An_edit_that_saw_everything_and_more_is_newer_and_moves_this_machine_on()
    {
        var basedOn = V(("A", 1), ("B", 1)); // the tablet saw A's change, then made one of its own
        var stored = V(("A", 1));

        Assert.Equal(Comparison.Newer, Versions.Compare(basedOn, stored));
        Assert.Equal(V(("A", 2), ("B", 1)), Versions.Advance(basedOn, stored));
    }

    // The tablet's {"B":1} has no A at all: a machine missing from one side counts as 0 there.
    [Fact]
    public void Two_edits_that_never_saw_each_other_clash() =>
        Assert.Equal(Comparison.Clash, Versions.Compare(V(("B", 1)), V(("A", 1))));
}
