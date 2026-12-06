# ADR-006: Reads that may be a moment old go to a replica; a guest's own reads do not

Status: Accepted, 6 December 2026. Builds on ADR-002 (search cache), ADR-003 (booking rule) and ADR-005 (safe retry).

## Context

Every request went to one PostgreSQL, and most requests only read: a guest searches many times for each booking (`capacity.md`: 1 440 searches per booking), and refreshes her booking page. A second PostgreSQL that copies the first, a replica, can take those reads off the server that takes the bookings. But it copies a moment later. Measured on my laptop (`replica-lag.md`):
- 1–3 ms behind after a booking-sized write;
- 89–141 ms behind straight after a burst of 200 000 rows, when it was 16–32 MB of log behind.

In that moment the replica answers truthfully about an older hotel. With its replay paused, Maya booked R362, and her refresh read the replica and got 404. After a cancel, everybody but Maya was told R363 was still Confirmed. And a search that missed the cache read the replica's old answer, and Redis repeated "R7 is free" for 30 seconds, even to the guest who had just booked R7.

## Decision

**Writes stay on the primary**, with every read a write makes: the overlap check, the idempotency key and the INSERT run in the booking's one transaction (ADR-005). Nothing inside a write reads the replica.

**Reads that may be a moment old go to the replica**, with no transaction:
- `GET /reservations/{id}`, the booking page;
- `GET /rooms/availability` when Redis has no copy.

**Except a guest who has just written.** A booking (201) or a cancel (204) sets the cookie `hotel-wrote-at`. For 5 seconds after it, that client's booking page and searches read the primary.

**And except the search cache in the 5 seconds after anybody's write.** A booking or cancel also sets `availability:written` in Redis for 5 seconds. A search that misses the cache meanwhile reads the primary, because its answer is about to be copied for everyone.

**5 seconds** (`HOTEL_READ_YOUR_WRITES_SECONDS`) is about 30 times the worst lag I measured.

**If the replica does not answer** (stopped, starting, refusing connections), the read is asked again on the primary. Every read says which server answered in `Hotel-Read-From`.

**The primary does not wait for the replica** before confirming a commit (asynchronous replication).

## Consequences

- Good: the replica takes the booking pages and the cache misses of everybody who has not written in the last 5 seconds. The primary keeps the bookings and a few reads after each one (about 20 bookings a day).
- Good: a guest always sees her own booking and her own cancel on the device she made them from (tests; live with the replica paused: her refresh came from the primary, everyone else's from the replica).
- Good: the search cache never keeps an answer older than the last booking, as long as the replica is under 5 seconds behind. Measured: before the marker, 30 seconds of "R7 free" after R7 was booked; with it, "R8 only" from the first search.
- Good: a stopped replica stops nothing. Reads fell back to the primary, a booking took 0.19 s, and the replica caught up through its slot when it came back.
- Limit: everybody else may see the hotel a moment behind: a booking page that says 404 or Confirmed for a few milliseconds. A search answered from Redis was always up to 30 seconds old (ADR-002); that is unchanged.
- Limit: the promise belongs to the device. Maya on her laptop has no cookie and reads the replica like anybody else.
- Limit: 5 seconds is a bet. A replica paused, restarting or buried under a huge burst can be further behind, and then both promises break again. Nothing watches the lag yet. A check that sends all reads to the primary while `bytes_behind` is large would close this, and belongs with monitoring (P23).
- Limit: a replica that accepts the connection and then never answers is not detected. Reads sent to it wait, and hold threads while they do. Limiting that wait is a timeout; P12 does not add one.
- Limit: the replica does not protect bookings. If the primary's disk is lost, bookings the replica had not received yet are lost with it, and those guests were told 201. There is no failover; the replica is for reads.
- Cost: a second server; one more Redis `GET` per cache miss; a cookie on every write; one slot that can hold up to 1 GB of log on the primary for a replica that is gone.
- Noted for S4: the booking page shows room, dates and status to anyone who knows an id, and ids are easy to guess. It shows no name or email.

## Rejected

- **Every read on the primary.** Always correct, and the replica does nothing.
- **Make every commit wait for the replica** (`synchronous_commit = remote_apply`). No read is ever behind, and a commit cost about 1 ms more on one machine (3.1–3.5 ms instead of 1.5–2.4). But with the replica stopped no booking finished at all: Ali's COMMIT waited, his phone gave up after 10 seconds, and the booking appeared later without him being told. One machine stopping would stop the hotel taking bookings.
- **Carry the write's log position (LSN) instead of a time.** The cookie would hold the position after the commit, and a read would use the replica only once it has replayed that far. That is precise, with no window to guess. It costs a question to the replica on every read, and the position has to be read after each commit. It is worth it when 5 seconds is too long or too short to be safe.
- **Remember recent writers in the app's memory.** That fails with two copies of the app (P09): a note in one copy is invisible to the other. A cookie travels with the request.
- **Accept the stale cache**, as the activity sheet's ADR does. Measured, it was 30 seconds of a wrong answer to everyone, the guest who booked included. The marker costs one Redis `GET`.

## Revisit when

The replica moves to another machine or another data centre, where lag of more than 5 seconds becomes possible. Or the hotel needs a standby that can take over bookings (failover), which is a different job from a read replica. Or lag is monitored, and the routing can follow the measurement instead of a fixed window.
