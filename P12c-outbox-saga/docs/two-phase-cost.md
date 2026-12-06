# What two-phase commit costs

Measured with `tools/commit-cost.cs` on 2026-12-06. The same small job, one row in the hotel database and one in the payments database, was done 200 times each way, after 20 to warm up. The two ways took turns. All databases ran in Docker on my laptop (the hotel database also streams to its replica, asynchronously, as since P12).

| Run | One after the other (median / 95th) | Two-phase commit (median / 95th) | Two-phase adds (median) |
|-----|-------------------------------------|----------------------------------|-------------------------|
| 1 | 3.6 ms / 5.5 ms | 8.5 ms / 10.8 ms | 4.9 ms (2.4 times) |
| 2 | 3.3 ms / 5.2 ms | 8.1 ms / 10.6 ms | 4.8 ms (2.5 times) |
| 3 | 3.6 ms / 6.1 ms | 8.7 ms / 11.8 ms | 5.1 ms (2.4 times) |

Why about two and a half times: one after the other writes to disk and waits for it twice, once per COMMIT. Two-phase commit does it five times: two `PREPARE TRANSACTION`s, the decision row, and two `COMMIT PREPARED`s. Each waits for its own flush, one after another.

What the number does not show:
- For the whole 8–9 ms the room's nights and the guest's account row are locked, not for a moment at the end.
- One after the other, each database holds its locks only until its own COMMIT.
- With the databases in two cities, each of the five steps would also wait for a network round trip, and the locks would be held for all of them.
- The milliseconds are the cheap part. A room locked for 9 ms can take about a hundred bookings a second; locked for 300 ms, about three.
