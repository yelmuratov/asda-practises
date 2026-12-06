namespace HotelBooking.Reservations;

// What BookingService.Hold answered: Held with the new reservation's id, or Unavailable / InvalidDates.
public record BookingResult(string Outcome, string? ReservationId = null)
{
    public override string ToString() => ReservationId is null ? Outcome : $"{Outcome} {ReservationId}";
}
