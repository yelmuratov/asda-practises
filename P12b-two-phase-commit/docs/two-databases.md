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
