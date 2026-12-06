using HotelBooking.Api;
using HotelBooking.Notifications;
using HotelBooking.Notifications.Internal;
using HotelBooking.Payments.Internal;
using HotelBooking.Reservations;
using HotelBooking.Reservations.Internal;
using HotelBooking.Rooms;
using HotelBooking.Rooms.Internal;

namespace HotelBooking.Tests;

// A stand-in sender for tests: remembers which reservation ids it would confirm, or fails on purpose.
// Since P06 it receives Notifications' own Confirmation message instead of the Reservation.
public class FakeNotificationSender(bool fail = false) : INotificationSender
{
    public List<string> Sent { get; } = [];

    public void SendConfirmation(Confirmation confirmation)
    {
        if (fail) throw new InvalidOperationException("The mail server is down.");
        Sent.Add(confirmation.ReservationId);
    }
}

// The first six tests are the Step 2 characterization tests: they recorded what the P03 app did
// and passed before, during and after the refactoring. Tests 7 and 8 were added in Step 7.
// Test 9 is from P09: the store's own overlap promise.
// P12c: a booking is a saga (hold, charge, confirm). The tests book through it, in memory, with the four
// accounts of the card company; only NewService and Book know that.
public class BookingServiceTests
{
    private static readonly Room R7 = new("R7", "Standard");
    private static readonly Room R8 = new("R8", "Deluxe");
    private static readonly Guest Maya = new("Maya", "maya@example.com");
    private static readonly Guest Omar = new("Omar", "omar@example.com");
    private static readonly Guest Nora = new("Nora", "nora@example.com");

    private static DateRange Nov(int checkIn, int checkOut) =>
        new(new DateOnly(2026, 11, checkIn), new DateOnly(2026, 11, checkOut));

    // The only place that builds the service, so a refactoring changes this helper, not every test.
    // After the refactoring it can plug in any sender; the tests use the fake.
    private static (BookingService Service, InMemoryReservationStore Store, FakeNotificationSender Sender) NewService(bool failingSender = false) =>
        NewService(new FakeNotificationSender(failingSender));

    private static (BookingService Service, InMemoryReservationStore Store, TSender Sender) NewService<TSender>(TSender sender)
        where TSender : INotificationSender
    {
        var store = new InMemoryReservationStore();
        return (new BookingService([R7, R8], store, new InMemoryFrontDesk(), sender), store, sender);
    }

    // One booking, the whole saga, in memory: "Accepted R101", "Unavailable", "InvalidDates".
    private string Book(BookingService service, Guest guest, Room room, DateRange stay) =>
        new BookingSaga(step => step(new HotelWork(service, _keys, _runs)), _card).Book(guest, room, stay).ToString();

    // One set per test: xUnit makes a new instance of the class for every test.
    private readonly InMemoryIdempotencyStore _keys = new();
    private readonly InMemorySagaLog _runs = new();
    private readonly InMemoryCardCompany _card = new(InMemoryCardCompany.StartingBalances);

    [Fact]
    public void Maya_gets_R7_when_it_is_free()
    {
        var (service, _, _) = NewService();
        Assert.Equal("Accepted R101", Book(service, Maya, R7, Nov(12, 14)));
    }

    [Fact]
    public void Omar_is_refused_when_a_night_is_shared()
    {
        var (service, store, _) = NewService();                          // Arrange
        Book(service, Maya, R7, Nov(12, 14));
        var result = Book(service, Omar, R7, Nov(13, 15));               // Act
        Assert.Equal("Unavailable", result);                             // Assert
        Assert.Equal(1, store.Count);
    }

    [Fact]
    public void Nora_can_arrive_on_the_day_Maya_leaves()
    {
        var (service, _, _) = NewService();
        Book(service, Maya, R7, Nov(12, 14));
        Assert.Equal("Accepted R102", Book(service, Nora, R7, Nov(14, 16)));
    }

    [Fact]
    public void Check_out_must_be_after_check_in()
    {
        var (service, store, _) = NewService();
        Assert.Equal("InvalidDates", Book(service, Omar, R8, Nov(15, 15)));
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void Cancelling_frees_the_room_again()
    {
        var (service, _, _) = NewService();
        Book(service, Maya, R7, Nov(12, 14));
        Assert.True(service.Cancel("R101"));
        Assert.Contains(R7, service.FindFreeRooms(Nov(12, 14)));
    }

    [Fact]
    public void One_confirmation_per_accepted_booking()
    {
        var (service, _, sender) = NewService();
        Book(service, Maya, R7, Nov(12, 14));
        Book(service, Omar, R7, Nov(13, 15));
        Book(service, Nora, R7, Nov(14, 16));
        Assert.Equal(["R101", "R102"], sender.Sent);
    }

    // R6 until P12b: a failed confirmation kept the booking and said so. P12c: the confirmation is a note
    // written in the booking's own transaction (the outbox), so a note that cannot be written is the
    // booking failing, and BookingService must not hide it. The transaction then takes back both.
    [Fact]
    public void A_confirmation_that_cannot_be_written_fails_the_booking()
    {
        var (service, _, _) = NewService(failingSender: true);
        Assert.Throws<InvalidOperationException>(() => Book(service, Maya, R7, Nov(12, 14)));
    }

    [Fact]
    public void Sms_confirmations_need_no_change_to_BookingService()
    {
        var (service, _, sms) = NewService(new SmsNotificationSender());
        Book(service, Maya, R7, Nov(12, 14));
        Assert.Equal(1, sms.Sent);
    }

    // P09: Save itself refuses an overlap, with no BookingService and so no check in front of it. The
    // list store keeps this promise with its lock; PostgreSQL keeps it with reservations_no_overlap.
    [Fact]
    public void The_store_refuses_an_overlapping_save_even_without_the_check()
    {
        var store = new InMemoryReservationStore();
        store.Save(new Reservation("R101", Maya, R7, Nov(12, 14)));
        Assert.Throws<OverlapRejectedException>(() => store.Save(new Reservation("R102", Omar, R7, Nov(13, 15))));
        Assert.Equal(1, store.Count);
    }
}
