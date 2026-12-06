namespace HotelBooking.Payments;

// The money rule from card 6: the deposit is 30% of the stay's price, e.g. 72 of a 240 stay. It was in
// SimulatedPaymentService until P12b. P12c: public, because the booking saga works out the amount once,
// when the run starts, and keeps it in saga_runs.
public static class Deposit
{
    public const decimal Share = 0.30m;

    public static decimal For(decimal stayPrice) => Math.Round(stayPrice * Share, 2, MidpointRounding.AwayFromZero);
}
