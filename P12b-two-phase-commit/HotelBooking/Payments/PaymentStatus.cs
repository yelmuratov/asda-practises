namespace HotelBooking.Payments;

public enum PaymentStatus
{
    Paid,
    Declined,
    // P12b: the payments database did not answer, so nothing is known about the money.
    Unavailable,
}
