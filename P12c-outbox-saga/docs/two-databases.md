# Two databases, one booking

From P12b a booking writes two databases that each commit on their own: the reservation in the hotel database, and the deposit in the payments database. Measured on my laptop, all databases in Docker (`docker-compose.yml`).

## One after the other (Step 2)

Omar books R8 for the night of 24 December: booking R901, one night at 120 EUR, so a deposit of 36 EUR (30%, card 6). I played the app in two psql sessions, one per database, both kept open:

```text
-- Terminal 2 (hotel)                                   -- Terminal 3 (payments)
BEGIN;
INSERT INTO reservations VALUES ('R901', 'Omar', ...);
                                                        BEGIN;
                                                        UPDATE accounts SET balance = balance - 36
                                                          WHERE guest_email = 'omar@example.com' AND balance >= 36;   -- UPDATE 1
                                                        INSERT INTO payments VALUES ('R901', 'omar@example.com', 36);
-- another session meanwhile: R901 visible on hotel: 0, Omar's balance on payments: 500.00
COMMIT;
                                                        \q      <- the app dies before the second COMMIT
```

| Moment | Hotel database | Payments database |
|--------|----------------|-------------------|
| Both pieces of work done | R901 written, not committed: nobody else sees it | 36 taken from Omar, payment written, not committed: others still see 500.00 |
| The hotel database commits | R901 committed: everybody can see it | still not committed |
| The app dies before the second COMMIT | R901 Confirmed | the session ends with its transaction open, which is rolled back: no payment for R901, Omar still has 500.00 |

So a booking ended up with no payment. Both pieces of work were done before either database committed, so a declined deposit or a stopped database would have committed nothing. The gap between the two COMMITs is what nothing survives, and no order of the two removes it. Nothing anywhere records that the two belonged together, so nothing will ever finish the second half. The only repair is by hand, `DELETE FROM reservations WHERE id = 'R901'` (DELETE 1), and only if somebody notices.

## Promises first (Step 2)

The same booking, R902, with `PREPARE TRANSACTION` where `COMMIT` used to be. Each session prepares and quits, the way a crashed app's connections end:

```text
-- Terminal 2 (hotel)                                   -- Terminal 3 (payments)
BEGIN;
INSERT INTO reservations VALUES ('R902', 'Omar', ...);
PREPARE TRANSACTION 'booking-R902';
\q
                                                        BEGIN;
                                                        UPDATE accounts SET balance = balance - 36 ...;   -- UPDATE 1
                                                        INSERT INTO payments VALUES ('R902', 'omar@example.com', 36);
                                                        PREPARE TRANSACTION 'payment-R902';
                                                        \q
-- both opened again
SELECT gid FROM pg_prepared_xacts;   booking-R902      SELECT gid FROM pg_prepared_xacts;   payment-R902
R902 visible: 0                                         Omar's balance: 500.00
-- the coordinator: the decision first, then each database
INSERT INTO decisions VALUES ('R902', 'commit');
COMMIT PREPARED 'booking-R902';
                                                        COMMIT PREPARED 'payment-R902';
```

| Moment | Hotel database | Payments database |
|--------|----------------|-------------------|
| Both prepared | booking-R902: nobody can see R902 | payment-R902: Omar still shows 500.00 |
| Both psql sessions closed and opened again | still prepared | still prepared |
| Decision written | decisions: R902 commit | - |
| COMMIT PREPARED on both | R902 Confirmed | payment R902, 36.00; Omar has 464.00 |
| Afterwards | 0 prepared | 0 prepared |

The promises outlived the sessions that made them: a promise belongs to the database, not to the connection. Whoever comes back, a person or a restarted coordinator, can finish the job, because each side is still holding its half and the decisions row says which way. The replica listed no promises (`pg_prepared_xacts` was empty there) and showed R902 only after `COMMIT PREPARED`. It only ever replays what the primary committed.

## The app as the coordinator (Step 3)

Every booking now does what I typed by hand for R902. `BookingService` takes the deposit in the request's payments transaction, then saves the booking in its hotel transaction. When the answer is 201 and a deposit was taken, the unit of work hands both to the coordinator: `PREPARE TRANSACTION` on both, the decision row, `COMMIT PREPARED` on both. Live, with the app on 5080:

```text
Nora books R8 20-22 Mar 2028 (2 nights):  {"id":"R370","status":"Confirmed",...}                      [201 in 0.19 s]
Ali books R7 6-9 Mar 2028 (3 nights):     {"title":"DepositDeclined","status":402,...}                [402 in 0.03 s]
 Container hotel-booking-payments-1  Stopped
Maya books R8 12-14 Mar 2028:            {"title":"NotBooked","status":503,"detail":"The payments database did not answer, ..."}  [503 in 0.01 s]
 Container hotel-booking-payments-1  Started
Maya books the same again:               {"id":"R373","status":"Confirmed",...}                      [201 in 0.04 s]
```

| | Hotel database | Payments database |
|---|---|---|
| Reservations | R370 Nora, R373 Maya | - |
| Decisions | R370 commit, R373 commit (and R902 from Step 2) | - |
| Payments | - | R370 72.00, R373 72.00, R902 36.00 |
| Balances | - | Ali 100.00, Maya 428.00, Nora 428.00, Omar 464.00 |
| Still prepared | 0 | 0 |

The stopped payments database answered in 0.01 s, not 2: a stopped container refuses the connection at once, and the 2 s connect timeout is for a machine that does not answer at all. Ali's refusal and Maya's 503 each used a reservation id (R371, R372) and left nothing else. A sequence never gives a number back, and nothing needs it to.

