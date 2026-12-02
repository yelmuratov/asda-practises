# The interleaving that double-books R7

The rule: **a room never has two Confirmed reservations for the same night** (R3 in `requirements.md`, S2 in `quality-scenarios.md`). Before P09 the only thing keeping it was the check in `BookingService.Reserve`: ask whether the room is free, then save. This file is how that check let two guests have R7, what I tried against it and what each repair cost.

## What I ran

The app on http://localhost:5080 with `HOTEL_SLOW_STEP=1` (every booking waits 1 s between its check and its save), R7 free for 12–14 November, then `dotnet run tools/race-http.cs`:

```text
Maya and Omar book R7 for 2026-11-12 to 2026-11-14 at the same moment.

Maya -> after 1.08 s: 201 Created {"id":"R104","status":"Confirmed","notificationFailed":false}
Omar -> after 1.52 s: 201 Created {"id":"R105","status":"Confirmed","notificationFailed":false}

Accepted bookings for R7 on 12-14 Nov: 2
DOUBLE BOOKED: R7 was sold twice for the same nights.
```

And in psql:

```text
  id  | room |  check_in  | check_out  |  status
------+------+------------+------------+-----------
 R104 | R7   | 2026-11-12 | 2026-11-14 | Confirmed
 R105 | R7   | 2026-11-12 | 2026-11-14 | Confirmed
(2 rows)
```

The ids are R104 and R105, not R101 and R102, because my database still had R101–R103 from P07 and P08 and the new sequence starts above them.

## The interleaving, statement by statement

I ran the race once more with EF Core's SQL log switched on (`Logging__LogLevel__Microsoft.EntityFrameworkCore.Database.Command=Information`) and wrote the statements down in the order the log shows them. That run gave R106 and R107.

| # | Maya's request | Omar's request (sent 0.5 s later) | R7, 12–14 Nov, in PostgreSQL |
|---|---|---|---|
| 1 | `SELECT EXISTS (… overlap …)` → false | | no Confirmed reservation |
| 2 | waits (slow step) | `SELECT EXISTS (… overlap …)` → false | unchanged: Maya has saved nothing yet |
| 3 | `SELECT nextval('reservation_ids')` → 106 | waits (slow step) | unchanged |
| 4 | `INSERT R106`, saved at once → 201 | waits (slow step) | R106 Confirmed, visible to everyone |
| 5 | | `SELECT nextval('reservation_ids')` → 107 | R106 |
| 6 | | `INSERT R107`, saved at once → 201 | R106 and R107 Confirmed for the same nights |

Both checks told the truth when they ran. Omar decided at row 2 and never asked again: at row 6 Maya's row had already been visible for half a second, and nothing in his request looked. The bug is the gap between row 2 and row 6. The check and the save are two separate statements, and another request fits between them.

In my app the two statements are not even in one database transaction: the unit of work is a `DbContext` per request, and the `INSERT` is saved on its own. So raising the isolation level alone would change nothing here, because there is no transaction around the check and the save for it to apply to.

## Which anomaly this is

A check-then-act race. If the check and the save were in one transaction it would be **write skew**: both transactions read the same set (the Confirmed reservations that overlap the stay), both find it empty, and each inserts a different row. It is not a lost update, because neither request overwrites the other's row. Repeatable Read does not stop it, because no row that either request read ever changes. Serializable would stop it, by noticing the pattern and aborting one transaction, which then has to be retried.

## Why locking the reservation rows cannot fix it

`SELECT … FOR UPDATE` locks the rows the query returns. At row 1 and row 2 the overlap query returns no rows, so there is nothing to lock, and both requests go on. You cannot lock a reservation that does not exist yet. That is why Step 5 locks a row that always exists instead.

## The four repairs, and what each one cost

