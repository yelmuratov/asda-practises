using HotelBooking.Api;
using HotelBooking.Payments.Internal;
using HotelBooking.Reservations;
using HotelBooking.Reservations.Internal;
using HotelBooking.Rooms;
using HotelBooking.Rooms.Internal;

namespace HotelBooking.Tests;

// P12c Step 3: the booking saga over lists: hold, charge, confirm, and the amends when a later step is
// refused. Two nights on R8 cost 240, so the deposit is 72 (card 6).
public class SagaTests
{
    private static readonly Room R8 = new("R8", "Deluxe");
    private static readonly Guest Nora = new("Nora", "nora@example.com");
    private static readonly Guest Ali = new("Ali", "ali@example.com");
    private static readonly DateRange TwoNights = new(new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 22));
    private static readonly DateRange ThreeNights = new(new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 23)); // a deposit of 108

    // Stands in for the app dying: nothing after it runs.
    private class Crash(string message) : Exception(message);

    // One hotel (reservations, keys, runs, front desk) and one card company, shared by every saga built on it,
    // as the tables are shared by the app before and after a restart.
    private class InMemoryHotel
    {
        public InMemoryReservationStore Store { get; } = new();
        public InMemoryIdempotencyStore Keys { get; } = new();
        public InMemorySagaLog Runs { get; } = new();
        public InMemoryFrontDesk Desk { get; } = new();
        public InMemoryCardCompany Card { get; } = new(InMemoryCardCompany.StartingBalances);
        public FakeNotificationSender Sender { get; } = new();

        public BookingSaga Saga(Action<string>? afterCharge = null)
        {
            var service = new BookingService([R8], Store, Desk, Sender);
            return new BookingSaga(step => step(new HotelWork(service, Keys, Runs)), Card, afterCharge);
        }

        public SagaRun Run => Runs.Find("R101") ?? throw new InvalidOperationException("No run for R101.");
        public ReservationStatus? Status => Store.Find("R101")?.Status;
    }

    [Fact]
    public void A_booking_that_goes_well_ends_done_with_one_charge()
    {
        var hotel = new InMemoryHotel();

        var answer = hotel.Saga().Book(Nora, R8, TwoNights);

        Assert.Equal(Outcome.Booked, answer.Outcome);
        Assert.Equal(SagaStates.Done, hotel.Run.State);
        Assert.Equal(ReservationStatus.Confirmed, hotel.Status);
        Assert.Equal(new Dictionary<string, (string, decimal)> { ["c-R101"] = ("charge", 72m) }, hotel.Card.Charges);
        Assert.Equal(["R101"], hotel.Sender.Sent);
    }

    [Fact]
    public void A_declined_deposit_lets_the_room_go_and_frees_the_key()
    {
        var hotel = new InMemoryHotel();

        var answer = hotel.Saga().Book(Ali, R8, ThreeNights, key: "k-ali", requestHash: "ali");

        Assert.Equal(Outcome.DepositDeclined, answer.Outcome);
        Assert.Equal(SagaStates.Compensated, hotel.Run.State); // nothing was taken, so nothing is owed
        Assert.Equal(ReservationStatus.Cancelled, hotel.Status);
        Assert.True(hotel.Keys.Claim("k-ali", "ali").Claimed); // the same key later is a new attempt
    }

    [Fact]
    public void A_room_that_goes_out_of_service_is_refunded_and_let_go()
    {
        var hotel = new InMemoryHotel();

        // Between the charge and the confirm, the front desk takes R8 out of service.
        var answer = hotel.Saga(afterCharge: _ => hotel.Desk.TakeOutOfService("R8")).Book(Nora, R8, TwoNights);

        Assert.Equal(Outcome.RoomWithdrawn, answer.Outcome);
        Assert.Equal(SagaStates.Compensated, hotel.Run.State);
        Assert.Equal(ReservationStatus.Cancelled, hotel.Status);
        Assert.Equal(["charge c-R101", "refund r-R101"], hotel.Card.Calls);
        Assert.Equal(500m, hotel.Card.Balances["nora@example.com"]); // taken, then given back
    }

    [Fact]
    public void A_refund_the_card_refuses_leaves_the_run_stuck_for_a_person()
    {
        var hotel = new InMemoryHotel();

        var answer = hotel.Saga(afterCharge: _ =>
        {
            hotel.Desk.TakeOutOfService("R8");
            hotel.Card.Closed.Add("nora@example.com");
        }).Book(Nora, R8, TwoNights);

        Assert.Equal(Outcome.RoomWithdrawn, answer.Outcome); // she is told what was decided
        Assert.Equal(SagaStates.Stuck, hotel.Run.State);
        Assert.Equal("refund r-R101 refused: the card is closed", hotel.Run.Note);
        Assert.Equal(ReservationStatus.Cancelled, hotel.Status); // the room does not wait for the money
        Assert.Equal(428m, hotel.Card.Balances["nora@example.com"]); // the 72 is still owed
    }

    [Fact]
    public void A_run_resumed_after_a_crash_charges_the_card_once()
    {
        var hotel = new InMemoryHotel();

        // Charged, and the app dies before the run says so.
        Assert.Throws<Crash>(() => hotel.Saga(afterCharge: request => throw new Crash(request)).Book(Nora, R8, TwoNights));
        Assert.Equal(SagaStates.RoomReserved, hotel.Run.State);

        var resumed = hotel.Saga().ResumeUnfinished(); // the restarted app

        Assert.Equal([("R101", SagaStates.RoomReserved, SagaStates.Done)], resumed);
        Assert.Equal(["charge c-R101", "charge c-R101"], hotel.Card.Calls); // the same request id, sent again
        Assert.Equal(new Dictionary<string, (string, decimal)> { ["c-R101"] = ("charge", 72m) }, hotel.Card.Charges); // and taken once
        Assert.Equal(428m, hotel.Card.Balances["nora@example.com"]);
    }
}
