# The confirmation email, taken out of the request

Since P04 a booking sends its confirmation email itself, before it answers. The simulated sender took no time, so nobody noticed. This file measures what that costs once the sender is as slow as a real mail server (`HOTEL_EMAIL_SECONDS=1`), and what happens to the emails at each step of moving them out of the request.

## What the email was costing the guest

The app with `HOTEL_EMAIL_SECONDS=1`. One booking with curl (Maya, R7, 20–21 January 2027):

```text
201 in 1.17 s   {"id":"R116","status":"Confirmed","notificationFailed":false}
```

The same kind of booking with the instant sender (`HOTEL_EMAIL_SECONDS=0`) took 18 ms (the very first request after starting took 167 ms, which is warm-up). So about 1.15 s of that answer was the mail server.

Then `dotnet run tools/burst.cs`: 30 bookings one after another, R7 and R8, one night each in December 2026:

```text
Sending 30 bookings for 2026-12, one after another...

Accepted: 30 (of them told notificationFailed: 0)
Refused:  0
Slowest booking: 1057 ms
Total: 30.4 s

GET /stats
{"searches":0,"databaseQueries":93,"cacheHits":0,"cacheMisses":0}
```

30 bookings took 30.4 s: about a second each, and almost all of it waiting for the email. The room was the guest's as soon as the `INSERT` was saved; the email cannot change that answer, but the guest waited for it anyway. If the mail server were down instead of slow, the guest would wait for its timeout.

## With a queue in front of the sender

`QueuedNotificationSender` keeps the same `INotificationSender` promise, so `BookingService` did not change: it hands over the `Confirmation` and carries on. The queued sender only puts it on a queue; one background worker takes it off and gives it to the 1-second email sender, after the guest has their answer. The same app with `HOTEL_EMAIL_SECONDS=1`:

```text
first booking after start (Maya, R7, 26-27 Jan 2027): 201 in 0.43 s   (warm-up)
next booking (Omar, R8, 26-27 Jan 2027):               201 in 0.036 s
```

36 ms instead of 1.17 s, with the same slow mail server. The emails are still sent, one a second, but nobody waits for them.

## Why an unbounded queue is not the answer

To see what is waiting, the queued sender now counts what it accepts, refuses, sends and fails to send, and `GET /stats` shows those counters with the number queued. The queue still has no limit. `dotnet run tools/burst.cs 2027-02` with the 1 s sender:

```text
Sending 30 bookings for 2027-02, one after another...

Accepted: 30 (of them told notificationFailed: 0)
Refused:  0
Slowest booking: 195 ms
Total: 0.4 s

GET /stats
{"searches":0,"databaseQueries":90,"cacheHits":0,"cacheMisses":0,"notificationsAccepted":30,"notificationsRejected":0,"notificationsCompleted":0,"notificationsFailed":0,"notificationsQueued":29}
```

10 s later: completed 10, queued 19. 30 s later: completed 30, queued 0.

Every guest was answered in 0.4 s for all 30 bookings (the slowest one was the first, warm-up). But 29 emails were sitting in the app's memory (the 30th was being sent), and nothing refused them.

What would a burst of 30,000 do? I measured it instead of guessing: a small program filled the same `QueuedNotificationSender` behind a sender that never finishes.

```text
   30,000 confirmations: queued 29,999,   5.0 MB, 175 bytes each; at 1 email/s the last one goes out after 08:20:00
1,000,000 confirmations: queued 999,999, 168.5 MB, 177 bytes each; at 1 email/s the last one goes out after 11.13:46:40
```

So 30,000 would not run the machine out of memory (5 MB). It would do something worse for the hotel, quietly: the last guest's email would go out 8 hours 20 minutes later, every restart in those 8 hours would throw away whatever was still waiting, and the app would go on accepting more as if all was well. If the mail server were down instead of slow, the queue would never shrink at all, and at about 175 bytes an email memory is the limit in the end. A queue without a limit still has one; nobody chose it.

## With a bound, and counted refusals

The queue now holds at most 10 confirmations. When it is full, a confirmation is refused at once and counted, and that booking's 201 says `notificationFailed: true`. `dotnet run tools/burst.cs 2027-03` with the 1 s sender:

```text
Sending 30 bookings for 2027-03, one after another...

Accepted: 30 (of them told notificationFailed: 19)
Refused:  0
Slowest booking: 197 ms
Total: 0.4 s

GET /stats
{"searches":0,"databaseQueries":90,"cacheHits":0,"cacheMisses":0,"notificationsAccepted":11,"notificationsRejected":19,"notificationsCompleted":0,"notificationsFailed":0,"notificationsQueued":10}
```

11 s later:

