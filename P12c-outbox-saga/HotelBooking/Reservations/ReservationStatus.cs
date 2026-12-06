namespace HotelBooking.Reservations;

// P12c: Pending is a booking whose saga is still running: not booked yet, but the room is held. It is added
// at the end, so the statuses that were there keep their numbers.
public enum ReservationStatus { Confirmed, Cancelled, Pending }
