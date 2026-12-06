namespace HotelBooking.Payments.Internal;

// P12c: the card company in dictionaries, for the demo, the race and the tests. It gives the same answers as
// PostgresCardCompany: one decision per request id, and a refund of a charge it never saw voids that id.
public class InMemoryCardCompany(IReadOnlyDictionary<string, decimal> balances, IEnumerable<string>? closed = null) : ICardCompany
{
    // The four guests' cards, as db/payments.sql creates them.
    public static readonly IReadOnlyDictionary<string, decimal> StartingBalances = new Dictionary<string, decimal>
    {
        ["maya@example.com"] = 500,
        ["omar@example.com"] = 500,
        ["nora@example.com"] = 500,
        ["ali@example.com"] = 100,
    };

    // Bookings run on several threads; one lock makes each call whole, as one transaction does.
    private readonly Lock _gate = new();

    // A copy: spending here never changes the dictionary it was given.
    public Dictionary<string, decimal> Balances { get; } = new(balances);

    public HashSet<string> Closed { get; } = [.. closed ?? []];

    // Request id -> what was decided: charge, declined, refund or void, and the amount.
    public Dictionary<string, (string Kind, decimal Amount)> Charges { get; } = [];

    // Every call in order, repeats included: what a test reads.
    public List<string> Calls { get; } = [];

    public ChargeStatus Charge(string requestId, string reservationId, string guestEmail, decimal amount)
    {
        lock (_gate)
        {
            Calls.Add($"charge {requestId}");
            if (Charges.TryGetValue(requestId, out var decided))
                return decided.Kind == "charge" ? ChargeStatus.Charged : ChargeStatus.Declined;
            if (Closed.Contains(guestEmail) || Balances.GetValueOrDefault(guestEmail) < amount)
            {
                Charges[requestId] = ("declined", 0);
                return ChargeStatus.Declined;
            }
            Balances[guestEmail] -= amount;
            Charges[requestId] = ("charge", amount);
            return ChargeStatus.Charged;
        }
    }

    public RefundStatus Refund(string requestId, string chargeRequest, string reservationId, string guestEmail, decimal amount)
    {
        lock (_gate)
        {
            Calls.Add($"refund {requestId}");
            if (!Charges.TryGetValue(chargeRequest, out var charged))
            {
                Charges[chargeRequest] = ("void", 0);
                return RefundStatus.Refunded;
            }
            if (charged.Kind != "charge" || Charges.ContainsKey(requestId)) return RefundStatus.Refunded;
            if (Closed.Contains(guestEmail)) return RefundStatus.Refused;
            Balances[guestEmail] += amount;
            Charges[requestId] = ("refund", amount);
            return RefundStatus.Refunded;
        }
    }
}
