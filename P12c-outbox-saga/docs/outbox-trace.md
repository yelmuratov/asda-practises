# The confirmation that was owed

What happens to a booking's confirmation email when the app dies at the wrong moment. Measured on my laptop, with everything in Docker (`docker-compose.yml`) and the app on 5080.

## Step 1: P12b's app, killed after the commit

P12b's app, unchanged, started with `HOTEL_EMAIL_SECONDS=10` so the mail server takes as long as a slow real one:

```text
Maya books R7 12-14 May 2028: {"id":"R380","status":"Confirmed","notificationFailed":false}  [201]
/stats at once:  {...,"notificationsAccepted":1,...,"notificationsCompleted":0,"notificationsFailed":0,"notificationsQueued":0}
-- killed with SIGKILL, 1 s after the answer
-- started again normally
/stats now:      {...,"notificationsAccepted":0,...,"notificationsCompleted":0,"notificationsFailed":0,"notificationsQueued":0}
the booking page: 200 OK  Hotel-Read-From: replica  {"id":"R380",...,"status":"Confirmed"}
hotel:    R380 Maya R7 2028-05-12..14 Confirmed
payments: R380 72.00; Maya 284.00
```

- Before the kill, `/stats` said accepted 1, completed 0: the email was in P10's queue, being sent.
- The app was killed with SIGKILL, which is what a crash, a killed container or a lost machine does. No code ran on the way out, so P10's drain on shutdown never ran.
- After the restart, R380 was Confirmed and Maya's 72 was taken, but `/stats` said 0 everywhere, and 11 s later still no email.
- Nothing anywhere recorded that an email was owed. The queue lived only in the dead process's memory, so nothing will ever send it.

## Step 2: the outbox, a stopped broker, and a relay that dies before marking

The confirmation is now a row in `outbox`, written in the booking's own transaction. A relay hands each unsent row to the broker (a Redis stream, `notes`, on 16380) and only then marks it sent. The email service reads the stream as consumer `hotel` in the group `email`. It records the note id in `emails`, sends, commits, and only then acknowledges.

### A. An ordinary booking

```text
Omar books R8 2-4 June 2028: 201 0.23 s  {"id":"R381","status":"Confirmed","notificationFailed":false}
app log: Email for R381 sent (note 9001).
outbox:  9001 BookingConfirmed R381 sent=t
emails:  9001 R381
```

### B. The broker stopped

```text
docker compose stop broker
Nora books R7 12-14 June 2028: 201 0.08 s  {"id":"R382",...}
app log: Email service: the broker did not answer - trying again every second.
         Relay: the broker did not answer - trying again every second.
outbox:  9002 R382 sent=f          emails: nothing for 9002
docker compose start broker
app log: Email service: working again.
         Relay: working again.
         Email for R382 sent (note 9002).
outbox:  9002 R382 sent=t          emails: 9002 R382
```

- With the broker stopped, the booking still answered 201, in 0.08 s: it never talks to the broker.
- The email was owed in a table on disk, not in memory. It went out about 2 s after the broker was back, with no restart and nobody doing anything by hand.
- Each loop said once that the broker was gone and once that it was back. It did not print a line every second.

### C. The relay dies between publish and mark

Started with `HOTEL_CRASH_BEFORE_MARK=1`:

```text
Omar books R7 22-24 June 2028: no answer (the connection closed)
app log: HOTEL_CRASH_BEFORE_MARK: note 9003 is published and still unsent - stopping now.
outbox:  9003 R383 sent=f
broker:  XLEN notes = 3 (9001, 9002, 9003)
-- started again, normally
app log: Email for R383 sent (note 9003).
         Note 9003 again: already handled, no second email.
outbox:  9003 R383 sent=t           emails: 9003 R383 (one row)
broker:  XLEN notes = 4: note 9001 once, 9002 once, 9003 twice
XPENDING notes email: 0
```

- The relay published note 9003 and the app died before marking it. The note still said unsent, so the restarted relay published it again: two entries in the broker, one note id. This is at-least-once delivery.
- The email service sent the first delivery and recognised the second by its note id in `emails`: one email. Nothing is left pending in the group.
- Something I did not expect: Omar got no answer at all, although R383 was committed. The relay picked the note up within its 200 ms and the app died before the 201 reached him. That is a crash between commit and answer, the case P11's Idempotency-Key was made for: sent again with a key, he would have got R383.
