# The booking as a saga

P12c makes a booking three steps that each commit on their own. First the room is held (Pending, with its run in `saga_runs` at `room_reserved`). Then the card company takes the deposit under `c-R<n>`. Then the booking is confirmed (Confirmed, run `done`, and the outbox note), in one hotel transaction. Measured on my laptop against the live databases: the hotel on 15432, the card company (the payments database) on 15434.

## Step 3: hold, charge, confirm

Two request files with fresh dates: R7 is already booked on the dates of the older files. Ali's is three nights, because his 100 covers a two-night deposit (72); three nights is 108.

| Booking | Answer | Reservation | saga_runs | Card company |
|---|---|---|---|---|
| R384, Maya, R7, 12-14 July 2028 (`maya-r7-july.json`) | 201 | Confirmed | done, Booked, 72.00 | c-R384 charge 72.00 |
| R385, Ali, R7, 25-28 July 2028 (`ali-r7-july.json`) | 402 DepositDeclined | Cancelled | compensated, DepositDeclined, 108.00 | c-R385 declined 0.00 |
| R386, Ali again, the same file | 402 DepositDeclined | Cancelled | compensated | c-R386 declined 0.00 |

- Maya's balance went from 284.00 to 212.00, and her email went out (note 9004, sent).
- Ali still has 100.00. His decline is kept under `c-R385`, so the same id would be declined for ever.
- R385 was Pending for a moment, and its hold was let go in the transaction that decided "not booked". Nothing was owed, so the run went straight to `compensated`.
- The same request sent again is a new attempt, with a new hold and a new request id (`c-R386`). With an Idempotency-Key it would be the same: the key was freed with the decision.
