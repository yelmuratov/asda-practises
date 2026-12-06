using Microsoft.EntityFrameworkCore;

namespace HotelBooking.Rooms.Internal;

// P12c: reads rooms.in_service on the caller's DbContext, so the answer is part of the caller's transaction.
// It takes any DbContext: the one it gets belongs to Reservations, which Rooms may not name. A room that is
// not in the table is not in service.
public class PostgresFrontDesk(DbContext db) : IFrontDesk
{
    // EF Core reads a single value from a column called "Value"; AsEnumerable stops it wrapping the SQL in a query of its own.
    public bool InService(Room room) =>
        db.Database.SqlQuery<bool>($"SELECT in_service AS \"Value\" FROM rooms WHERE number = {room.Number}").AsEnumerable().FirstOrDefault();
}
