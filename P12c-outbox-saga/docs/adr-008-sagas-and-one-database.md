# ADR-008: Which of the hotel's jobs are sagas, and which stay inside one database

Status: Accepted, 6 December 2026. Supersedes ADR-007 (two-phase commit). Builds on ADR-003 (booking concurrency), ADR-005 (safe retry) and ADR-006 (read replica).

## Context

From P12c the guests' money is with a card company: another company's system. It commits every charge and refund before it answers, and offers exactly two calls, each carrying a request id the hotel makes. It will not hold a transaction open for the hotel, so ADR-007's two-phase commit cannot include it.

Step 1 also lost an email for good. I booked R380, the email was in P10's in-memory queue, and I killed the app. After the restart the booking was there and paid, and nothing anywhere knew an email was owed (`outbox-trace.md`).

## Decision

| Job | Decided | How |
|---|---|---|
| A room is never sold twice | Inside one database | The exclusion constraint `reservations_no_overlap`. Since P12c a Pending reservation holds the room too. |
| A booking and its deposit | A saga | Hold (Pending), charge `c-R<n>`, confirm. Progress in `saga_runs`. |
| The confirmation email | The outbox | A row in the confirmation's own transaction; a relay, a broker (Redis stream) and an email service. |
| A cancel | Inside one database | One status change. The deposit is not given back (ADR-007's rule, kept). |
| The guest's special request | Version vectors | One counter per machine. A clash is kept for the front desk, never decided by a clock. |

- **The app orchestrates the saga** (`Api/BookingSaga.cs`).
  - Each step commits on its own system at once.
  - The run's new state is written in the same hotel transaction as the step's own change, with the compare-and-set as its first write.
  - Each request id is made once, in the first step, and sent unchanged on every retry. The card company answers a request id it has seen from its own record.
- **The deposit is 30% of the stay's price** (card 6, as in P12b). It is worked out once, when the run starts, and kept in `saga_runs`.
- **When a later step is refused**, the transaction that decides "not booked" also lets the hold go and frees the Idempotency-Key. Only the money waits: the refund `r-R<n>` follows. The run ends `compensated`, or `stuck` when the card company refuses the refund.
- **The in-tray** is one query, read by a person every day. It lists every run nobody is driving, stuck or left halfway: `SELECT * FROM saga_runs WHERE state NOT IN ('done', 'compensated')`.
- **Recovery.** When the app starts, before it takes a request, it drives every unfinished run on from its state.
- **The outbox and the email service.**
  - The relay publishes a note before it marks it sent.
  - The email service records the note id, sends, commits, and only then acknowledges.
  - A note may be delivered twice, but it is recorded once. The email itself goes out twice only if the service dies, or the database fails, between sending it and committing its record.
- **Answers.** A repeat while a booking is still being made answers 409 BookingInProgress with `Retry-After: 1`. A charge followed by a refund gets titles of its own: 409 RoomWithdrawn and 503 DepositUnconfirmed (contract 1.6.0).

## Consequences

- Good: no email is owed by nobody. With the broker stopped, a booking still answered 201 in 0.08 s, and its email went out when the broker came back. A relay killed before marking left a note twice in the broker and the guest got one email.
- Good: a crash between the steps loses nothing and charges nothing twice. "Recovery: R387 was room_reserved, now stuck" sent `c-R387` again and was answered from the card company's record: one charge.
- Good: a stale copy is refused and a real clash is visible, in the `clashes` table, instead of one edit silently winning.
- **A booking is visibly half-made while its saga runs.** It is Pending in the database, and it holds the room. Every question "is this room free?" has to count Pending: the database does not know what it means.
- **Money and bookings can disagree for a while.** A guest's statement can show a charge and a refund for a booking that was never confirmed. Maya's R388 did exactly that.
- **A stuck run needs a person.** Nora's 72 (R387) is owed and nothing automatic will pay it.
- **Recovery happens only at start**, however long the app was down. A refund the card company could not be reached for waits until then. A real orchestrator would also retry on a timer.
- **A crash right after a commit costs the guest the answer.** It happened to Omar in Step 2 (R383) and to Nora in Step 4. The Idempotency-Key is how a client finds out what happened.
- **`outbox` and `emails` grow** with every booking, and nothing deletes from them yet. An `emails` row must outlive every repeat of its note, or the duplicate emails come back.
- **The broker is a second Redis**, written to disk on every note. The email waits for it; the booking does not.
- **P10's queue is gone.** `HOTEL_QUEUE_CAPACITY` and `HOTEL_WORKERS` are no longer read, and the five notification counters on `GET /stats` are always 0 (deprecated in 1.6.0).
- **Contract 1.6.0 changes what clients see:**
  - A repeat while its booking is being made answers 409 BookingInProgress, where P11 waited and answered 201.
  - 402, 409 RoomWithdrawn and 503 DepositUnconfirmed leave a Cancelled reservation. Cancelled now also means "never confirmed".
  - `notificationFailed` is always false.
  - The booking page has `specialRequest` and `version`.

## Rejected

- **Two-phase commit with the card company.** P12b showed it works when both databases are ours. The card company does not speak `PREPARE TRANSACTION`, and would not let the hotel hold its locks if it did.
- **A choreographed saga**, each module reacting to the last one's event. Nobody would own the question "is this booking finished?", and the hotel's booking is a process with a name, a state and an in-tray.
- **Keeping the confirmation in a queue in memory** (P10). An email is owed only as long as the process lives (Step 1).
- **Marking a note sent before publishing it.** If the relay died in between, the note would never be sent.
- **Last write wins on the special request.** A clock would keep one edit and drop the other without a word, and a tablet's clock 200 ms fast would decide which (`clash-report.md`).
- **Undoing newest first** (refund, then let the room go). The room and the run share a database, so letting the room go costs nothing and cannot fail on its own. The refund goes to another company, may take a while and may be refused. A guest told "not booked" should not keep a room held while they wait for their money.

## Revisit when

- A refund is ever left `compensating` for long: add a timer that drives unfinished runs, not only the start.
- The `emails` table grows large: delete rows older than any repeat can be, with that age written down.
- The hotel keeps its own money again: see the P12c design notes.