**A "no" vote, live.** In the sheet's demo the abort path never runs against PostgreSQL, because Ali is refused before anybody promises. I made it run. I filled all 10 of the payments database's promise slots by hand (`BEGIN; PREPARE TRANSACTION 'filler-1';` ten times), then booked:

```text
Omar books R7 16-18 Mar 2028: {"title":"NotBooked","status":503,"detail":"The two databases could not both promise to commit, ..."}  [503 in 0.21 s]
app log: payment-R374 did not promise (53200: maximum number of prepared transactions reached).
hotel:    decisions R374 abort; Omar's booking: 0 rows; still prepared: 0
payments: Omar 464.00; his payment: 0 rows
-- fillers undone (ROLLBACK PREPARED), then the same booking again: R375, 201
```

The hotel database had promised booking-R374. The coordinator wrote abort and rolled that promise back. It did not touch payment-R374, because PostgreSQL had said no out loud (53200), so there was no promise under that name to undo.

Every answer of a booking, and what it leaves:

| Answer | Hotel database | Payments database |
|---|---|---|
| 201 | the reservation, and a decisions row: commit | the payment, and the deposit taken from the account |
| 402 DepositDeclined | nothing (one reservation id used) | nothing |
| 409 Unavailable | nothing | nothing: the deposit was rolled back with the booking |
| 503 NotBooked, payments not answering | nothing | nothing |
| 503 NotBooked, a database could not promise | a decisions row: abort; the booking's promise undone | nothing |
| 500, the decision could not be written | the booking, still prepared | the payment, still prepared: finish both by hand (Step 5) |

## The coordinator dies between the phases (Step 5)

I started the app with `HOTEL_CRASH_BETWEEN_PHASES=1`, which kills the process right after the decision is written, before either database is told. Maya booked R7 for 12–14 April 2028:

```text
curl: (52) Empty reply from server
app, its last line: HOTEL_CRASH_BETWEEN_PHASES: booking-R376 and payment-R376 are prepared and the decision is written; stopping before either database is told.
hotel:    pg_prepared_xacts: booking-R376;  decisions: R376 commit;  Maya's April booking visible: 0
payments: pg_prepared_xacts: payment-R376;  Maya's balance: 428.00
```

Maya does not know whether she has a room. Both databases are healthy, and neither may finish on its own. The hotel database may not commit, because for all it knows payments said no. It may not undo, because it promised and payments may already have been told to commit. So both wait, and the 72 is neither taken nor free.

**Who waits.** I started the app again, normally. Omar booked R7 for 13–15 April (the 13th is Maya's), and at the same moment Maya booked R8 for 20–22 April, which needs her account row again:

```text
-- hotel: who is waiting, and on what?
 pid | state  | wait_event_type |  wait_event   | blocked_by | query
 201 | active | Lock            | transactionid | {0}        | INSERT INTO reservations ...
-- payments
 1147 | Lock  | transactionid   | {0}           | UPDATE accounts SET balance = balance - ...
```

`{0}` is no process at all: a promise. The locks that no session holds (`pg_locks WHERE pid IS NULL`):

| Hotel database | Payments database |
|---|---|
| reservations: RowExclusiveLock and AccessShareLock | accounts: RowExclusiveLock |
| reservations_pkey, reservations_no_overlap: AccessShareLock | accounts_pkey: RowExclusiveLock |
| reservation_ids: RowExclusiveLock | payments: RowExclusiveLock |
| transactionid: ExclusiveLock | transactionid: ExclusiveLock |

Omar's pre-check found no committed booking and inserted. The overlap rule then found Maya's promised row and had to know how it ends. Maya's second booking waited for her own account row.

Both gave up after 30 s, the default statement timeout, which I kept on both databases:

```text
Omar:  [500 in 30.17 s]   app log: InvalidOperationException ... ---> System.TimeoutException: Timeout during reading attempt
Maya:  {"title":"NotBooked","status":503,"detail":"The payments database did not answer, so nothing was booked."}  [503 in 30.12 s]
-- afterwards: hotel booking-R376, payments payment-R376: still prepared
```

The timeout gave each guest an answer and freed the app's connection. It freed neither the room nor the money. Omar got a bare 500 for what is really "this room is in an unfinished booking". Maya's 503 detail is not even true: the payments database did answer; her statement was waiting on her own stuck promise.

**Finishing it.** Omar tried again. While his request waited, I read the notebook and finished both the way it says:

| The decisions table says | On both databases | Why |
|---|---|---|
| commit | `COMMIT PREPARED` | the app decided before it died; one database may already have been told |
| no row for that reservation | `ROLLBACK PREPARED` | the decision is always written first, so nobody can have been told to commit |
| abort | `ROLLBACK PREPARED` | the app decided to undo it |

```text
10:21:21.272 Omar books R7 13-15 Apr 2028 again
SELECT reservation_id, decision FROM decisions WHERE reservation_id = 'R376';   R376 | commit
10:21:23.416 COMMIT PREPARED 'booking-R376';            -- hotel
10:21:23.561 Omar: {"title":"Unavailable","status":409,...}  [409 in 2.28 s]
             COMMIT PREPARED 'payment-R376';            -- payments
hotel:    R376 Maya R7 2028-04-12..14 Confirmed; still prepared 0
payments: payment R376 72.00; Maya 356.00, Omar 392.00 (unchanged); still prepared 0
```

Omar's waiting INSERT learned how the promise ended 0.15 s after the hotel database was told, and got the honest answer, 409. This is what a recovery job does: list every promise, look up its decision, finish it that way. My app does not do it by itself on start-up; ADR-007 says who watches.
