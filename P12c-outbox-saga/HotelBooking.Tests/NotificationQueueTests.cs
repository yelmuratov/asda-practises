using System.Diagnostics;
using HotelBooking.Notifications;
using HotelBooking.Notifications.Internal;
using HotelBooking.Reservations;
using HotelBooking.Reservations.Internal;
using HotelBooking.Rooms;

namespace HotelBooking.Tests;

// P10: the confirmation queue between BookingService and a slow email sender. The bookings use the
// list store, so these tests need no database, and the sender is the simulated one with a delay.
public class NotificationQueueTests
{
    private static readonly Room R7 = new("R7", "Standard");
    private static readonly Room R8 = new("R8", "Deluxe");

    private static DateRange Night(int day) => new(new DateOnly(2027, 3, day), new DateOnly(2027, 3, day + 1));

    // A one-second email must not cost the guest a second.
    [Fact]
    public void A_booking_does_not_wait_for_a_slow_email()
    {
        var email = new EmailNotificationSender(sendSeconds: 1);
        var queue = new QueuedNotificationSender(email, capacity: 10, workers: 1);
        var service = new BookingService([R7, R8], new InMemoryReservationStore(), new FakePaymentService(), queue);

        var clock = Stopwatch.StartNew();
        var result = service.Reserve(new Guest("Maya", "maya@example.com"), R7, Night(1));
        clock.Stop();

        Assert.Equal("Accepted R101", result.ToString());
        Assert.False(result.NotificationFailed);
        Assert.True(clock.ElapsedMilliseconds < 500, $"the booking took {clock.ElapsedMilliseconds} ms");
        Assert.Equal(0, email.Sent); // not sent yet: it is on the queue
        Assert.Equal(1, queue.Counts().Accepted);
    }

    // 30 bookings, a queue of 10. How many are refused depends on whether the worker got a turn during
    // the burst, so the test checks what the bound promises, not one exact number.
    [Fact]
    public void A_burst_bigger_than_the_bound_is_refused_counted_and_reported()
    {
        var queue = new QueuedNotificationSender(new EmailNotificationSender(sendSeconds: 1), capacity: 10, workers: 1);
        var service = new BookingService([R7, R8], new InMemoryReservationStore(), new FakePaymentService(), queue);

        var results = Enumerable.Range(0, 30)
            .Select(number => service.Reserve(new Guest($"Guest {number}", $"guest{number}@example.com"), number % 2 == 0 ? R7 : R8, Night(1 + number / 2)))
            .ToList();
        var counts = queue.Counts();

        Assert.All(results, result => Assert.Equal("Accepted", result.Outcome)); // a refused email is not a refused room
        Assert.Equal(30, counts.Accepted + counts.Rejected);
        Assert.True(counts.Rejected > 0, "the bound refused some");
        Assert.Equal(counts.Rejected, results.Count(result => result.NotificationFailed)); // each refusal reached its guest
        Assert.True(counts.Queued <= 10, "the queue never holds more than its bound");
        // The worker may be part-way through one email: taken off the queue, not finished yet.
        Assert.InRange(counts.Accepted - counts.Completed - counts.Failed - counts.Queued, 0, 1);
    }

    // A polite stop owes nobody an email: Close sends everything accepted, then refuses new ones.
    [Fact]
    public void Closing_sends_everything_that_was_accepted_first()
    {
        var email = new EmailNotificationSender(sendSeconds: 0.02);
        var queue = new QueuedNotificationSender(email, capacity: 10, workers: 1);
        for (var number = 0; number < 10; number++)
            queue.SendConfirmation(new Confirmation($"R{101 + number}", $"guest{number}@example.com", "R7", Night(1).CheckIn, Night(1).CheckOut));

        var counts = queue.Close(TimeSpan.FromSeconds(5));

        Assert.Equal((10, 10, 0L, 0), (counts.Accepted, counts.Completed, counts.Failed, counts.Queued));
        Assert.Equal(10, email.Sent);
        Assert.Throws<InvalidOperationException>(() =>
            queue.SendConfirmation(new Confirmation("R111", "late@example.com", "R7", Night(1).CheckIn, Night(1).CheckOut)));
        Assert.Equal(1, queue.Counts().Rejected);
    }

    // R6 behind the queue: the mail server is down, but by then the guest already has their answer, so
    // the failure cannot reach them. It must still be counted (S3: every failed message is counted).
    [Fact]
    public void A_send_that_fails_after_the_answer_is_counted()
    {
        var store = new InMemoryReservationStore();
        var queue = new QueuedNotificationSender(new FakeNotificationSender(fail: true), capacity: 10, workers: 1);
        var service = new BookingService([R7, R8], store, new FakePaymentService(), queue);

        var result = service.Reserve(new Guest("Maya", "maya@example.com"), R7, Night(1));
        var counts = queue.Close(TimeSpan.FromSeconds(5));

        Assert.Equal("Accepted R101", result.ToString());
        Assert.False(result.NotificationFailed); // the queue took it; the failure came later
        Assert.Equal((1L, 0L, 1L), (counts.Accepted, counts.Completed, counts.Failed));
        Assert.Equal(1, store.Count); // the booking stays
    }
}
