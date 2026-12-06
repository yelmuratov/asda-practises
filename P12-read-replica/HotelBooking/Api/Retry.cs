using System.Diagnostics;

namespace HotelBooking.Api;

// P11 Step 6: how a client of this API should retry, so that a retry neither books twice (the
// Idempotency-Key takes care of that) nor makes an overload worse. Three rules:
//   backoff   each wait may be longer than the last: a ceiling of 100 ms, doubled after every failure, capped at 3200 ms
//   jitter    the actual wait is random, anywhere from 0 to the ceiling ("full jitter"), so clients that
//             failed together do not all come back together and rebuild the spike that failed them
//   deadline  stop when the next wait would end after the caller has stopped waiting. Measured on a clock
//             started before the first attempt, so a slow attempt uses up the deadline as well as the waits.
// And only what might succeed next time is retried (a timeout, a lost connection, a 503): a request
// that was wrong (400, 422) is wrong again, so retryOn lets the caller say which failures those are.
public static class Retry
{
    public const int FirstCeilingMs = 100;
    public const int MaxCeilingMs = 3200;

    // Runs operation until it returns, or until it fails in a way retryOn rejects, or until the deadline.
    // The last failure is rethrown, so a caller who ran out of time is told why. wait picks the pause for a
    // ceiling, sleep takes it and now reads a clock in milliseconds; a test passes its own to count them.
    public static T WithBackoff<T>(Func<T> operation, int deadlineMs, Func<Exception, bool>? retryOn = null,
        Func<int, int>? wait = null, Action<int>? sleep = null, Func<long>? now = null)
    {
        retryOn ??= _ => true;
        wait ??= ceiling => Random.Shared.Next(ceiling + 1); // full jitter: 0 to the ceiling, both included
        sleep ??= Thread.Sleep;
        var clock = Stopwatch.StartNew(); // monotonic: it never jumps back like the time of day can
        now ??= () => clock.ElapsedMilliseconds;

        var start = now();
        var ceiling = FirstCeilingMs;
        while (true)
        {
            try
            {
                return operation();
            }
            catch (Exception failure) when (retryOn(failure))
            {
                var pause = wait(ceiling);
                // Decide before waiting: a wait that ends after the deadline buys an answer nobody reads.
                if (now() - start + pause > deadlineMs) throw;
                sleep(pause);
                ceiling = Math.Min(ceiling * 2, MaxCeilingMs); // doubled, not 2^n, so it can never overflow
            }
        }
    }
}
