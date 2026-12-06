# ADR-005: A booking can be sent again safely, with an Idempotency-Key

Status: Accepted, 6 December 2026. Builds on ADR-003 (booking rule in PostgreSQL) and ADR-004 (email after the answer).

## Context

A client that gets no answer to `POST /reservations` cannot tell what happened. The request may never have arrived, the server may have failed before committing, or the booking may have been committed and only the answer lost. Only the third case leaves a reservation, and nothing the client can see tells the cases apart.

So the client has two bad choices. If it does not retry, a lost answer loses the booking. If it retries blindly, the third case meets P09's rule: the room is already booked for those nights, by this guest. On my app the retry got 409 Unavailable for Maya's own R331, with one reservation in her name (`retry-trace.md`). Her phone says she has no room, and the hotel holds one for her.

There is a second problem, about load. When many clients fail at the same moment (an overloaded app answering 503), clients that retry at once come back at the same moment and rebuild the overload.

## Decision

**The client names its intention.** `POST /reservations` accepts an optional `Idempotency-Key` header, 1 to 100 characters. The client makes it once, when the guest presses Book, and sends it unchanged with every attempt at that booking. Without the header the endpoint behaves exactly as before (contract 1.3.0).

**The key is claimed in the booking's transaction.** Each request runs in one transaction. A keyed booking inserts the key into `idempotency_keys` (the key is the primary key) with md5 of `guestName|guestEmail|room|checkIn|checkOut`, books as before, stores the reservation id and `notificationFailed` under the key, and commits. The key and the booking exist together or not at all. A foreign key stops a key from naming a booking that does not exist. A refused booking releases its key, so a later attempt may try again.

**A repeat is recognised by the database.** A second INSERT of the key fails with 23505 on `idempotency_keys_pkey`, caught by that SQLSTATE and that name only. The server reads the stored row:
- same hash: answer 201 with the stored reservation id and `notificationFailed`, byte for byte the first answer. Book nothing; queue no email.
- different hash: answer 422 `IdempotencyKeyReused`. The client reused a key for a different booking, and the server says so instead of guessing.

Two attempts with one key at the same moment cannot both book: the second INSERT of the key waits for the first transaction, then finds the key taken (measured: it waited about 1.1 s, then answered the same R356).

**Keys are kept 24 hours.** That is far longer than any client keeps retrying. A timer deletes older keys at start and every hour, so a key lives 24 to 25 hours.

**Clients retry with backoff, full jitter and a deadline**, using `Api/Retry.cs`. The ceiling starts at 100 ms and doubles to 3200 ms. Each wait is random from 0 to the ceiling. The client stops when the next wait would pass the caller's deadline, counting the attempts' own time. Only failures that may pass next time are retried (a timeout, a lost connection, a 5xx), never a 400 or 422.

**A deadlocked INSERT is tried once more** in `PostgresReservationStore.Save`. Two bookings of one room at the same instant can deadlock inside P09's exclusion constraint. This was found in P11 Step 3: a 500 instead of a 409. The second try waits for the winner and gets the ordinary 409.

## Consequences

- Good: a retry after a lost answer gets the booking the first attempt made, never a 409 for the guest's own room. Measured: a phone that waited 0.5 s against an app that needed 1 s got R360 on its third attempt, with one reservation.
- Good: the database decides what is a repeat, so this holds with two instances of the app too. Both use the same table.
- Good: a client bug (one key, two bookings) is reported plainly as 422.
- Good: two simultaneous bookings of one room now always end as 201 and 409. Eight pairs gave 6 deadlocks and no 500s.
- Cost: a table, a row per keyed booking (about 20 a day, `capacity.md`), a timer that deletes old keys, and one transaction per request (a BEGIN and a COMMIT more, even for a search).
- Cost: the 24-hour lifetime must not be shortened casually. A key deleted while a client still retries turns the retry back into a new booking, and P09's rule refuses it with 409: the bug this ADR fixes.
- Limit: the replay answers what the first attempt answered. If the reservation was cancelled in between, the replay still says Confirmed. `DELETE` and a future `GET` are how a client learns the current state.
- Limit: the guarantee covers only what happens in this database. The confirmation email is put on the in-memory queue (ADR-004) inside the transaction, before COMMIT. If COMMIT failed after that, the email would go out for a booking that does not exist. Writing the email job in the same transaction (the outbox, P17) closes this, as it closes ADR-004's `kill -9` loss.
- Limit: only clients that send a key are protected. Without one, a retry still gets the 409. The header is optional so that no existing client breaks.

## Rejected

- **Look for a matching booking before booking** (same guest, room and dates, then answer it). The lookup cannot tell "my lost booking" from "a booking someone made before and cancelled, or that I made yesterday on purpose", because a booking is not an intention. It also runs over the same network that just failed, and two attempts at the same moment would both find nothing.
- **Tell clients not to retry.** Then a lost answer loses the booking, and the guest has no way to find out.
- **A key made by the server** (the client asks for one before booking). The request that fetches the key can be lost as well, so it moves the problem one round trip earlier.
- **Store the whole answer body under the key.** The 201 body is built from the id and `notificationFailed`, so storing those two and building the body with the same code gives the same bytes. A stored body would also outlive a change of format between contract versions.
- **Put the key in the reservations table.** A refused booking has no row to hold its key, and the key would have to exist before the booking does.
- **Retry a fixed number of times, at once or with backoff alone.** Clients that failed together stay in step at every doubling. Without jitter they keep arriving together, and without a deadline they keep working for a caller who has gone.

## Revisit when

The booking calls something outside this database (a payment provider), because one transaction no longer covers it. Or the outbox arrives (P17), and the email job can join the key and the booking in one transaction. Or a client needs to retry longer than 24 hours.
