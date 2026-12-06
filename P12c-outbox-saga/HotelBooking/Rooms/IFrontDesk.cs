namespace HotelBooking.Rooms;

// P12c: Rooms' public contract for the front desk, which knows which rooms are out of service today (a
// burst pipe, a broken lock). It is asked live every time, because a room can go out of service while a
// booking of it is being made.
public interface IFrontDesk
{
    bool InService(Room room);
}
