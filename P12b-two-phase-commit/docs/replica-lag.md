# The replica, and how far behind it runs

Since P12 the hotel has two PostgreSQL servers. The primary (`db`, 127.0.0.1:15432) takes every write. The replica (`replica`, 127.0.0.1:15433) copies every change the primary commits, a moment later, and answers reads only. Both run in Docker on my laptop, from the same `postgres:18-alpine` image.

## The replica, started

On its first start the replica copies the whole database with `pg_basebackup`, through the replication slot `replica`, and from then on it follows the primary's stream of changes. The three checks:

```text
-- on the primary
 client_addr |   state   | sync_state
-------------+-----------+------------
 172.23.0.4  | streaming | async

-- on the replica
 pg_is_in_recovery
-------------------
 t

-- a write on the replica
ERROR:  cannot execute INSERT in a read-only transaction
```

Its log: `started streaming WAL from primary at 0/3000000 on timeline 1`. Both servers hold the same data straight away:

```text
db: 248 reservations, 8 keys, highest R361
replica: 248 reservations, 8 keys, highest R361
```

`sync_state` is `async`: the primary confirms a commit without waiting for the replica. That is why the replica can be behind, and the rest of this file measures by how much.

## How far behind

Measured on 2026-12-06, both servers on my laptop. Each burst inserts 200 000 rows of about 100 bytes in one statement. To time it exactly, a loop on the replica watches for the burst's last row (by primary key) and notes when it appears. The primary notes when its INSERT committed, and both containers read the same host clock. The two columns of `pg_stat_replication` are read on the primary in the same session as the INSERT, straight after it, and again one second later.

| Moment | replay_lag | bytes_behind | Replica had the last row after |
|---|---|---|---|
| Nothing happening | 1.6 ms (empty when nothing has been written for a while) | 0 | |
| Burst 1, straight after | 356 ms | 16 482 784 | 141 ms |
| Burst 2, straight after | 246 ms | 28 288 704 | 126 ms |
| Burst 3, straight after | 225 ms | 31 559 352 | 89 ms |
| One second after each burst | 143, 131, 95 ms | 0 | |
| One row (a booking-sized write) | 1.5–1.8 ms | 0 | 1–3 ms |

The one-row times come from my first run. In the second run the primary's timestamp was taken a few milliseconds late, inside the query on `pg_stat_replication`, and the replica appeared to have the row 3–4 ms before the commit. That is below what this method can measure; the bursts are not affected by an error that small.

So the replica is about a millisecond behind for a booking, and 90–150 ms behind straight after a burst of 200 000 rows. A read sent to it in that moment can miss the write.

**Which number to trust straight after a large write: `bytes_behind`.** It is the distance between two positions in the same log, right now: 16–32 MB still to apply, then 0. `replay_lag` is about the past. Straight after a burst it said 225–356 ms, which is more than the 89–141 ms the replica still needed. It is the time the last confirmed position took, and part of the burst had been waiting on the primary since the INSERT began. The sheet expected it to still show the quiet figure; on my laptop it showed an old, larger one. Either way it does not answer "is the replica behind now?". And a third way often seen, `now() - pg_last_xact_replay_timestamp()` on the replica, keeps growing on a quiet system that is perfectly up to date.

## The empty refresh

The booking page (`GET /reservations/{id}`) and the search's cache miss now read the replica, and every read answers with `Hotel-Read-From: replica` or `primary`. To make the replica's millisecond last long enough to look at, I paused its replay (`SELECT pg_wal_replay_pause();` on the replica), then booked and opened the booking page:

```text
-- replica replay paused: paused
HTTP/1.1 201 Created
{"id":"R362","status":"Confirmed","notificationFailed":false}
-- the booking page for R362, at once:
HTTP/1.1 404 Not Found
Hotel-Read-From: replica
{"title":"NotFound","status":404,"detail":"There is no reservation R362."}
-- bytes the replica has not applied: 13696

-- replay resumed; the booking page again:
HTTP/1.1 200 OK
Hotel-Read-From: replica
{"id":"R362","room":"R7","checkIn":"2027-12-12","checkOut":"2027-12-14","status":"Confirmed"}
```

The booking was committed on the primary and Maya was told 201. Her refresh went to the replica, which answered truthfully about the rows it had: there was no R362 yet. Nothing was broken; it was 13 696 bytes behind. Normally that lasts about a millisecond, so she would see this rarely, and it would never reproduce when she reported it. That is the worst kind of bug.

