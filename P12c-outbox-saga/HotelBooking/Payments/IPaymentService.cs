namespace HotelBooking.Payments;

// Payments' public contract: "take the deposit for this reservation", answered with Paid, Declined or
// Unavailable. It receives the stay's price, not the deposit, because the 30% rule belongs to Payments
// (P05, card 6). P12b: a booking calls it, and it now takes the money from the guest's account.
public interface IPaymentService
{
    // Takes the deposit for one reservation from the guest's account. Declined when the guest has no
    // account or not enough money in it; nothing is taken then.
    PaymentStatus TakeDeposit(string reservationId, string guestEmail, decimal stayPrice);
}
