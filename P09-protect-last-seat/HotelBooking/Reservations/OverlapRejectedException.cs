namespace HotelBooking.Reservations;

// P09: a store refused to save a reservation because the room already has a Confirmed reservation
// sharing a night with it. BookingService turns it into the same Unavailable answer as its own check.
public class OverlapRejectedException(string message) : Exception(message);
