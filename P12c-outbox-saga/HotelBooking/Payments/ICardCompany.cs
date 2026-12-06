namespace HotelBooking.Payments;

// Payments' public contract since P12c: the card company that holds the guests' money. It is another
// company's system: it commits every call before it answers, and it offers exactly these two calls. It never
// holds a transaction open for the hotel, so it cannot take part in two-phase commit (ADR-008).
//
// Every call carries a request id the hotel made. The card company records what it decided for that id in the
// same transaction as the money, and answers an id it has seen from that record, so the hotel may send the
// same call as often as it needs to: nothing is taken or given back twice.
public interface ICardCompany
{
    // Takes amount from the guest's card. Declined: nothing was taken, and this id will always say Declined.
    ChargeStatus Charge(string requestId, string reservationId, string guestEmail, decimal amount);

    // Gives back what the charge chargeRequest took. If that charge never arrived, it is voided instead, so it
    // can never land later; that is Refunded too, because nothing is owed.
    RefundStatus Refund(string requestId, string chargeRequest, string reservationId, string guestEmail, decimal amount);
}

public enum ChargeStatus
{
    Charged,
    Declined,
    // No answer: nobody knows whether the money moved.
    Unavailable,
}

public enum RefundStatus
{
    Refunded,
    // The card company said no (the card is closed), and asking again will not change that.
    Refused,
    Unavailable,
}