```text
{"searches":0,"databaseQueries":90,"cacheHits":0,"cacheMisses":0,"notificationsAccepted":11,"notificationsRejected":19,"notificationsCompleted":11,"notificationsFailed":0,"notificationsQueued":0}
```

- All 30 bookings were saved (30 Confirmed rows for March 2027 in psql) and answered quickly, as before.
- accepted 11 + rejected 19 = 30. Queued never went above 10; the 11th was the one the worker was already sending.
- 19 refusals, and exactly 19 guests were told `notificationFailed: true`. A refused email is not a refused room, and it is not a secret either.
- After 11 s: accepted 11 = completed 11 + failed 0 + queued 0. Everything the queue took, it sent.

The exact 11/19 split depends on whether the worker took one confirmation during the burst. In the test, where the burst takes well under a millisecond, it can be 10/20. What always holds: queued ≤ 10, every booking is accepted, rejected equals the number of guests told, and accepted = completed + failed + queued once the worker is idle (one more may be in flight while it sends).

In normal running `notificationsRejected` should stay at 0. If it grows when nothing unusual is happening, the mail server is slower than the bookings arrive, so the sender, the number of workers or the bound is wrong, and `notificationsQueued` sitting at 10 says the queue is full all the time.

### When the mail server stops answering (S3)

The same burst (April 2027) with every email taking 10 minutes, as if the mail server had stopped answering:

```text
Accepted: 30 (of them told notificationFailed: 19)
Slowest booking: 236 ms
Total: 0.4 s
{"notificationsAccepted":11,"notificationsRejected":19,"notificationsCompleted":0,"notificationsFailed":0,"notificationsQueued":10}
20 s later: the same counters
```

Every booking was saved (30 Confirmed rows for April 2027) and answered in under a quarter of a second, and the 19 refused emails were counted and reported to their guests. That is what S3 asks for. What it does not yet cover: the 11 accepted emails wait behind a server that never answers, and nothing turns a hung send into a counted failure. A real sender needs a timeout for that.

## What stopping the app does

The queue is in the app's memory, so what happens to it when the app stops is a decision. `QueuedNotificationSender.Close(drainLimit)` stops taking confirmations (from then on each is refused and reported like a full queue), lets the worker send what is queued for at most `drainLimit`, and then gives the rest up and says how many. The wiring calls it with 15 s when the app has stopped serving requests: a full queue of 10 at 1 s an email fits in that.

**A polite stop** (SIGTERM, the same as Ctrl+C or a normal deploy), 3 s after a burst (May 2027):

```text
just before the stop: {"notificationsAccepted":11,"notificationsRejected":19,"notificationsCompleted":3,"notificationsFailed":0,"notificationsQueued":7}
      Application is shutting down...
Stopping: 7 confirmation(s) still queued; sending them for at most 15 s...
Confirmation queue closed: accepted 11, sent 11, failed 0, not sent 0.
```

The stop took 8.1 s, and nobody was owed an email.

**A polite stop while the mail server is not answering** (10 minutes an email, June 2027):

```text
Stopping: 10 confirmation(s) still queued; sending them for at most 15 s...
Confirmation queue closed: accepted 11, sent 0, failed 0, not sent 11.
```

The stop took 15.1 s and then went ahead. Without the limit it would have waited for the mail server and the deploy would have hung. The 11 unsent emails are lost, but the log says so.

**`kill -9`** 3 s after a burst (July 2027):

```text
just before kill -9: {"notificationsAccepted":11,"notificationsRejected":19,"notificationsCompleted":3,"notificationsFailed":0,"notificationsQueued":7}
lines from the queue in the log: 0
30 Confirmed reservations in July 2027
```

Just before the kill the counters still balanced: 11 accepted = 3 sent + 7 queued + 1 in flight. Nothing had been lost yet. It was lost the moment the process died, and at that moment no counter changed, no line was written, and the counters themselves were gone with the process. Eight guests have a room and will never get the email, and nothing anywhere says so.

## What this design still loses

| Case | What happens to the queued emails |
|---|---|
| Ctrl+C, SIGTERM, a normal deploy | Sent before the app stops, for up to 15 s. Nobody is owed an email. |
| A polite stop while the mail server is down | Given up after 15 s; the log says how many. |
| `kill -9`, a crashed container, a power cut | Gone, with no record at all. The reservations are safe in PostgreSQL; the emails were only in memory. |
| A send that hangs for ever | Stuck in flight until the app stops; no counter calls it failed. A real sender needs a timeout. |

The cause is that the reservation is durable and its email is not. The fix is to save the email job in PostgreSQL in the same transaction as the reservation, so the two are kept or lost together and a worker sends it from the table: the transactional outbox (P17). Until then the bound, the counters and the shutdown line make most losses visible, and the one they cannot see is a killed process.
