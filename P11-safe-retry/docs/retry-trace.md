# A booking sent twice

A guest presses Book, the booking is saved, and the 201 never reaches her phone (a tunnel, a dropped Wi-Fi, a proxy that timed out). The phone cannot tell this apart from a request that never arrived, or a server that crashed before saving. The only thing it can do is send the same booking again. This file is what the app answered to that second request at each step of P11.

## What the P10 app answers to a retry

The app as P10 left it, on http://localhost:5080. The same booking sent twice with curl, the second time as a phone would after losing the first answer, with the header `Idempotency-Key: k-7f3a` (the P10 app does not know the header and ignores it):

```text
{"id":"R331","status":"Confirmed","notificationFailed":false}  <- first: 201
{"title":"Unavailable","status":409,"detail":"The room is booked for at least one night of this stay."}  <- retry: 409
```

And in psql:

```text
  id  | guest_name | room |  check_in  | check_out  |  status
------+------------+------+------------+------------+-----------
 R331 | Maya       | R7   | 2027-08-12 | 2027-08-14 | Confirmed
(1 row)
```

One reservation, so P09's rule did exactly its job. And Maya is told R7 is taken, when it is taken by her. If her first answer was lost, her phone now says she has no room while the hotel holds one in her name. The only honest advice to a client today would be "never retry", and then a lost answer loses the booking.

The ids are in the 300s because my database still holds every booking from the P07–P10 experiments, and the sequence has moved past them.

## The key, claimed in the booking's transaction

Each request now runs in one transaction. A request with an `Idempotency-Key` first inserts the key into `idempotency_keys` with the request's hash, then books exactly as before, then writes the reservation id next to the key, and commits. The key and the booking become real together or not at all. Nothing answers a repeated key yet, so the same booking twice with `Idempotency-Key: k-8b21`:

```text
{"id":"R338","status":"Confirmed","notificationFailed":false}  <- first: 201
  <- retry: 500
23505: duplicate key value violates unique constraint "idempotency_keys_pkey"
```

```text
  key   |           request_hash           | reservation_id | notification_failed
--------+----------------------------------+----------------+---------------------
 k-8b21 | c874ed3e164813396001d4dc00f8b376 | R338           | f

  id  | guest_name | room |  check_in  | check_out  |  status
------+------------+------+------------+------------+-----------
 R338 | Maya       | R7   | 2027-08-16 | 2027-08-18 | Confirmed
```

The hash is `md5('Maya|maya@example.com|R7|2027-08-16|2027-08-18')`; psql gives the same value. The retry no longer gets a 409 for Maya's own room: it collides on the key before it reaches the booking. That 500 is the signal Step 4 answers.

## A deadlock P09 left behind

Before adding the transaction I sent pairs of bookings for the same room and nights at exactly the same moment (both `curl` started together, `HOTEL_SLOW_STEP=1` so both INSERTs come 1 s later, together). On the P10 code, three pairs:

```text
R8 2027-08-20 Maya: 201    Omar: 409
R8 2027-08-23 Maya: 201    Omar: 409
R8 2027-08-26 Maya: 201    Omar: 500
```

The 500 was `40P01: deadlock detected ... while checking exclusion constraint on tuple (2,57) in relation "reservations"`. PostgreSQL's own log shows both INSERTs waiting for each other:

```text
ERROR:  deadlock detected
DETAIL:  Process 70 waits for ShareLock on transaction 1043; blocked by process 69.
         Process 69 waits for ShareLock on transaction 1044; blocked by process 70.
         Process 70: INSERT INTO reservations (id, check_in, check_out, ...)
         Process 69: INSERT INTO reservations (id, check_in, check_out, ...)
```

Each INSERT put its row into the constraint's index, then found the other's uncommitted row and waited for it. PostgreSQL broke the circle after about a second by failing one of them. The rule held (one Confirmed row), but Omar was told "server error" instead of "the room is taken". P09's race tool sends Omar 0.5 s after Maya, so it never hit this.

`PostgresReservationStore.Save` now tries a deadlocked INSERT once more. By then the other INSERT has gone ahead, so the second try waits for it to commit and gets the ordinary 23P01. Inside the request's transaction EF Core sets a savepoint before each `SaveChanges`, so the failed INSERT undoes only itself. With the transaction and the retry, eight pairs:

```text
      8 201
      8 409
6 deadlocks detected by PostgreSQL in this run
500s in the app log: 0
8 Confirmed R8 rows in September 2027
```

Six of the eight pairs deadlocked, and every one ended as a clean 201 and 409.
