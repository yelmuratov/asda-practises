using System.Threading.Channels;

namespace HotelBooking.Notifications.Internal;

// P10: keeps the INotificationSender promise, so BookingService does not change, but only puts the
// confirmation on a queue and returns. A background worker takes them off one at a time and gives
// them to the real sender, after the guest already has their answer.
// Step 3: it counts what it takes, refuses, sends and fails to send (GET /stats shows them).
public sealed class QueuedNotificationSender : ICountingNotificationSender
{
    private readonly INotificationSender _sender;
    // Not SingleReader: that faster variant cannot say how many items it holds, and Counts needs it.
    private readonly Channel<Confirmation> _queue = Channel.CreateUnbounded<Confirmation>();
    private long _accepted, _rejected, _completed, _failed;

    public QueuedNotificationSender(INotificationSender sender)
    {
        _sender = sender;
        _ = Task.Run(SendAll); // the worker: runs as long as the app does
    }

    // Takes a moment: the email itself is sent later by the worker.
    public void SendConfirmation(Confirmation confirmation)
    {
        if (_queue.Writer.TryWrite(confirmation)) Interlocked.Increment(ref _accepted);
        else Interlocked.Increment(ref _rejected); // never, while the queue has no limit
    }

    public NotificationCounts Counts() => new(Interlocked.Read(ref _accepted), Interlocked.Read(ref _rejected),
        Interlocked.Read(ref _completed), Interlocked.Read(ref _failed), _queue.Reader.Count);

    private async Task SendAll()
    {
        await foreach (var confirmation in _queue.Reader.ReadAllAsync())
        {
            try
            {
                _sender.SendConfirmation(confirmation);
                Interlocked.Increment(ref _completed);
            }
            catch (Exception)
            {
                // Nobody is waiting for this email any more, so the only place to report it is the counter.
                Interlocked.Increment(ref _failed);
            }
        }
    }
}
