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

## The retry answered

A duplicate key is now the signal, not an error. `PostgresIdempotencyStore.Claim` catches exactly 23505 on `idempotency_keys_pkey`, reads the row stored under the key, and the endpoint answers with it through the same `ToHttp` as a new booking. Nothing is booked twice, and no second email is queued.

**A lost reply, then a retry** (Maya, R7, 12–14 October 2027, key `k-7f3a`):

```text
first: 201 after 0.39 s  {"id":"R355","status":"Confirmed","notificationFailed":false}
retry: 201 after 0.07 s  {"id":"R355","status":"Confirmed","notificationFailed":false}
the two bodies are identical, byte for byte

  key   | reservation_id | notification_failed
--------+----------------+---------------------
 k-7f3a | R355           | f

  id  | guest_name | room |  check_in  |  status
------+------------+------+------------+-----------
 R355 | Maya       | R7   | 2027-10-12 | Confirmed
```

**A retry while the first attempt is still running** (`HOTEL_SLOW_STEP=1`; the phone gives up after 0.3 s and sends again, key `k-c405`):

```text
first (sent at 0.0 s): 201, done at 1.41 s  {"id":"R356","status":"Confirmed","notificationFailed":false}
retry (sent at 0.3 s): 201, done at 1.49 s  {"id":"R356","status":"Confirmed","notificationFailed":false}
identical bodies
1 reservation(s) for Omar R8 12-14 Oct 2027
```

The retry's INSERT of the key found it claimed by a transaction that had not finished, so PostgreSQL made it wait about 1.1 s. When the first request committed, the INSERT failed with 23505, and the retry read R356 and answered. The two requests never raced: the primary key put the second one in line behind the first.

**A retry of a booking whose email was refused** (email queue of 1, mail server taking 60 s):

```text
booking 1 (key k-n1): 201  {"id":"R357","status":"Confirmed","notificationFailed":false}
booking 2 (key k-n2): 201  {"id":"R358","status":"Confirmed","notificationFailed":false}
booking 3 (key k-n3): 201  {"id":"R359","status":"Confirmed","notificationFailed":true}
retry of booking 3, same key k-n3: 201  {"id":"R359","status":"Confirmed","notificationFailed":true}
identical bodies
stats: {"notificationsAccepted":2,"notificationsRejected":1,...}
```

The retry says `notificationFailed: true` because the first answer said so; it is stored under the key. A replay that always said `false` would tell Guest 3 an email is on its way when the queue refused it. `notificationsRejected` stayed 1, so the retry did not try to send the email again.

## The same key on a different booking

The key `k-7f3a` already stands for R355 (Maya, R7, 12–14 October 2027). The same key on a booking for R8:

```text
{"title":"IdempotencyKeyReused","status":422,"detail":"This Idempotency-Key was already used for a different booking."}  <- same key k-7f3a, R8 instead of R7: 422
{"title":"InvalidRequest","status":400,"detail":"Idempotency-Key must be 1 to 100 characters."}  <- empty key: 400
0 reservation(s) for R8 12-14 Oct 2027, 1 row for k-7f3a, still R355
```

The hash stored with the key (Maya, R7, the dates) differs from this request's hash (Maya, R8, the same dates), so this is not a retry. The server had two worse options. It could answer R355, and the guest who asked for R8 would be told she has R7. Or it could book R8 under a key that already means R7, and then nobody could say what the key means. A 422 with its own title tells the client's developer exactly what is wrong. Nothing was booked, and the key still names R355.

## A phone that retries

`tools/retry-booking.cs` plays Maya's phone in a tunnel. It makes one key when she presses Book, waits 0.5 s for each answer, and retries with the app's `Retry.WithBackoff`, always with the same key, until it has an answer or 10 s have passed. The app runs with `HOTEL_SLOW_STEP=1`, so every booking takes longer than the phone waits:

```text
Maya books R7 from 2027-11-12 for two nights, Idempotency-Key k-d53f8033; the phone waits 0.5 s for an answer.
attempt 1 sent at 0.01 s: no answer by 0.57 s
  waiting 69 ms (random, up to the ceiling)
attempt 2 sent at 0.64 s: no answer by 1.14 s
  waiting 139 ms (random, up to the ceiling)
attempt 3 sent at 1.28 s: 201 at 1.56 s {"id":"R360","status":"Confirmed","notificationFailed":false}
Answered after 3 attempt(s), 1.56 s.

  id  | guest_name | room |  check_in  | check_out  |    key
------+------------+------+------------+------------+------------
 R360 | Maya       | R7   | 2027-11-12 | 2027-11-14 | k-d53f8033
(1 row)
```

The first attempt was still booking when the phone gave up; the server finished it anyway. Attempts 2 and 3 each waited behind the key, and the third got R360. One reservation, three requests, and the phone never needed to know which attempt the server acted on. The P10 app would have answered the third attempt with 409.

The waits were 69 ms (ceiling 100) and 139 ms (ceiling 200): random, so a thousand phones that lost their answers at the same moment do not come back at the same moment.

There are now two retry layers, and I checked that they do not multiply. The client retries a whole request. The server retries one deadlocked INSERT once, inside a request (Step 3). Nothing else retries: `HttpClient` does not by default, and EF Core's execution strategy here does not retry. So one attempt is at most two INSERTs, never 3 × 3.

## Two instances

The keys are in PostgreSQL, so every copy of the app sees the same ones. The first attempt went to the app on 5080, the retry 0.3 s later to a second copy on 5081 (both `HOTEL_SLOW_STEP=1`), and a late retry to 5081 again:

```text
first to 5080 (sent at 0.0 s): 201 done at 1.36 s  {"id":"R361","status":"Confirmed","notificationFailed":false}
retry to 5081 (sent at 0.3 s): 201 done at 1.46 s  {"id":"R361","status":"Confirmed","notificationFailed":false}
late retry to 5081: 201  {"id":"R361","status":"Confirmed","notificationFailed":false}
all three bodies identical
1 reservation(s) for Nora R8 20-22 Nov 2027
```

The retry on 5081 waited behind the key that 5080's transaction held, exactly as on one instance. A load balancer may send a retry anywhere, and it does not matter.
