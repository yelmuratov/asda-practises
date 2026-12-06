# ADR-007: A booking and its deposit commit together, with two-phase commit

Status: Superseded by ADR-008 (P12c, 6 December 2026): the money moved to a card company, which does not take part in two-phase commit. Was Accepted, 6 December 2026. Builds on ADR-003 (booking concurrency), ADR-005 (safe retry) and ADR-006 (read replica).

## Context

From P12b a booking takes a deposit from the guest's account: 30% of the stay's price (card 6), so 72 EUR for two nights at 120. The accounts are in a second PostgreSQL, the payments database, which commits on its own and stands in for the system that holds the guests' money.

Committed one after the other, the two leave a gap. In Step 2 I committed booking R901 on the hotel database, and the session on the payments database ended before its COMMIT. The result was a Confirmed booking with no payment, and nothing anywhere recorded that the two belonged together (`two-databases.md`). No order of the two COMMITs removes that gap.

## Decision

- **The app is the coordinator.** A booking that took a deposit commits with two-phase commit, in this order:
  1. the deposit (a conditional `UPDATE` of the account, then the payment row) in the request's payments transaction;
  2. the booking in the request's hotel transaction, as since P09;
  3. `PREPARE TRANSACTION 'booking-R<n>'` on the hotel database, then `'payment-R<n>'` on payments;
  4. the decision: one row in `decisions` (hotel database), in a transaction of its own;
  5. `COMMIT PREPARED` on the hotel database, then on payments.
- **A no means abort.** If either `PREPARE` fails, the coordinator writes abort, rolls back every promise it asked for (except where PostgreSQL said no out loud), and the guest gets 503 `NotBooked`. A deposit the account cannot pay is refused before anybody promises: 402 `DepositDeclined`. A payments database that does not answer: 503 `NotBooked`.
- **After the decision nothing is undone.** A `COMMIT PREPARED` that fails is logged "Not finished" and finished later by hand. The guest is still told 201.
- **The decision first, always.** So a promise with no decisions row can only be rolled back, and one with a row is finished the way the row says (table in `two-databases.md`).
- **Only the booking uses it.** A request that took no deposit commits on the hotel database alone: a cancel, or a retry answered from its Idempotency-Key. Reads never touch the payments database.
- **Settings.** `max_prepared_transactions` is 10 on the hotel database, its replica and payments. The coordinator finishes on connections of its own. The payments database: 2 s to connect and no connection pool. Both databases keep the 30 s statement timeout.
- **Cancels.** A cancel does not give the deposit back. Card 7 allows a refund of a Paid deposit; it would be a second write across both databases, and is left for P12c.

## Consequences

- Good: no booking without its payment and no payment without its booking, through a crash. The coordinator died after the decision, and both halves were still there to finish (R376).
- Good: a no is clean. With the payments database's ten promise slots full, Omar got 503. The notebook said abort, the hotel's promise was undone, and nothing was booked or taken.
- Cost: every booking waits for the disk five times instead of two. On my laptop, 8.1–8.7 ms against 3.3–3.6 ms at the median, about 5 ms or 2.4 times (`two-phase-cost.md`). Between two cities, each of the five waits would also be a network round trip.
- Cost: the locks are held for the whole exchange. While a booking is prepared, nobody can book that room for those nights, and nobody can spend that guest's money.
- **The stuck promise.** If the coordinator dies between the phases, those locks stay held, with no error anywhere, until somebody finishes the promises from the decisions table. Measured:
  - Omar's overlapping booking and Maya's next booking each waited 30 s and got 500 and 503.
  - The promises outlived both requests.
  - Finished by hand from the row "R376 commit", Omar's next try answered 409 within 0.15 s.
- **Nothing finishes promises by itself.** The app does no recovery on start-up. Somebody has to watch `pg_prepared_xacts` on both databases and finish each promise the way `decisions` says. A recovery step on start-up is the obvious next piece.
- The statement timeout gives the guest an answer, not the room: a 500 for Omar, and a 503 for Maya whose detail ("did not answer") was wrong, since her statement was waiting on a lock.
- Ten promise slots per database: an eleventh booking in flight at once, or ten stuck promises, makes every booking answer 503.
- The confirmation email is queued, the search cache emptied and the read-your-writes cookie set inside the booking, before the unit of work commits. A booking aborted at its last step can still send an email. P12c's outbox is the fix.
- It works only because both databases are ours and both speak `PREPARE TRANSACTION`. A card company's system does not; for that, a saga (L06.4, P12c).

## Rejected

- **One after the other.** Fastest (3.3–3.6 ms), and it leaves the half-finished booking of Step 2.
- **One database for both.** One COMMIT, the cheapest correct answer, and the right one if the hotel could keep the money in its own database. Here the payments database stands for a separate system.
- **A saga:** commit each step and undo with a compensation when a later one fails. No locks across two systems, but the half-finished states are visible to others, and an undo can itself fail. L06.4, P12c.
- **No statement timeout (waiting for ever).** A guest's request would wait until somebody finishes the promise, holding the app's connection all that time. With a stuck promise and no one watching, that is every booking for the room.
- **The deposit worked out in `BookingService`** (120 EUR a night, as the activity sheet does). It would move a money rule out of Payments, against card 6.

## Revisit when

The payments database becomes a system the hotel does not run, which makes it a saga. Or the two databases are far apart, so the locks are held across network round trips. Or a promise is ever found stuck, which means adding recovery on start-up and an alert on `pg_prepared_xacts`.