| Repair | Did it stop the double booking? | What it cost, measured |
|---|---|---|
| A lock inside the app (the list store checks and saves under one lock) | One instance: yes, `--race` now prints "Only one guest has R7." Two instances: no. | Almost nothing to run, and worth nothing once there are two processes: Step 4 sent Maya to 5080 and Omar to 5081 and got R108 **and** R109. The real app does not even pass this lock, because it uses the PostgreSQL store. |
| `SELECT … FOR UPDATE` on a guard row (`room_booking_guard`, one row per room) | Yes | Omar's `FOR UPDATE` **waited 733 ms**, for as long as Maya held the row, and then his check saw 1 and refused. Every booking for a room queues behind the one in front, for as long as its transaction lasts. |
| Optimistic version check (same guard row, `UPDATE … WHERE version = 0`) | Yes | **Nobody waited**: every statement took 3 ms or less. Omar claimed version 0 first; Maya's `UPDATE` matched 0 rows (0.8 ms), so she rolled back, read and checked again, and was refused. The loser does its work twice, and the retry needs a limit. |
| Exclusion constraint `reservations_no_overlap` | Yes: one 201 and one 409 on one instance and on two, and a direct `INSERT` in psql is refused | Needs the `btree_gist` extension; the app must turn SQLSTATE 23P01 into a 409; it only covers a rule inside one table; and it would not switch on until I had cancelled R109. |

A rule that several processes must obey has to live in the thing they all share. For this app that is PostgreSQL.

The two middle repairs answer the same question in opposite ways: `FOR UPDATE` makes the loser **wait**, the version check makes the loser **redo**. Both work, and both only protect code that remembers to take the lock or check the version.

### How I measured the guard-row repairs

Two psql sessions run side by side: Maya's script holds its transaction open with `pg_sleep(1)` between its check and its save, like the slow step; Omar's script starts 0.3 s later. Each statement prints `clock_timestamp()`, and `\timing` gives how long it took. I used R7 for 20–22 November, because the double booking from Step 4 (R108, R109 on 12–14 November) was kept for Step 7.

`FOR UPDATE` (times from Maya's `BEGIN`):

```text
0.000 s  Maya BEGIN, locks the R7 guard row, checks: 0
0.281 s  Omar BEGIN, asks for the R7 guard row ... waits
1.010 s  Maya INSERT R110
1.014 s  Maya COMMIT, the lock is released
1.015 s  Omar gets the row (his SELECT ... FOR UPDATE took 733 ms), checks: 1, refuses, inserts nothing
```

Version check (times from Maya's first read):

```text
0.000 s  Maya reads version 0 (no lock), checks: 0
0.302 s  Omar reads version 0 (no lock, no wait), checks: 0
0.305 s  Omar UPDATE ... WHERE version = 0 -> UPDATE 1
0.307 s  Omar INSERT R111, COMMIT
1.004 s  Maya UPDATE ... WHERE version = 0 -> UPDATE 0, ROLLBACK
1.006 s  Maya starts again: version 1, checks: 1, refuses
```

## What it took to turn the constraint on

The first try failed because a GiST index cannot compare text with `=` on its own:

```text
ERROR:  data type text has no default operator class for access method "gist"
```

After `CREATE EXTENSION btree_gist` it failed again, this time because of my own data: Step 4 had left two Confirmed reservations for R7 on 12–14 November.

```text
ERROR:  could not create exclusion constraint "reservations_no_overlap"
DETAIL:  Key (room, daterange(check_in, check_out, '[)'::text))=(R7, [2026-11-12,2026-11-14)) conflicts with key (room, daterange(check_in, check_out, '[)'::text))=(R7, [2026-11-12,2026-11-14)).
```

I listed every pair of Confirmed reservations that share a room and a night (a self-join of `reservations`). There was one pair, R108 and R109. I cancelled R109, the later booking, with `DELETE /reservations/R109`, the same cancel the hotel uses; in a real hotel someone would also have to call Omar. After that the `ALTER TABLE` worked, and I dropped `room_booking_guard`, because the constraint needs no row to lock. A rule turned on over live data always starts like this: whatever broke it while nothing enforced it is still in the table.

## What I kept

The exclusion constraint, with the check in `BookingService` left in front of it. The constraint is the only repair that nothing can forget: a second instance, a new endpoint, a script or someone typing `INSERT` into psql all meet it. The check stays because it answers the ordinary case with a clean 409 before anything is written; the constraint is what keeps the rule when two requests pass the check together. The decision and the rejected repairs are in `adr-003-booking-concurrency.md`.
