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