A search that missed the cache read the replica too (`Hotel-Read-From: replica`). The same search again came from Redis, with no header.

## Her own reads go to the primary

A booking (201) or a cancel (204) now sets the cookie `hotel-wrote-at` with the time of the write, kept 5 seconds. While a client sends it back, its booking page and its searches read the primary. With the replica's replay paused again, and curl keeping the cookie as a browser would (`-c` to store it, `-b` to send it):

```text
HTTP/1.1 201 Created
Set-Cookie: hotel-wrote-at=1796533055205; max-age=5; path=/; samesite=lax; httponly
{"id":"R363","status":"Confirmed","notificationFailed":false}
Maya's refresh, cookie sent back:  200 OK         Hotel-Read-From: primary  {"id":"R363",...,"status":"Confirmed"}
anybody else, no cookie:           404 Not Found  Hotel-Read-From: replica  There is no reservation R363.
Maya again 6 s later, same jar:    404 Not Found  Hotel-Read-From: replica  There is no reservation R363.
```

Then Maya cancelled R363, again with the replica paused:

```text
HTTP/1.1 204 No Content
Set-Cookie: hotel-wrote-at=1796533062738; max-age=5; path=/; samesite=lax; httponly
Maya's refresh, cookie sent back:  200 OK  Hotel-Read-From: primary  {"id":"R363",...,"status":"Cancelled"}
anybody else, no cookie:           200 OK  Hotel-Read-From: replica  {"id":"R363",...,"status":"Confirmed"}
-- replay resumed; no cookie:      200 OK  Hotel-Read-From: replica  {"id":"R363",...,"status":"Cancelled"}
```

The cancel shows the other face of a replica that is behind. It does not only miss new rows; it shows old values as if they were current. Without the cookie the replica said Confirmed for a reservation that was already cancelled. Maya, who made the change, always saw it; nobody else is promised more than "a moment behind".

Six seconds after her booking the cookie had expired, and the replica (still paused) answered 404 even to her. The promise rests on a bet: that the replica is never more than 5 seconds behind. I measured at most about 150 ms, but a replica that is paused, restarting or buried under a huge burst breaks that bet. ADR-006 says what then.

## The search cache keeps the replica's old answer

The cookie protects the guest who wrote, on her booking page. The search has a second problem, because its answer is shared. A booking drops every cached search (P08). The next search, by anybody, misses the cache, reads the replica, and puts that answer in Redis for everybody, for 30 seconds. If the replica has not applied the booking yet, the old answer is what gets kept. With the replica paused:

```text
Maya books R7 20-22 Dec 2027: 201
Omar searches 20-22 Dec:       200  Hotel-Read-From: replica  {"rooms":[{"number":"R7"},{"number":"R8"}]}
-- replay resumed; the replica has the booking: 1 row
Omar searches again:           200  (Redis)                   {"rooms":[{"number":"R7"},{"number":"R8"}]}
Maya searches, with her cookie: 200 (Redis)                   {"rooms":[{"number":"R7"},{"number":"R8"}]}
Omar books R7 20-22 Dec:       {"title":"Unavailable","status":409,...}
30 s after the first search:   200  (Redis)                   {"rooms":[{"number":"R7"},{"number":"R8"}]}
```

The replica caught up in a moment, but Redis did not. It went on saying R7 was free for its full 30 s, even to Maya, who had just booked R7: her search asks Redis first, and the cookie does not help there. Omar believed it and was refused with 409. The room was never sold twice, because the primary's constraint holds, but the cache turned a lag of milliseconds into 30 seconds of wrong answers.

The fix is the cookie's idea, applied to the shared cache. When a booking or a cancel drops the cached searches, it also sets a marker in Redis, `availability:written`, that expires after the same 5 s. While the marker is there, a search that misses the cache reads the primary, so the copy Redis keeps is never older than the booking. The marker is set before the version is raised, so no search can miss under the new version without seeing it. The same experiment on 24–26 December:

