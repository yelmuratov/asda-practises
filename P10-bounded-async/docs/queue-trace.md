# The confirmation email, taken out of the request

Since P04 a booking sends its confirmation email itself, before it answers. The simulated sender took no time, so nobody noticed. This file measures what that costs once the sender is as slow as a real mail server (`HOTEL_EMAIL_SECONDS=1`), and what happens to the emails at each step of moving them out of the request.

## What the email was costing the guest

The app with `HOTEL_EMAIL_SECONDS=1`. One booking with curl (Maya, R7, 20–21 January 2027):

```text
201 in 1.17 s   {"id":"R116","status":"Confirmed","notificationFailed":false}
```

The same kind of booking with the instant sender (`HOTEL_EMAIL_SECONDS=0`) took 18 ms (the very first request after starting took 167 ms, which is warm-up). So about 1.15 s of that answer was the mail server.

Then `dotnet run tools/burst.cs`: 30 bookings one after another, R7 and R8, one night each in December 2026:

```text
Sending 30 bookings for 2026-12, one after another...

Accepted: 30 (of them told notificationFailed: 0)
Refused:  0
Slowest booking: 1057 ms
Total: 30.4 s

GET /stats
{"searches":0,"databaseQueries":93,"cacheHits":0,"cacheMisses":0}
```

30 bookings took 30.4 s: about a second each, and almost all of it waiting for the email. The room was the guest's as soon as the `INSERT` was saved; the email cannot change that answer, but the guest waited for it anyway. If the mail server were down instead of slow, the guest would wait for its timeout.

## With a queue in front of the sender

`QueuedNotificationSender` keeps the same `INotificationSender` promise, so `BookingService` did not change: it hands over the `Confirmation` and carries on. The queued sender only puts it on a queue; one background worker takes it off and gives it to the 1-second email sender, after the guest has their answer. The same app with `HOTEL_EMAIL_SECONDS=1`:

```text
first booking after start (Maya, R7, 26-27 Jan 2027): 201 in 0.43 s   (warm-up)
next booking (Omar, R8, 26-27 Jan 2027):               201 in 0.036 s
```

36 ms instead of 1.17 s, with the same slow mail server. The emails are still sent, one a second, but nobody waits for them.
