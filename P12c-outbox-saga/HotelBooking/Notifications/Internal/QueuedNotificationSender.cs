using System.Threading.Channels;

namespace HotelBooking.Notifications.Internal;

// P10: keeps the INotificationSender promise, so BookingService does not change, but only puts the
// confirmation on a queue and returns. A background worker takes them off one at a time and gives
// them to the real sender, after the guest already has their answer.
// Step 3: it counts what it takes, refuses, sends and fails to send (GET /stats shows them).
// Step 4: the queue holds at most `capacity` confirmations; `workers` workers send them.
// Step 6: Close sends what is queued before the app stops, for a limited time.
public sealed class QueuedNotificationSender : ICountingNotificationSender
{
    private readonly INotificationSender _sender;
    private readonly Channel<Confirmation> _queue;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task[] _workers;
    private long _accepted, _rejected, _completed, _failed;

    public QueuedNotificationSender(INotificationSender sender, int capacity = 10, int workers = 1)
    {
        _sender = sender;
        // FullMode Wait together with TryWrite: on a full queue TryWrite answers false at once, so the
        // booking never waits and the refusal can be counted. DropWrite would not wait either, but it
        // throws the new item away and still answers true, so nobody would ever know (checked).
        _queue = Channel.CreateBounded<Confirmation>(new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.Wait });
        _workers = Enumerable.Range(0, workers).Select(_ => Task.Run(SendAll)).ToArray();
    }

    // Takes a moment and never waits: the email itself is sent later by a worker.
    public void SendConfirmation(Confirmation confirmation)
    {
        if (_queue.Writer.TryWrite(confirmation))
        {
            Interlocked.Increment(ref _accepted);
            return;
        }
        Interlocked.Increment(ref _rejected);
        // A sender says "not sent" by throwing. BookingService already turns that into Accepted with
        // NotificationFailed (R6), so the booking stands and the guest is told the email is not coming.
        throw new InvalidOperationException("The confirmation queue is full, so this email will not be sent.");
    }

    public NotificationCounts Counts() => new(Interlocked.Read(ref _accepted), Interlocked.Read(ref _rejected),
        Interlocked.Read(ref _completed), Interlocked.Read(ref _failed), _queue.Reader.Count);

    // Stops taking confirmations (from now on each one is refused, counted and reported like a full
    // queue) and lets the workers send what is queued, for at most drainLimit. After that the rest is
    // given up and the counts say how many were not sent. Nothing here helps when the process is
    // killed instead of asked to stop: then the queue is simply gone (queue-trace.md).
    public NotificationCounts Close(TimeSpan drainLimit)
    {
        _queue.Writer.TryComplete();
        if (!Task.WaitAll(_workers, drainLimit)) _stopping.Cancel(); // workers stop after the email in hand
        return Counts();
    }

    private async Task SendAll()
    {
        try
        {
            await SendUntilClosed();
        }
        catch (OperationCanceledException)
        {
            // Close gave up waiting: what is still queued is not sent.
        }
    }

    private async Task SendUntilClosed()
    {
        await foreach (var confirmation in _queue.Reader.ReadAllAsync(_stopping.Token))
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
