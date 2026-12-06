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

## Step 4: a later step refused

- **The crash.** Nora booked R8 for 20-22 August 2028 (`nora-r8-august.json`), with the app started with `HOTEL_CRASH_AFTER_CHARGE=1`. The card company took 72 under `c-R387`, and the app died before the run said so. Its last line: `HOTEL_CRASH_AFTER_CHARGE: c-R387 is charged and the run still says room_reserved - stopping now.`
- **What Nora saw.** curl got `(52) Empty reply from server`: no answer at all.
- **What was left.** The money was taken (Nora 356.00 → 284.00), the run was at `room_reserved`, and R387 was Pending.
- **The hold, with no app.** While the app was down, R387 held R8. A booking of R8 for 21-23 August typed in psql was refused by `reservations_no_overlap`, because Pending counts.
- **Two things broke while the app was down.** R8 went out of service (`UPDATE rooms SET in_service = false`), and Nora's card was closed (`UPDATE accounts SET closed = true` on the card company).
- **The app started normally.** Its first line was `Recovery: R387 was room_reserved, now stuck.`:
  - It sent `c-R387` again. The card company answered Charged from its record: `charges` still has the one row, and Nora still has 284.00. (The run then went on to RoomWithdrawn, which only follows a Charged.)
  - The front desk refused R8. So, in one transaction, the run went to `compensating` (RoomWithdrawn, `r-R387`), R387 to Cancelled, and the key was freed.
  - The closed card refused the refund. The run went to `stuck`, with the note `refund r-R387 refused: the card is closed`.
- **The in-tray** lists R387: stuck, RoomWithdrawn, with that note. **Nora is owed 72.** Nothing automatic will pay it, because her card takes nothing. A person at the hotel has to pay it another way (a bank transfer, cash at the desk), then mark the run by hand.
- **The same with an open card.** R8 was back in service. Maya booked R8 for 20-22 September 2028 (`maya-r8-september.json`) with the crash switch on: `c-R388` charged, and Maya went 212.00 → 140.00. R8 went out of service again. The restart said `Recovery: R388 was room_reserved, now compensated.`: `c-R388` charge 72.00, then `r-R388` refund 72.00, and Maya was back at 212.00. R388 is Cancelled.
- **Afterwards.** R8 went back in service (the pipe is fixed). Nora's card stays closed. `saga_runs`: 1 done, 3 compensated, 1 stuck.
