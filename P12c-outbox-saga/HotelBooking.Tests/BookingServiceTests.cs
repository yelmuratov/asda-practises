using HotelBooking.Notifications;
using HotelBooking.Notifications.Internal;
using HotelBooking.Payments;
using HotelBooking.Reservations;
using HotelBooking.Reservations.Internal;
using HotelBooking.Rooms;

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

// P12b: a stand-in payment service for tests: every deposit is paid, and remembered, unless it declines on purpose.
public class FakePaymentService(bool decline = false) : IPaymentService
{
    public List<(string ReservationId, string GuestEmail, decimal StayPrice)> Requests { get; } = [];

    public PaymentStatus TakeDeposit(string reservationId, string guestEmail, decimal stayPrice)
    {
        lock (Requests) Requests.Add((reservationId, guestEmail, stayPrice)); // the P10 burst books on several threads
        return decline ? PaymentStatus.Declined : PaymentStatus.Paid;
    }
}

// The first six tests are the Step 2 characterization tests: they recorded what the P03 app did
// and passed before, during and after the refactoring. Tests 7 and 8 were added in Step 7.
// Test 9 is from P09: the store's own overlap promise.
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
    private static (BookingService Service, InMemoryReservationStore Store, FakeNotificationSender Sender) NewService(bool failingSender = false)
    {
        var store = new InMemoryReservationStore();
        var sender = new FakeNotificationSender(failingSender);
        return (new BookingService([R7, R8], store, new FakePaymentService(), sender), store, sender);
    }

    [Fact]
    public void Maya_gets_R7_when_it_is_free()
    {
        var (service, _, _) = NewService();
        Assert.Equal("Accepted R101", service.Reserve(Maya, R7, Nov(12, 14)).ToString());
    }

    [Fact]
    public void Omar_is_refused_when_a_night_is_shared()
    {
        var (service, store, _) = NewService();                          // Arrange
        service.Reserve(Maya, R7, Nov(12, 14));
        var result = service.Reserve(Omar, R7, Nov(13, 15));             // Act
        Assert.Equal("Unavailable", result.ToString());                  // Assert
        Assert.Equal(1, store.Count);
    }

    [Fact]
    public void Nora_can_arrive_on_the_day_Maya_leaves()
    {
        var (service, _, _) = NewService();
        service.Reserve(Maya, R7, Nov(12, 14));
        Assert.Equal("Accepted R102", service.Reserve(Nora, R7, Nov(14, 16)).ToString());
    }

    [Fact]
    public void Check_out_must_be_after_check_in()
    {
        var (service, store, _) = NewService();
        Assert.Equal("InvalidDates", service.Reserve(Omar, R8, Nov(15, 15)).ToString());
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void Cancelling_frees_the_room_again()
    {
        var (service, _, _) = NewService();
        service.Reserve(Maya, R7, Nov(12, 14));
        Assert.True(service.Cancel("R101"));
        Assert.Contains(R7, service.FindFreeRooms(Nov(12, 14)));
    }

    [Fact]
    public void One_confirmation_per_accepted_booking()
    {
        var (service, _, sender) = NewService();
        service.Reserve(Maya, R7, Nov(12, 14));
        service.Reserve(Omar, R7, Nov(13, 15));
        service.Reserve(Nora, R7, Nov(14, 16));
        Assert.Equal(["R101", "R102"], sender.Sent);
    }

    // R6 until P12b: a failed confirmation kept the booking and said so. P12c: the confirmation is a note
    // written in the booking's own transaction (the outbox), so a note that cannot be written is the
    // booking failing, and BookingService must not hide it. The transaction then takes back both.
    [Fact]
    public void A_confirmation_that_cannot_be_written_fails_the_booking()
    {
        var (service, _, _) = NewService(failingSender: true);
        Assert.Throws<InvalidOperationException>(() => service.Reserve(Maya, R7, Nov(12, 14)));
    }

    [Fact]
    public void Sms_confirmations_need_no_change_to_BookingService()
    {
        var sms = new SmsNotificationSender();
        var service = new BookingService([R7, R8], new InMemoryReservationStore(), new FakePaymentService(), sms);
        service.Reserve(Maya, R7, Nov(12, 14));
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
