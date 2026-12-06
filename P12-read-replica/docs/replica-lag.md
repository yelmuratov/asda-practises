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
