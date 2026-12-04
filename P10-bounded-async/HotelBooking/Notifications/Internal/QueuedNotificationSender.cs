using System.Threading.Channels;

namespace HotelBooking.Notifications.Internal;

// P10: keeps the INotificationSender promise, so BookingService does not change, but only puts the
// confirmation on a queue and returns. A background worker takes them off one at a time and gives
// them to the real sender, after the guest already has their answer.
public sealed class QueuedNotificationSender : INotificationSender
{
    private readonly INotificationSender _sender;
    private readonly Channel<Confirmation> _queue = Channel.CreateUnbounded<Confirmation>(new UnboundedChannelOptions { SingleReader = true });

    public QueuedNotificationSender(INotificationSender sender)
    {
        _sender = sender;
        _ = Task.Run(SendAll); // the worker: runs as long as the app does
    }

    // Takes a moment: the email itself is sent later by the worker.
    public void SendConfirmation(Confirmation confirmation) => _queue.Writer.TryWrite(confirmation);

    private async Task SendAll()
    {
        await foreach (var confirmation in _queue.Reader.ReadAllAsync())
        {
            try
            {
                _sender.SendConfirmation(confirmation);
            }
            catch (Exception)
            {
                // Nobody is waiting for this email any more, so there is nobody to tell. Not counted yet.
            }
        }
    }
}
