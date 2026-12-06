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
