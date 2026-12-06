using HotelBooking.Api;

namespace HotelBooking.Tests;

// P11 Step 6: the client's retry helper. The waits are fixed at the ceiling and the sleeping only moves a
// fake clock, so the tests take no time and their numbers are exact.
public class RetryTests
{
    [Fact]
    public void The_retry_helper_stops_at_its_deadline()
    {
        var (attempts, slept, clock) = (0, 0, 0L);
        var failure = Assert.Throws<TimeoutException>(() => Retry.WithBackoff<string>(
            () => { attempts++; throw new TimeoutException("no answer"); },
            deadlineMs: 1000, wait: ceiling => ceiling, sleep: ms => { slept += ms; clock += ms; }, now: () => clock));

        Assert.Equal("no answer", failure.Message); // the last failure, not a silent null
        Assert.Equal(4, attempts); // waits of 100, 200 and 400 fit in 1000 ms; the 800 after the 4th attempt does not
        Assert.Equal(700, slept);

        // Each attempt now takes 300 ms to fail, and that time counts against the deadline too.
        (attempts, slept, clock) = (0, 0, 0L);
        Assert.Throws<TimeoutException>(() => Retry.WithBackoff<string>(
            () => { attempts++; clock += 300; throw new TimeoutException("no answer"); },
            deadlineMs: 1000, wait: ceiling => ceiling, sleep: ms => { slept += ms; clock += ms; }, now: () => clock));

        Assert.Equal(3, attempts); // they end at 300, 700 and 1200 ms; at 1200 a wait of 400 would pass 1000
        Assert.Equal(300, slept); // 100 + 200
    }

    [Fact]
    public void The_retry_helper_retries_only_what_may_succeed_next_time()
    {
        static bool Transient(Exception failure) => failure is TimeoutException;
        var (attempts, slept) = (0, 0);

        // A request the server called wrong (a 400 or a 422) fails the same way every time: no second try.
        Assert.Throws<ArgumentException>(() => Retry.WithBackoff<string>(
            () => { attempts++; throw new ArgumentException("422 IdempotencyKeyReused"); },
            deadlineMs: 10_000, retryOn: Transient, wait: ceiling => ceiling, sleep: ms => slept += ms));
        Assert.Equal((1, 0), (attempts, slept));

        // Two timeouts, then an answer: the answer is returned after waits of 100 and 200 ms.
        attempts = 0;
        var answer = Retry.WithBackoff(
            () => ++attempts < 3 ? throw new TimeoutException("no answer") : "201 R101",
            deadlineMs: 10_000, retryOn: Transient, wait: ceiling => ceiling, sleep: ms => slept += ms);
        Assert.Equal(("201 R101", 3, 300), (answer, attempts, slept));
    }
}
