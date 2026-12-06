namespace HotelBooking.Reservations;

// P12c Step 5: how the version an edit was based on stands against the stored one.
public enum Comparison
{
    Same,  // the edit saw exactly what is stored
    Older, // the edit missed a change that is stored: refuse it
    Newer, // the edit saw everything stored, and changes of its own
    Clash, // each side has a change the other never saw: keep both
}

// P12c Step 5: version vectors. A version counts, for each machine, how many changes it has made to one
// special request: {"A":1,"B":1}. A machine missing from a version counts as 0 there.
public static class Versions
{
    // This app's name. Two copies of the app on one database are still one machine: they share one copy of
    // every booking, so they share one counter. The front desk's tablet, which keeps its own copy when the
    // Wi-Fi drops, is machine B.
    public const string Machine = "A";

    // Counter by counter, never by a clock.
    public static Comparison Compare(IReadOnlyDictionary<string, int> basedOn, IReadOnlyDictionary<string, int> stored)
    {
        var machines = basedOn.Keys.Union(stored.Keys).ToList();
        var behind = machines.Any(machine => basedOn.GetValueOrDefault(machine) < stored.GetValueOrDefault(machine));
        var ahead = machines.Any(machine => basedOn.GetValueOrDefault(machine) > stored.GetValueOrDefault(machine));
        return (behind, ahead) switch
        {
            (false, false) => Comparison.Same,
            (true, false) => Comparison.Older,
            (false, true) => Comparison.Newer,
            _ => Comparison.Clash,
        };
    }

    // The version after this machine accepts an edit: every change either side has seen, plus one of its own.
    // Sorted by machine, so the same version is always written the same way.
    public static IReadOnlyDictionary<string, int> Advance(IReadOnlyDictionary<string, int> basedOn, IReadOnlyDictionary<string, int> stored,
        string machine = Machine)
    {
        var merged = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var name in basedOn.Keys.Union(stored.Keys))
            merged[name] = Math.Max(basedOn.GetValueOrDefault(name), stored.GetValueOrDefault(name));
        merged[machine] = merged.GetValueOrDefault(machine) + 1;
        return merged;
    }
}

// P12c Step 5: a reservation's special request as an edit finds it, locked until the edit's transaction ends.
public record SpecialRequestState(ReservationStatus Status, string? Text, IReadOnlyDictionary<string, int> Version);

// P12c Step 5: what happened to one edit: Applied (with what is stored now), Stale, Clash, Ahead or NotFound.
public record SpecialRequestEdit(string Outcome, string? Text = null, IReadOnlyDictionary<string, int>? Version = null);

// P12c Step 5: two edits kept side by side for the front desk.
public record Clash(string ReservationId, string? KeptRequest, IReadOnlyDictionary<string, int> KeptVersion,
    string? OtherRequest, IReadOnlyDictionary<string, int> OtherVersion);
