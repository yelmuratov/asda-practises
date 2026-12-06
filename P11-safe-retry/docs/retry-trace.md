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
