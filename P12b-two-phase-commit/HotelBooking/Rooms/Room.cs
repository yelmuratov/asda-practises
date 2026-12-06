namespace HotelBooking.Rooms;

public record Room(string Number, string Type)
{
    // P12b: what one night in this room costs, in euros. Rooms keeps the price (card 5, contexts.md). One
    // price for every room until the price depends on the room type, as card 5 says it will.
    public decimal NightlyPrice => 120m;
}
