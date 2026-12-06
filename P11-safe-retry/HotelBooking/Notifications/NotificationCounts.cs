namespace HotelBooking.Notifications;

// P10: what the confirmation queue has taken, refused, sent, failed to send, and still holds.
// When the worker is idle, Accepted == Completed + Failed + Queued. If that ever does not hold, a
// confirmation was taken and then neither sent, failed nor kept: it was lost.
public readonly record struct NotificationCounts(long Accepted, long Rejected, long Completed, long Failed, int Queued);

// A sender that can say how far behind it is. The Api asks for this contract, never for the queued
// sender itself, so it still uses only Notifications' public code (the P06 rule).
public interface ICountingNotificationSender : INotificationSender
{
    NotificationCounts Counts();
}
