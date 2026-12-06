# ADR-003: Keep the booking rule in PostgreSQL with an exclusion constraint

Status: Accepted, 2 December 2026. Builds on ADR-001 (modular monolith) and ADR-002 (cache).

## Context

The booking rule is: a room never has two Confirmed reservations for the same night (R3, scenario S2). Until P09 only `BookingService.Reserve` kept it, by checking for an overlap and then saving. With one request at a time that holds. With two at the same moment it does not: both checks find the room free, both inserts succeed, and the room is sold twice. `tools/race-http.cs` does this on every run (with `HOTEL_SLOW_STEP=1`), and `interleaving.md` has the statement-by-statement trace. In a single transaction this is write skew, so Repeatable Read would not stop it, and `SELECT … FOR UPDATE` on the reservations cannot either: at check time there is no overlapping row to lock.

The app keeps nothing between requests (`api-check.md`), so the easy way to grow is a second copy of it against the same database. In P09 Step 4 that second copy brought the double booking back at once.

## Decision

The rule lives in the `reservations` table, as a named exclusion constraint. This is what I ran on the running database; `db/init.sql` has the same constraint inside `CREATE TABLE reservations`, so a new database starts with it:

```sql
CREATE EXTENSION IF NOT EXISTS btree_gist;

ALTER TABLE reservations
    ADD CONSTRAINT reservations_no_overlap
    EXCLUDE USING gist (room WITH =, daterange(check_in, check_out, '[)') WITH &&)
    WHERE (status = 'Confirmed');
```

- Only Confirmed rows count, so a cancelled stay can be booked again; `'[)'` keeps check-out day free, as `DateRange` does.
- The check in `BookingService.Reserve` stays in front: it answers the ordinary case with a readable 409.
- `IReservationStore.Save` now promises to refuse an overlap with `OverlapRejectedException`. The PostgreSQL store keeps the promise by turning SQLSTATE 23P01 on `reservations_no_overlap` (only that one) into the exception; the list store keeps it by checking under its lock. `BookingService` answers `Unavailable` either way, so the guest gets the same 409 and never a database error.
- Reservation ids come from the sequence `reservation_ids`, not from counting rows, so two bookings at the same moment never both get R101.

## Alternatives considered

- **A lock inside the app** (check and save under one lock). Correct inside one process: `--race` now gives one guest R7. Rejected, because a second copy of the app has its own lock: in Step 4 Maya on 5080 and Omar on 5081 both got R7 (R108 and R109). It stays in the list store, which only ever runs as one process.
- **`SELECT … FOR UPDATE` on a guard row** (`room_booking_guard`, one row per room). Correct. Measured: the loser waited 733 ms for a room it never got, and every booking for a room queues behind the one before it for the whole transaction. It also needs a guard row for every room forever, including rooms added later, and it only protects code that remembers to take the lock. It is what I would use for a rule that does not fit inside one table.
- **Optimistic version check** on the same guard row. Correct, and nobody waited; the loser's `UPDATE … WHERE version = 0` matched 0 rows, and it rolled back and did its work again. Rejected because every write path needs the read-claim-retry code with a retry limit, and the rule still holds only where someone remembered it. It suits a hotel's rare clashes better than the lock, but the constraint needs no code at all.
- **Serializable isolation.** Correct without a schema change, but my check and save are not in one transaction today, so the unit of work would first have to open one, and then every request would need to catch serialization failures and retry. Too big a change for one rule; worth revisiting if a second rule of this kind appears.

## Consequences

- Good: the rule holds whoever writes the row: one instance, two instances (checked: one 201 and one 409) or someone typing `INSERT` into psql (refused).
- Good: two tests keep it true without a database: two bookings at the same moment through the API (one 201, one 409), and `Save` refusing an overlap with no check in front. With the list store's check removed, both fail.
- Bad: a booking can now fail at the `INSERT`, and the app must map that one error to 409. Matching both the SQLSTATE and the name matters: a duplicate id (23505) must stay a real error, not "room taken".
- Bad: the constraint only covers a rule inside the `reservations` table. A rule across two tables (for example a deposit that must be paid) needs a lock or a version check after all.
- Bad: it would not switch on over data that already broke it. I had to find the clashing pair and cancel R109 first. Any future constraint on live data needs the same clean-up, and a decision about which guest loses.
- Bad: `db/init.sql` only runs when the database is created, so the running database had to be changed by hand as well (sequence, extension, constraint). Two places to keep in step until there are real migrations (P22).
- Neutral: every write also updates a GiST index. At about 20 bookings a day (`capacity.md`) that cost cannot be measured.
- Neutral: a refused booking still uses up a sequence number (R113 and R115 in my runs), so ids have gaps.

## Revisit when

A second rule needs protecting that does not fit inside one table; or bookings become frequent enough for the index to show up in a measurement; or reservations are written by more than one service (P13 onwards), when this constraint becomes the only thing that still holds the rule.
