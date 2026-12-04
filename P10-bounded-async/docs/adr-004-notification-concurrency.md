# ADR-004: Send the confirmation email after the answer, through a bounded queue

Status: Accepted, 4 December 2026. Builds on ADR-001 (modular monolith) and ADR-003 (booking rule in PostgreSQL).

## Context

Since P04 `BookingService.Reserve` sends the confirmation email itself, after the reservation is saved and before the guest gets an answer. With a sender as slow as a real mail server (1 s), one booking took 1.17 s instead of 18 ms, and 30 bookings one after another took 30.4 s (`queue-trace.md`). The email cannot change the answer: the room is the guest's as soon as the row is saved. If the mail server stopped answering, every booking would wait for it. S3 asks that a booking does not depend on the email provider and that every failed message is counted.

Bookings are rare: 20 a day, about 0.002 a second even at the peak (`capacity.md`). Nearly all the time one worker with an empty queue is enough. What needs deciding is what happens in the unusual case: a burst (a receptionist booking a group), a slow mail server, or a dead one.

## Decision

The email is sent after the answer by a background worker, through a queue inside the app with a limit.

- `QueuedNotificationSender` (in `Notifications/Internal`) keeps the `INotificationSender` promise, so `BookingService` did not change. It writes the confirmation to a `System.Threading.Channels` channel of at most `HOTEL_QUEUE_CAPACITY` items (default 10), and `HOTEL_WORKERS` workers (default 1) send them.
- **When the queue is full the email is refused at once, never waited for.** `TryWrite` on a channel with `FullMode = Wait` answers false straight away. The refusal is counted (`notificationsRejected`), and the sender throws, so `BookingService` answers Accepted with `notificationFailed: true` (R6). The room is still booked.
- **Everything is counted.** `GET /stats` shows accepted, rejected, completed, failed and queued (contract 1.2.0, five optional properties). When the worker is idle, accepted = completed + failed + queued.
- **A polite stop drains the queue for at most 15 s.** On `ApplicationStopped` the queue stops taking confirmations, the workers send what is left, and after 15 s the rest is given up. One log line says how many were sent and how many were not.

Why 10: a full queue at 1 s an email is empty again in 10 s, so a queued email is at most about 10 s late, and a full queue drains inside the 15 s stop limit. At 20 bookings a day the queue normally holds 0 or 1, so 10 only matters in a burst, and a burst of more than 10 bookings in 10 s is far above anything in `capacity.md`.

## Alternatives considered

- **Keep sending inside the request.** Simple and nothing is ever lost in memory. Rejected: measured 1.17 s per booking with a 1 s mail server, and a dead mail server would hold every booking for its timeout.
- **A queue with no limit.** Measured: a burst of 30 answered in 0.4 s, but nothing ever said no. 30,000 waiting emails were only 5 MB, and the last would go out 8 h 20 min later. Any restart in that time loses them, and while it happens the app looks healthy. With a dead mail server it grows until memory runs out. Rejected: a queue without a limit still has one; nobody chose it.
- **A limit, and wait for space when full** (`WriteAsync`). Nothing is refused, but the guest waits for a slot behind a slow mail server, so the Step 1 problem comes back exactly when the server is slow. Rejected.
- **A limit, and drop silently** (`DropWrite`, `DropOldest`). The guest never waits, but nobody learns an email was dropped: four `TryWrite` calls into a full channel of two all answered true and only two items were kept. `DropOldest` would also throw away an email that was already accepted. Rejected: S3 says every failed message is counted.
- **A transactional outbox now** (save the email job in PostgreSQL in the same transaction as the reservation, and send from that table). This is the real fix for a killed process. Deferred to P17: it needs a table, a poller, retries, and a decision about sending twice. The in-memory queue is the step before it.
- **Other concurrency shapes** (actor, reactive pipeline, fork–join, structured concurrency, STM). Compared in `design-notes.md` (P10 Step 7). None fits a stateless one-stage job better; I used the structured-concurrency idea for the shutdown.

## Consequences

- Good: the guest no longer waits for the mail server. With a 1 s sender a booking answered in 36 ms. With a mail server taking 10 minutes an email, 30 bookings still answered in 0.4 s (slowest 236 ms), and all 30 were saved.
- Good: overload is visible. 19 refusals in a burst of 30 were counted, and exactly 19 guests were told `notificationFailed: true`. A polite stop logs what was not sent.
- Good: four tests keep it: the booking does not wait, a burst over the bound is refused, counted and reported, closing sends everything accepted, and a send that fails after the answer is counted. Each failed when I broke the code it protects.
- Bad: `notificationFailed` changed meaning. It now reports a refused email only. An email that fails after the answer is counted in `notificationsFailed` but never reaches the guest. The contract says so.
- Bad: `kill -9`, a crash or a power cut loses up to 11 emails (10 queued, 1 in flight) with no trace. Measured: 8 lost, and the counters died with the process. The reservations are safe in PostgreSQL.
- Bad: a send that never returns holds a worker until the app stops, and no counter calls it failed. A real sender needs a timeout.
- Bad: every running copy of the app has its own queue and its own counters, so with two instances `/stats` must be read on each.
- Neutral: `HOTEL_QUEUE_CAPACITY` and `HOTEL_WORKERS` can be changed without a new build. In normal running `notificationsRejected` should stay 0.

## Revisit when

P17 brings the transactional outbox; `notificationsRejected` grows in normal running; the provider limits the rate or charges per call (then batching, a reactive pipeline); or a second kind of message (SMS) shares the worker.
