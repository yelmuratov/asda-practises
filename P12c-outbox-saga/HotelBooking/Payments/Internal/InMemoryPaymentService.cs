namespace HotelBooking.Payments.Internal;

// P12b: the payments database in a dictionary, for the demo, the race and the tests.
//
// It has no transactions, like InMemoryReservationStore: a deposit taken for a booking that the store
// then refuses stays taken here. In PostgreSQL the unit of work rolls the two back together.
public class InMemoryPaymentService(IReadOnlyDictionary<string, decimal> balances) : IPaymentService
{
    // The four guests' accounts, as db/payments.sql opens them in the payments database.
    public static readonly IReadOnlyDictionary<string, decimal> StartingBalances = new Dictionary<string, decimal>
    {
        ["maya@example.com"] = 500,
        ["omar@example.com"] = 500,
        ["nora@example.com"] = 500,
        ["ali@example.com"] = 100,
    };

    // A copy: every service starts from the balances it was given, and spending here never changes them.
    private readonly Dictionary<string, decimal> _balances = new(balances);
    private readonly Dictionary<string, decimal> _taken = [];

    // Bookings run on several threads at once; one lock makes each check-and-take whole.
    private readonly Lock _gate = new();

    // What each guest has left.
    public IReadOnlyDictionary<string, decimal> Balances => _balances;

    // The deposit taken for each reservation, by reservation id.
    public IReadOnlyDictionary<string, decimal> Taken => _taken;

    public PaymentStatus TakeDeposit(string reservationId, string guestEmail, decimal stayPrice)
    {
        var deposit = Deposit.For(stayPrice);
        lock (_gate)
        {
            if (!_balances.TryGetValue(guestEmail, out var balance) || balance < deposit) return PaymentStatus.Declined;
            _balances[guestEmail] = balance - deposit;
            _taken[reservationId] = deposit;
            return PaymentStatus.Paid;
        }
    }
}
