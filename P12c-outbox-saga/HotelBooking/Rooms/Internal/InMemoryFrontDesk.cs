namespace HotelBooking.Rooms.Internal;

// P12c: the front desk for the demo and the tests: every room is in service until its number is added here.
public class InMemoryFrontDesk : IFrontDesk
{
    private readonly Lock _gate = new();
    private readonly HashSet<string> _outOfService = [];

    public void TakeOutOfService(string roomNumber)
    {
        lock (_gate) _outOfService.Add(roomNumber);
    }

    public bool InService(Room room)
    {
        lock (_gate) return !_outOfService.Contains(room.Number);
    }
}