```text
Maya books R7 24-26 Dec 2027: 201
Omar searches 24-26 Dec:        200  Hotel-Read-From: primary  {"rooms":[{"number":"R8"}]}
Omar searches again (Redis):    200                            {"rooms":[{"number":"R8"}]}
Maya searches, with her cookie: 200                            {"rooms":[{"number":"R8"}]}
-- 6 s later, replica still paused; a search for other dates (a miss):
Omar searches 27-29 Dec:        200  Hotel-Read-From: replica  {"rooms":[{"number":"R7"},{"number":"R8"}]}
```

The cache now held the right answer, for Omar and for Maya. Five seconds after the booking, misses went to the replica again. The cost is one more Redis `GET` per cache miss, plus the misses in the 5 s after each booking (about 20 a day) going to the primary. The bet is the same as the cookie's: a replica more than 5 s behind would let an old answer into the cache again.

## When a machine stops

**Experiment 1: stop the replica**, with the replication as built (asynchronous).

```text
-- replica stopped
GET /reservations/R362: 200 OK  Hotel-Read-From: primary
app log: The replica did not answer (Connection refused); reading from the primary.
Nora books R7 5-7 Jan 2028: 201 in 0.19 s
 slot_name | active | bytes_kept
 replica   | f      |        464
-- replica started again
   state   | sync_state | bytes_behind
 streaming | async      |            0
the replica has Nora's booking: R366 Confirmed
GET /reservations/R362: 200 OK  Hotel-Read-From: replica
```

Reads fell back to the primary, bookings never needed the replica, and the slot kept what the stopped replica missed. When it came back it caught up by itself, R366 included, and reads went to it again.

**Experiment 2: make every booking wait for the replica**, then stop it. On the primary, `synchronous_standby_names = '*'` and `synchronous_commit = 'remote_apply'`: a COMMIT is confirmed only once the replica has applied it.

```text
   state   | sync_state
 streaming | sync
Nora books R8 12-14 Jan 2028: 201 in 0.26 s  {"id":"R367",...}
read at once, no cookie: 200 OK  Hotel-Read-From: replica      <- no read is ever behind
 Container hotel-booking-replica-1  Stopped
-- on the primary, while Ali waits:
 wait_event | state  | query
 SyncRep    | active | COMMIT
 alis_bookings
             0
Ali books R7 25-27 Jan 2028, key k-ali: 000 in 10.00 s          <- no answer at all
 Container hotel-booking-replica-1  Started
 alis_bookings | min
             1 | R368
Ali's phone retries with the same key: {"id":"R368","status":"Confirmed","notificationFailed":false} 201 in 0.11 s
```

While the replica was up, a read without a cookie saw Nora's booking at once: nothing was ever behind. Then the replica stopped, and the next booking could not finish. Ali's COMMIT waited in `SyncRep`, nobody else could see his booking (count 0), and his phone gave up after 10 s. When the replica came back, the COMMIT finished and R368 existed: a booking Ali was never told about. That is P11's lost answer, made by the database this time. His phone's retry with the same key got R368, so P11 is what made it harmless. A statement timeout would not have helped: it covers the INSERT, not the wait after COMMIT.

What waiting costs one single-row commit, five commits each, psql `\timing`, both servers on my laptop:

| Setting | Time per commit |
|---|---|
| Do not wait for the replica (`local`) | 1.5 – 2.4 ms |
| Wait until the replica has it on disk (`on`) | 2.7 – 3.6 ms |
| Wait until the replica has applied it (`remote_apply`) | 3.1 – 3.5 ms |

About a millisecond more on one machine; between two data centres it would be a network round trip more for every booking. The real cost is experiment 2: one stopped replica stops every booking. I put the primary back (`ALTER SYSTEM RESET` for both, `sync_state = async`), which is how P12 leaves the hotel.

## Two copies of the app

The cookie is on the guest's side, so it works whichever copy of the app answers. With the replica's replay paused, Maya booked on the copy on 5080 and refreshed on the copy on 5081:

```text
Maya books R8 3-5 Feb 2028 on 5080: 201 {"id":"R369","status":"Confirmed","notificationFailed":false}
her refresh on 5081, with the cookie: 200 OK         Hotel-Read-From: primary  {"id":"R369",...,"status":"Confirmed"}
anybody on 5081, no cookie:           404 Not Found  Hotel-Read-From: replica  There is no reservation R369.
```

At the end both servers had 256 reservations (highest R369) and 9 keys; the replica was streaming, `async`, 0 bytes behind, and not paused.
