namespace HotelBooking.Notifications.Internal;

// Simulated: counts the emails it would send, so no email account or network is needed.
// P10: sendSeconds makes it as slow as a real mail server (HOTEL_EMAIL_SECONDS); 0 keeps it instant,
// so the tests and the demo behave as before. Interlocked, because from P10 a background worker
// sends while requests run.
public class EmailNotificationSender(double sendSeconds = 0) : INotificationSender
{
    private int _sent;

    public int Sent => Volatile.Read(ref _sent);

    public void SendConfirmation(Confirmation confirmation)
    {
        if (sendSeconds > 0) Thread.Sleep(TimeSpan.FromSeconds(sendSeconds));
        Interlocked.Increment(ref _sent);
    }
}
