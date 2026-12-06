# P03 design notes

## Why design before code

Low-level design decides which classes the app has, what each class keeps and does, and which class calls which, before any code is typed. For example, the "share a night" rule gets one home, `DateRange.Overlaps()`, so the website and the reception desk call the same method instead of each keeping its own copy of the check. A diagram is cheap to change; code written twice is not.

## Where the methods live

- `Cancel()` lives in `Reservation`, because cancelling changes only that reservation's own status (Confirmed → Cancelled). Nothing is deleted, so the reservation stays in the store as history.
- `HasOverlap(room, stay)` lives in `ReservationStore`, because only the store can see all the reservations. It asks each one `Blocks(room, stay)`, and each reservation answers with its own status, room and dates.

## Activity traces

R7 already has Maya's Confirmed booking for 12–14 November.

- Omar, R7, 13–15 November. Diamond 1 "Check-out after check-in?": Yes (15 is after 13). Diamond 2 "A Confirmed booking shares a night?": Yes, the night of the 13th. The request ends at "Unavailable · save nothing".
- Nora, R7, 14–16 November. Diamond 1: Yes (16 is after 14). Diamond 2: No (Maya's last night is the 13th; the 14th is her check-out day). Then "Save the reservation as Confirmed", "Send the confirmation email", and the request ends at "Accepted + reservation id".
- Omar, R8, 15–15 November. Diamond 1: No (check-out is the same day as check-in, so the stay has zero nights). The request ends at "InvalidDates · save nothing"; diamond 2 is never asked.

## Prediction

Before running, my question was whether Nora should be accepted at all, because Maya may still be in R7 on the morning of the 14th. R3 counts nights, not days: Maya's nights are the 12th and the 13th, and check-out time on the 14th comes before check-in time, so Nora shares no night with her. Expected line: `Nora books R7 14-16 Nov: Accepted R102` (R102, because Omar's refused request saved nothing).

Result (`dotnet run --project HotelBooking`, 2026-11-26 12:06): `Nora books R7 14-16 Nov: Accepted R102`, and all nine lines matched the expected output.

## The race

My prediction: R7 ends with 1 Confirmed reservation (Maya Accepted, Omar Unavailable).

Result (`dotnet run --project HotelBooking -- --race`, 2026-11-26 12:06):

```text
Maya: Accepted R101
Omar: Accepted R102
Confirmed reservations for R7 on 12-14 Nov: 2
Double booking! Both requests checked before either one saved.
```

My prediction was wrong. Both requests called `store.HasOverlap(room, stay)` before either one called `store.Save(reservation)`, so both checks saw an empty store, and each request then saved its own reservation: R7 has two Confirmed guests for the same nights and R3 is broken. The problem sits in `Reserve()` between those two calls: the answer of the check is already out of date when the save happens (check, then act: a race condition).

I expected Omar's check to see Maya's booking, but at 0.1 s Maya's request was still in the 0.5 s slow step and had saved nothing. It is the same problem as the last ticket in P01 (19 read twice, 21 saved). Testing one request at a time could not find it, because each request on its own is correct.

Not fixed in P03: a lock in the code would only work while the app runs as one program on one computer. P09 fixes it in the database. Limitation: one run on one laptop; the 0.5 s pause makes the gap large on purpose, so without it the double booking would be rarer, but still possible.

## Check and hand-over (Step 9)

Checked on 2026-11-26 against the P03 checklist:

- [x] `requirements.md`: R1–R5 each have a Check line and a Proof line (R5 only indirect); R3 has five examples.
- [x] `design-notes.md`: Why design before code, Where the methods live, Activity traces, Prediction, The race.
- [x] `diagrams.drawio` · Use cases: 2 actors outside the box, 4 goals inside, 8 lines.
- [x] `diagrams.drawio` · Classes: 8 boxes and 7 links.
- [x] `diagrams.drawio` · Sequence - book and Sequence - cancel: 4 lifelines and 6 numbered messages each.
- [x] `diagrams.drawio` · Activity - book: start, two diamonds with Yes/No, the actions and the end.
- [x] Program: runs, prints the nine demo lines, and `--race` shows the double booking.

I work alone, so there was no laptop swap with another pair and no partner to copy the folder to; the folder is pushed to GitHub instead. P04 starts from this folder.

# P04 design notes

P04 starts from a copy of the finished P03 folder (`P03-hotel-uml` stays as it was handed in).

## Refactoring

A refactoring changes how the code is organised (names, files, which class depends on which) but not what the app does for the guest. A change in behaviour is a bug fix or a new feature, and it goes in a separate step.

Must stay the same:
- the 6 tests from Step 2 pass after every move;
- the demo prints the same nine lines as in P03;
- the race demo still double-books (refactoring does not fix bugs).

## What our code breaks

- `BookingService` asks for exactly `ReservationStore` (D: dependency inversion). In P07 we would have to edit `BookingService` just to use a database.
- `BookingService` asks for exactly `EmailSender` (D and O: open/closed). Adding SMS confirmations would mean editing its constructor and `Reserve()`, and a test cannot make the email fail, so nothing can prove that a failed email keeps the booking.
- All nine types live in one `Program.cs` (S: single responsibility). One file changes for every reason, so every change touches the same file.
- Noted, not fixed: the demo pause (`Thread.Sleep(slowStepMs)`) inside `Reserve()` stays on purpose, so the race can still be shown until P09.

## Characterization tests (Step 2)

Before moving anything, I made every type `public` (the test project is a separate program and can only see public types) and wrote 6 xUnit tests in `HotelBooking.Tests`: free room, clash, adjacent stay, invalid dates, cancel, one confirmation per accepted booking. On the unchanged P03 code: 6 passed. They record what the app does today; the race is not tested because it depends on timing.

## Refactoring moves (Step 5)

| Move | What changed | Tests after the move |
| --- | --- | --- |
| 1 | New `INotificationSender`; `EmailSender` renamed `EmailNotificationSender` and implements it | 6 passed |
| 2 | New `IReservationStore`; `ReservationStore` renamed `InMemoryReservationStore` and implements it | 6 passed |
| 3 | `BookingService` in its own file; its constructor asks for `IReservationStore` and `INotificationSender`; `BookingResult` in its own file | 6 passed |
| 4–5 | `DateRange`, `Guest`, `Room`, `ReservationStatus`, `Reservation` one file each; `Program.cs` keeps only the entry point, the one place that picks the real store and sender | 6 passed (one run after both moves) |

No test body changed during the refactoring; only the `NewService()` helper and the `using` line did.

## Proof

Run on 2026-11-26 at 12:11, after the last move:
- Tests: `dotnet test HotelBooking.Tests` → 6 passed, 0 failed.
- Demo: same. `diff` between the P03 and P04 demo output is empty (all nine lines identical).
- Race: still double-booked, same output as P03 (`Confirmed reservations for R7 on 12-14 Nov: 2`).

## The benefit (Step 7)

- Fake sender: the tests now plug in `FakeNotificationSender`, which records the ids it would confirm. Test 6 checks the exact ids, R101 and R102: 6 passed.
- R6, test first. `A_failed_confirmation_keeps_the_booking` failed (red) with `System.InvalidOperationException : The mail server is down.`: the error escaped `Reserve()` after R101 had already been saved, so the guest would see a failure for a booking that exists. I changed `Reserve()` to catch the error after the save and answer Accepted with `NotificationFailed = true`: 7 passed. R6 changes behaviour, so it came after the refactoring proof, not during it.
- SMS: `SmsNotificationSender` and one test: 8 passed. The SHA-256 of `BookingService.cs` was the same before and after the SMS step (`c2d94134…`), so `BookingService` was not edited (O: open for extension, closed for modification).
- After Step 7 the demo is still identical to P03 and the race still double-books.

Trade-off in R6: `catch (Exception)` catches every error from the sender, including a programming mistake in it. I accept that, because the failure is not hidden: `NotificationFailed` tells the caller, so the hotel can resend. Limitation: there is no resend yet, and both senders are simulated.

## Check and hand-over (Step 8)

Checked on 2026-11-26 against the P04 checklist:

- [x] Tests: 8 pass (the 6 from Step 2, plus R6 and SMS).
- [x] App code: `BookingService`'s constructor takes `IReservationStore` and `INotificationSender`; one type per file.
- [x] Demo and race: the same nine demo lines as P03; the race still double-books.
- [x] `requirements.md`: R6 added, with a Proof line.
- [x] `design-notes.md`: Refactoring, What our code breaks, Proof (plus the moves and Step 7).
- [x] `diagrams.drawio` · Classes - after: 2 interfaces, 5 classes, 2 "uses" arrows, 4 "implements" lines.

I work alone, so there is no partner laptop to copy the folder to; it is pushed to GitHub instead. P05 starts from this folder.

# P06 design notes

P06 is again a refactoring: the P04 app moves into four modules, one for each P05 context, and must do exactly what it did before. "Before" and "After" are the proof.

## Before

Run on 2026-11-26 at 14:31, on the unchanged copy of the P05 folder:
- Tests: `dotnet test HotelBooking.Tests` → 8 passed, 0 failed.
- Demo: the same nine lines as P04 (`diff` with the P04 output is empty), ending with `Confirmation emails sent: 2`.
- Race: `Confirmed reservations for R7 on 12-14 Nov: 2` and "Double booking!" (P09 fixes it).

## Modules

Each P05 context is now a module: a folder and a namespace, `HotelBooking.<Module>`, with its internal code in `HotelBooking.<Module>.Internal`. The public contract is what the module promises the others; the internal code is how it keeps that promise, and it can change without anyone else noticing.

| Module | Public contract (other modules may use it) | Internal code (only the module itself, `Program.cs` and the tests) |
| --- | --- | --- |
| Rooms | `Room`, `IRoomCatalog` (which rooms the hotel sells) | `InMemoryRoomCatalog` |
| Reservations | `BookingService`, `BookingResult`, `Reservation`, `DateRange`, `Guest`, `ReservationStatus`, `IReservationStore` | `InMemoryReservationStore` |
| Payments | `PaymentStatus`, `IPaymentService` (take a deposit) | `SimulatedPaymentService` |
| Notifications | `Confirmation`, `INotificationSender` (tell the guest) | `EmailNotificationSender`, `SmsNotificationSender` |

The `Internal` namespace is only a sign: C# itself would still let Reservations use `EmailNotificationSender`. The architecture tests are what keep the border.

## Moves (Steps 3–5)

Order: Rooms and Notifications first, because they need no other module; Reservations last, because it uses both. After every move the code compiled and every arrow between modules pointed one way.

| Move | What changed | Tests after the move |
| --- | --- | --- |
| 3.1 Rooms | `Room` into `HotelBooking.Rooms`; new `IRoomCatalog` and `Rooms.Internal.InMemoryRoomCatalog`; a `using HotelBooking.Rooms;` line in each file that uses `Room` | 8 passed |
| 3.2 Notifications | New `Confirmation` record and `INotificationSender.SendConfirmation(Confirmation)`; the email and SMS senders into `Notifications.Internal`; `Reserve()` builds a `Confirmation`; the fake sender records `confirmation.ReservationId` | 8 passed |
| 4.1 Reservations | `BookingService`, `BookingResult`, `Reservation`, `DateRange`, `Guest`, `ReservationStatus`, `IReservationStore` into `HotelBooking.Reservations`; `InMemoryReservationStore` into `Reservations.Internal` | 8 passed |
| 4.2 Payments | New `PaymentStatus`, `IPaymentService` and `Payments.Internal.SimulatedPaymentService`; nothing calls it yet (the booking saga does in P17) | 8 passed |
| 5 Wiring | `Program.cs` creates `InMemoryRoomCatalog([r7, r8])` and passes `catalog.All()` into `BookingService` | 8 passed, demo unchanged |

No test method changed: `BookingService` keeps its P04 constructor, so only the `using` lines and the fake sender changed in the test file.

Why Notifications got its own `Confirmation`: in P04, `SendConfirmation(Reservation)` made Notifications need the `Reservation` class, while Reservations needed the sender, so the two depended on each other (a circle). `Confirmation` is exactly the five fields of ReservationConfirmed from `contexts.md` ("Between contexts"). Now only Reservations depends on Notifications.

My decision on Payments: `TakeDeposit(reservationId, stayPrice)` receives the stay's price, not the deposit, and Payments works out the 30% itself. This keeps my P05 decision on card 6 (the 30% rule belongs to Payments, and the price travels in the request). Trade-off: every class that implements `IPaymentService` must apply the 30% rule; if a second one appears, the rule moves into one shared class inside Payments.

Search check (Step 5): only `Program.cs` and `BookingServiceTests.cs` name another module's `Internal` code. Every `Internal` class names only its own module.

## Architecture rules

Three rules from the P05 context map, checked in `HotelBooking.Tests/ArchitectureTests.cs` with NetArchTest.Rules 1.3.2, which reads the compiled app, including the code inside methods:

1. Reservations uses only the public contracts of other modules. `BookingService` may use `INotificationSender`, never `EmailNotificationSender`, so Notifications can change how it sends without an edit in Reservations.
2. Rooms does not depend on any other module. It is the base and knows nothing about reservations, money or messages.
3. Payments and Notifications do not depend on Reservations. Every arrow points out of Reservations, so there is no dependency circle.

Result: `dotnet test HotelBooking.Tests` → 11 passed (the 8 behaviour tests and the 3 architecture checks). A behaviour test checks what the app does; an architecture test checks how the code is connected. Both run with the same command.

## Broken on purpose

Prediction: only rule 1 fails, its message names `BookingService`, and the 8 booking tests stay green.

Result: with `using HotelBooking.Notifications.Internal;` and `private readonly EmailNotificationSender _shortcut = new();` added to `BookingService.cs`, the app still built, and only `Reservations_uses_only_the_public_contracts_of_other_modules` failed, with the message `HotelBooking.Reservations.BookingService` (1 failed, 10 passed). The prediction was right. The message names the class that broke the rule; the test's name and its list of forbidden namespaces (`HotelBooking.Notifications.Internal`) say what it reached into. After removing the two lines: 11 passed.

Rules 2 and 3 can fail too: a temporary class in Rooms and one in Notifications, each naming `Reservation`, made exactly those two checks fail (naming `HotelBooking.Rooms.TempRoomsBreak` and `HotelBooking.Notifications.TempNotificationsBreak`). After deleting both: 11 passed. A check that has never failed might be checking nothing, for example because of a misspelt namespace.

## After

Run on 2026-11-26 at 14:36, after the last move:
- Tests: 11 passed, 0 failed (the 8 from Before, plus the 3 architecture checks).
- Demo: the same nine lines as Before (`diff` is empty).
- Race: the same output as Before, 2 Confirmed reservations and "Double booking!".

They match Before. The modules changed where the code lives and what it may use, not what the app does.

## Check and hand-over (Step 8)

Checked on 2026-11-26 against the P06 checklist:

- [x] Code: every class lives in one of the four modules; `Program.cs` is the only app file that names Internal code (the tests may too).
- [x] Checks: 11 green, the 8 tests from P04 and the 3 architecture checks.
- [x] Demo and race: the same nine demo lines; the race still double-books (P09 fixes it).
- [x] `design-notes.md`: Before, Modules, Architecture rules, Broken on purpose, After.
- [x] `adr-001-modular-monolith.md`: ADR-001 is there.
- [x] `diagrams.drawio` · Modules: 5 boxes (Reservations green, the internal sender purple), 4 dashed arrows and the red Forbidden arrow.

`contexts.md` now gives the P06 names in code (Confirmation, IRoomCatalog, IPaymentService). P07 starts from this folder: the PostgreSQL store will be one new class in `Reservations.Internal` and one changed line in `Program.cs`.

# P07 design notes

P07 puts the P06 app behind an HTTP API on http://localhost:5080 and moves its reservations into PostgreSQL. `BookingService`'s rule does not change: the new code sits at the edges (an `Api` folder, two PostgreSQL stores in the modules' internal code, and the wiring).

## Before

Run on 2026-11-27 at 14:58, on the unchanged copy of the P06 folder: 11 passed (8 behaviour tests, 3 architecture checks); the demo prints the same nine lines as P06; the race still gives 2 Confirmed reservations for R7 ("Double booking!").

## Capacity (Step 1)

`docs/capacity.md`: at the peak, 3.33 searches a second (200 a minute), which is exactly the load of S1, and 133 database queries a second, because a search asks one question per room. Bookings are only about 0.002 a second. The search, not the booking, is what P08 has to make cheaper.

## Database (Step 2)

`docker-compose.yml` runs PostgreSQL 18 and `db/init.sql` creates one table per module (`rooms` for Rooms, `reservations` for Reservations) with no foreign key between them. Checked with psql: R7 Standard and R8 Deluxe; a second R101 is refused (`duplicate key value violates unique constraint "reservations_pkey"`), and so is a 15–15 November stay (`violates check constraint "reservations_check"`).

My decisions for this laptop:
- Port 15432 instead of 5432: another project's PostgreSQL already uses 5432 here. `docker-compose.yml` publishes 15432 and the wiring uses 15432 unless `HOTEL_DB_PORT` says otherwise, so the two files agree without setting anything.
- Published on 127.0.0.1 only, because the password `hotel` is only good enough for a database no other machine can reach.
- `postgres:18-alpine` instead of `postgres:18`: the same PostgreSQL 18, and the image was already on this laptop, so nothing had to be downloaded.
- `name: hotel-booking` in `docker-compose.yml`, so the P08 folder uses the same Docker volume and starts from this data.

## API decisions (Step 3)

`docs/openapi.yaml` is written before the code: three operations (search, book, cancel), the answers they give and five error titles. Checked locally: the YAML parses, all 9 `$ref`s resolve, and it has the 3 operations and the 5 titles.

- Order of the free rooms: by room number compared as text, so R10 comes before R7; `after` is compared the same way. It is written in the contract, so every client pages the same way.
- What clients compare: the `title` of an error (Unavailable, InvalidDates, UnknownRoom, InvalidRequest, NotFound). `detail` is a sentence for people, so it may be reworded without breaking a client.
- Room types are not a fixed list in the API: they are data from the `rooms` table, so a new type such as Suite needs no new API version.

## From console to web app (Steps 4–5)

`HotelBooking.csproj` now uses the Web SDK and Npgsql.EntityFrameworkCore.PostgreSQL 10.0.3, and the build copies `docs/openapi.yaml` next to the program. Without an argument the program starts the API on http://localhost:5080; `--demo` and `--race` still run the P06 console programs on the lists, with the same output.

`Api/HotelApi.cs` lives outside the four modules and uses only their public contracts, so the three border checks needed no change. Each endpoint reads the request, checks only what `BookingService` cannot know (the shape of the request, whether the room exists), calls `BookingService` once, and turns the answer into HTTP: Accepted → 201, Unavailable → 409, InvalidDates → 400, and a failed cancel → 404. The overlap and date-order rules stay in `BookingService`, so the console demo, the API and the tests all use the same rule.

Checked with curl on the list store: search 200 with R7 and R8; Maya twice → 201 R101, then 409 Unavailable; cancel twice → 204, then 404 NotFound; `limit=1` → only R7 and `"next":"R7"`, and `after=R7` → R8 with `"next":null`; R99 → 400 UnknownRoom; a body without guestEmail → 400 InvalidRequest; `limit=0` → 400 InvalidRequest.

## API tests (Step 6)

`HotelBooking.Tests/ApiTests.cs` runs the web app inside the test on ASP.NET Core's test server (Microsoft.AspNetCore.Mvc.Testing 10.0.14), with the list store: no server, no network, no database.

| Test | Request | Expected answer |
| --- | --- | --- |
| `Search_answers_200_with_the_free_rooms` | GET /rooms/availability for 12–14 Nov | 200 and the exact body with R7 and R8, `"next":null` |
| `Booking_answers_201_then_409_for_a_shared_night` | POST Maya R7 12–14, then POST Omar R7 13–15 | 201 `{"id":"R101",…}`, then 409 Unavailable |
| `Wrong_dates_answer_400_with_problem_details` | POST with checkOut equal to checkIn | 400 InvalidDates as `application/problem+json` |
| `Cancel_answers_204_then_404` | POST Maya, then DELETE /reservations/R101 twice | 204, then 404 NotFound |

Result: 15 passed (8 behaviour, 3 architecture, 4 API). Changing the expected 409 to 201 in the second test made exactly that test fail (`Expected: Created, Actual: Conflict`); after changing it back, 15 passed.

## PostgreSQL stores (Step 7)

`PostgresRoomCatalog` (Rooms) and `PostgresReservationStore` (Reservations) live in the modules' `Internal` code, each with a row class and its own `DbContext`, one per table. `Reservation` stays free of database code: the store copies between the row and the domain object. `BookingService` did not change.

The store is a unit of work: the wiring creates a fresh store for every request, `Save` inserts at once (so the primary key refuses a second R101 right there), `Find` remembers the reservations it hands out, and at the end of the request `SaveChanges` writes the changed statuses. So a cancel is one SELECT, the status change in memory, and one UPDATE at the end; a search writes nothing.

Checked in the app's log after the restart: the rooms table is read once at start-up, and one search runs one `SELECT EXISTS (…)` per room, 2 queries for R7 and R8. With 40 rooms that is the 40 queries per search of `capacity.md`.

## The proof (Step 8)

The wiring now creates both PostgreSQL stores and the unit of work. `docs/api-check.md`, from an empty database: all seven requests gave exactly the expected answer, Maya's R102 was still Confirmed after the app restarted, and psql shows R101 Cancelled and R102 Confirmed.

Mistake found on the way: my first run of the seven requests answered R102 to Maya's first booking, and psql showed no rows. An app I had started for the Step 5 curl checks was still running on port 5080 with the list store, so the new PostgreSQL app could not bind the port ("address already in use") and every request went to the old one. After stopping it, the repeated run from an empty database gave the answers above. Lesson: check which process owns the port before trusting a result.

## After

Run on 2026-11-27 at 15:03:
- Checks: 15 passed, 0 failed (8 behaviour, 3 architecture, 4 API).
- The seven requests: all exactly as in the contract, against PostgreSQL (`docs/api-check.md`).
- Restart check: Maya's R102 survived the restart; only R8 is free for 12–14 November.
- `--demo` prints the same nine lines as Before, and `--race` still double-books (P09 fixes it in PostgreSQL).

## Check and hand-over

Checked on 2026-11-27 against the P07 checklist:

- [x] `docs/capacity.md`: five assumptions, five results, two things to measure in P08.
- [x] `docker-compose.yml`, `db/init.sql`: `docker compose up -d` starts PostgreSQL with R7 and R8.
- [x] `docs/openapi.yaml`: three operations, five error titles; checked locally (parses, every `$ref` resolves).
- [x] The Api file: three endpoints outside the four modules; `GET /openapi.yaml` serves the contract.
- [x] Checks: 15 green (8 behaviour, 3 architecture, 4 API).
- [x] The PostgreSQL stores: in Rooms' and Reservations' internal code; only the wiring (and no test) names them.
- [x] `docs/api-check.md`: seven ✓, and the booking survived the restart.
- [x] `design-notes.md`: API decisions, API tests, After.

Not in this folder: `docs/l04-notes.md` (L04 lecture answers). Instead, I compared the peak in `capacity.md` with S1: both say 200 searches a minute (3.33 a second).

PostgreSQL is stopped with `docker compose down` (without `-v`), so P08 starts from this data in the `hotel-booking` volume. I work alone, so the folder is pushed to GitHub instead of copied to a partner's laptop.

# P08 design notes

P08 measures the free-room search, caches it in Redis, measures again, and looks for the place where a cache can be wrong. `BookingService` does not change, and booking never reads the cache: the new code sits in the `Api` folder (the counters and the cache) and in the wiring (Redis and the counting store).

## Before

Run on 2026-11-27 at 15:07, on the unchanged copy of the P07 folder, with PostgreSQL started from the P07 data (R101 Cancelled, R102 Confirmed): 15 passed (8 behaviour, 3 architecture, 4 API).

## Measuring (Step 1)

`GET /stats` gives four counters (searches, database queries, cache hits, cache misses), kept with `Interlocked` because requests run on several threads at once. `CountingReservationStore` wraps the real store in the unit of work and counts every call, so `BookingService` does not notice (the decorator idea from P04). `tools/measure.cs` sends 1,000 searches over one connection and prints the average, p95, total and the `/stats` difference. `docs/openapi.yaml` is now version 1.1.0 with `GET /stats`: a new operation breaks no client.

Without a cache: 1,000 searches cost 2,000 database queries, one per room per search, exactly what `capacity.md` predicted.

Note on the tool: a single-file program (`dotnet run tools/measure.cs`) is set up for native AOT by default, so its first run restored the ILCompiler packages (about 43 MB), and restore warned about a known vulnerability in that package version. The tool never needs a native build, so `#:property PublishAot=false` at its top turns that off; since then it builds without the packages and without the warning.

## Redis and cache-aside (Steps 2–4)

Redis 8 runs as the service `cache` in `docker-compose.yml`, with no volume on purpose: it only holds copies, and losing them costs one search to PostgreSQL. As with PostgreSQL, port 6379 is taken on this laptop, so it is published on 127.0.0.1:16379 and the wiring uses 16379 unless `HOTEL_REDIS_PORT` says otherwise; the image is `redis:8-alpine`, which was already on this laptop.

`Api/AvailabilityCache.cs`: key `availability:v{version}:{checkIn}:{checkOut}`, value the free room numbers in text order (`"R7,R8"`), TTL 30 s. Redis's three commands sit behind `IKeyValueStore`, so the tests give the cache a dictionary and need no Redis. The search endpoint looks in Redis first; on a miss it runs `FindFreeRooms` through the unit of work and keeps a copy. Paging is done on the copy, so one copy serves every page. Checked: two searches by hand → one key in Redis with TTL 30, and `/stats` 2 searches, 1 hit, 1 miss, 2 queries.

## Cache rule

Booking and cancelling never read the cache: `BookingService` always asks PostgreSQL, the source of truth. The cache may only make a search a little behind, never a booking wrong.

## Invalidation (Step 6)

`POST /reservations` (201) and `DELETE /reservations/{id}` (204) run `INCR availability:version` after the unit of work, when the change is already saved in PostgreSQL; a 409, 400 or 404 changes nothing and leaves the version alone. Raising the version instead of deleting keys makes every old copy unreachable at once; Redis drops them when their 30 seconds are over.

Two new API tests, with the cache in a dictionary: `The_second_search_is_answered_by_the_cache` (2 searches, 2 queries, 1 hit, 1 miss) and `A_booking_and_a_cancel_make_the_next_search_fresh` (R7 and R8, book → R8 only, cancel → R7 and R8). 17 passed. With the invalidate line removed from POST, exactly the second test failed at its second search (it got R7 back: the stale copy); with the line back, 17 passed. On the real stack the Step 5 requests now give R8 only as the third answer.

## Hot key and Redis down (Step 7)

The New Year measurement used one key for all 999 hits: a hot key. Each New Year booking raises the version and throws that copy away, so in a busy sale the hit rate falls. Searches now cost Redis, not PostgreSQL; the next bottleneck is the booking itself, 3 exact questions per booking, and the race from P03 (P09).

I also stopped Redis while the app ran: searches answered 500 after 5 s; a booking was saved in PostgreSQL but answered 500, because the version could not be raised; after `docker compose start cache` the app reconnected without a restart. ADR-002 lists this as a cost.

## After

Run on 2026-11-27 at 15:12:
- Checks: 17 passed, 0 failed (8 behaviour, 3 architecture, 6 API).
- Measurements: no cache 2,000 database queries for 1,000 searches (p95 7.4 ms); with the cache 2 (999 hits, p95 1.2 ms); the final run again 2 queries and 999 hits.
- Stale result and its fix: before invalidation the search still listed R7 right after Maya booked it (Omar still got 409); after invalidation the same search answered R8 only.
- `--demo` prints the same nine lines as Before, and `--race` still double-books (P09).

## Check and hand-over

Checked on 2026-11-27 against the P08 checklist:

- [x] `docs/openapi.yaml`: version 1.1.0 with `GET /stats` and the Stats schema.
- [x] `docker-compose.yml`: `db` and `cache` start with `docker compose up -d`; `redis-cli ping` answers PONG.
- [x] The Api folder: `Stats`, `CountingReservationStore`, `AvailabilityCache`; the search reads Redis first; POST and DELETE raise the version.
- [x] The measurement tool prints the average, p95, total and the `GET /stats` difference.
- [x] Checks: 17 green (8 behaviour, 3 architecture, 6 API).
- [x] `docs/cache-experiment.md`: two rows of measurements, the stale result, after invalidation, the hot key (and Redis down).
- [x] `docs/adr-002-cache-availability.md`: context, decision, alternatives, consequences, revisit when.
- [x] `design-notes.md`: Cache rule, After.

PostgreSQL and Redis are stopped with `docker compose down` (without `-v`), so P09 starts from this data. I work alone, so the folder is pushed to GitHub instead of copied to a partner's laptop.

# P09 design notes

P09 makes the double booking happen on purpose through the real app, writes down how it happens, tries four repairs, and keeps the one nothing can forget: an exclusion constraint in PostgreSQL. The API contract does not change: a refused booking is still `409 Unavailable`.

## Before

Run on 2026-12-02 at 18:38, on the unchanged copy of the P08 folder, with PostgreSQL started from the P08 data (R101 Maya R7 12–14 Nov Confirmed, R102, R103): 17 passed (8 behaviour, 3 architecture, 6 API). `--demo` printed its nine lines; `--race` printed "Double booking!".

## Reproducing it (Step 1)

- Ids: `R{101 + count}` was a second race (two requests that count before either saves both get R101), so the store now hands out the id: `NextReservationId()` on `IReservationStore`. PostgreSQL answers from the sequence `reservation_ids` (in `db/init.sql`, and created by hand in the running database, started above R103); the list store counts with `Interlocked`, so it never gives a number twice either. `CountingReservationStore` counts the new call as one database query.
- `HOTEL_SLOW_STEP=1` makes every booking wait 1 s between check and save; `HOTEL_PORT` starts a copy on another port. Both are read in `Program.cs` only, and default to off and 5080.
- `tools/race-http.cs` sends Maya, then Omar 0.5 s later, for R7 12–14 Nov, after one warm-up `GET /stats`. JSON is written as text and `PublishAot=false` is set, as in `measure.cs`, so it needs nothing new.

I cancelled R101 with `DELETE /reservations/R101` to free the nights, then ran the tool: Maya R104 201, Omar R105 201, and psql showed two Confirmed rows for R7. Checks still 17 green: nothing was repaired yet.

## The trace (Step 2)

The second run (R106, R107) had EF Core's SQL log switched on, so the table in `interleaving.md` is the real order of the statements: Maya checks, Omar checks, Maya gets an id and inserts, Omar gets an id and inserts. Omar's insert came half a second after Maya's row was saved; he simply never looked again. In my app the check and the insert are not even in one transaction, so a stricter isolation level alone would not help.

## A lock inside the app (Step 3)

My list store had no lock, so I added it: `Save` now checks for an overlap and appends under one `Lock`, and the other methods read the list under the same lock (requests run on several threads). `Save` throws the new `OverlapRejectedException`, and `BookingService` turns it into `Unavailable`. `--race` now prints "Only one guest has R7."; 17 green.

## A second instance (Step 4)

Two copies of the app (5080 and 5081, both slow, one database) and the tool with Omar sent to 5081: R108 and R109, double-booked again. No code changed. The real app uses the PostgreSQL store, which the Step 3 lock never touches; and even if it did, a second process has its own lock. A rule several processes must obey has to live in what they share: the database.

## Guard row with FOR UPDATE (Step 5)

`room_booking_guard` (one row per room, owned by Reservations, so Reservations still never writes the Rooms table), created in psql, then two psql sessions on R7 for 20–22 Nov, so that Step 4's double booking stayed for Step 7. Maya locked the R7 row and held it through a 1 s pause; Omar's `FOR UPDATE` waited 733 ms, then he saw Maya's R110 and refused. The timeline is in `interleaving.md`.

## Guard row with a version (Step 6)

The same row without a lock: read the version, check, then `UPDATE … WHERE version = 0`. I cancelled R110 and set the version back to 0 first. Nobody waited: Omar claimed version 0 and inserted R111; Maya's update matched 0 rows, so she rolled back, checked again and refused. Both guard-row repairs work, and both protect only code that remembers to use them.

## The constraint (Step 7)

- `ALTER TABLE` failed twice: first "no default operator class for access method gist" (fixed by `btree_gist`), then "could not create exclusion constraint" because of R108 and R109. A self-join found that one pair; I cancelled R109 through the API and the constraint went on. Then I dropped the guard table.
- `db/init.sql`: `btree_gist` and the named constraint inside `CREATE TABLE`. Checked on a throwaway container from the same image: the extension, the constraint and the sequence are there, ids start at R101, and an overlapping insert is refused while Nora (arriving on Maya's check-out day) is accepted.
- `PostgresReservationStore.Save` turns 23P01 on `reservations_no_overlap`, and nothing else, into `OverlapRejectedException`, and detaches the refused row so the end of the request does not send it again.
- Two tests: `Two_bookings_at_the_same_moment_give_the_room_one_reservation` (API, 300 ms slow step) and `The_store_refuses_an_overlapping_save_even_without_the_check` (behaviour). 19 green. With the check in the list store's `Save` removed, exactly these two failed (the API test got `[Created, Created]`); put back, 19 green.
- A direct `INSERT` in psql was refused. The race tool: one instance R112 201 and Omar 409; two instances R114 201 and Omar 409. R7 has one Confirmed row for 12–14 Nov.

## ADR-003 (Step 8)

`adr-003-booking-concurrency.md`: the constraint, with the check kept in front, and the three rejected repairs with their measured costs, plus Serializable. I also updated S2 in `quality-scenarios.md` (met for one pair; 100 pairs with the load tests) and R3 in `requirements.md`.

## After

Run on 2026-12-02 at 18:46:
- Checks: 19 passed, 0 failed (9 behaviour, 3 architecture, 7 API).
- `--demo` prints the same nine lines as Before; `--race` prints "Only one guest has R7."
- The race tool: one 201 and one 409, on one instance and on two; before P09 two 201s.
- A direct overlapping `INSERT` in psql: refused by `reservations_no_overlap`.

## Check and hand-over

Checked on 2026-12-02 against the P09 checklist:

- [x] Checks: 19 green.
- [x] `--race`: "Only one guest has R7." (was "Double booking!").
- [x] The race tool, one instance and two instances: one 201 Created and one 409 Conflict.
- [x] psql: exactly one Confirmed reservation for R7 on 12–14 Nov.
- [x] A direct `INSERT` in psql: refused, conflicting key value violates exclusion constraint "reservations_no_overlap".
- [x] `docs/interleaving.md`: my own run, the trace, the anomaly, and all four repairs with what each cost.
- [x] `docs/adr-003-booking-concurrency.md`: decision, rejected alternatives with costs, consequences, revisit when.
- [x] `db/init.sql`: `btree_gist`, the named constraint and the id sequence.

PostgreSQL and Redis are stopped with `docker compose down` (without `-v`), so P10 starts from this data. I work alone, so the folder is pushed to GitHub instead of copied to a partner's laptop.

# P10 design notes

P10 takes the confirmation email out of the booking request, finds what that change breaks, puts a limit on it and counts what the limit refuses.

## Before

Run on 2026-12-04 at 17:21, on the unchanged copy of the P09 folder, with PostgreSQL started from the P09 data: 19 passed (9 behaviour, 3 architecture, 7 API). `--demo` printed its nine lines; `--race` printed "Only one guest has R7."

## The cost (Step 1)

`EmailNotificationSender` takes `sendSeconds` (0 by default, so tests and the demo do not change); the wiring reads it from `HOTEL_EMAIL_SECONDS`. Its counter now uses `Interlocked`, because a background worker will send while requests run. `tools/burst.cs` sends 30 legal bookings (R7 and R8, one night each, in the month given, default December 2026) and reads `GET /stats`; a month can only be used once, because the bookings stay.

With a 1 s sender: one booking 1.17 s (18 ms with the instant sender), 30 bookings 30.4 s. Measurements in `queue-trace.md`. 19 green: nothing changed yet except the delay.

## A background worker (Step 2)

`Notifications/Internal/QueuedNotificationSender.cs` implements `INotificationSender`: `SendConfirmation` writes the confirmation into a `System.Threading.Channels` channel and returns; one worker (`Task.Run`) reads the channel and calls the real sender. The wiring wraps the email sender in it and gives that to `BookingService`, which did not change: the P04 contract is why. The queue has no limit yet. With the 1 s sender a booking answers in 36 ms. 19 green.

## The unbounded queue (Step 3)

To see what is in memory the queue needs numbers, so I added them here: `NotificationCounts` (accepted, rejected, completed, failed, queued) and `ICountingNotificationSender` in the Notifications contract, and `GET /stats` shows them after the P08 counters when the app is wired with a queue (the tests' app has none, so their `/stats` answer is unchanged). `docs/openapi.yaml` is 1.2.0: five optional properties on Stats, so no client breaks. A fifth counter, `failed`, is my addition: a send that fails in the worker happens after the guest's answer, so this counter is the only place it can show (S3 asks for every failed message to be counted).

One trap: the single-reader unbounded channel cannot say how many items it holds (`Count` throws `NotSupportedException`), and my first run crashed on `/stats`. The ordinary unbounded channel can.

The burst into the unbounded queue: 30 accepted, 29 queued, all sent 30 s later. Measured with a small program: 30,000 waiting emails are 5 MB and 8 h 20 min of sending. 19 green.

## The bound (Step 4)

The channel is now bounded: at most `HOTEL_QUEUE_CAPACITY` confirmations (default 10), sent by `HOTEL_WORKERS` workers (default 1). `SendConfirmation` uses `TryWrite` on a channel whose `FullMode` is `Wait`, so a full queue answers false at once and nothing waits. I checked the other mode first: with `DropWrite` four `TryWrite` calls into a channel of two all answered true and only two items were kept, so a refusal would be invisible.

When the queue is full the confirmation is refused, counted in `notificationsRejected`, and the sender throws. Throwing is how every sender in this app says "not sent", and `BookingService` already turns it into Accepted with `NotificationFailed` (R6). So the booking is still a 201, and its answer says `notificationFailed: true`: the guest learns the email is not coming. This changes what that field means, because the email is now sent after the answer: it reports a refusal, and an email that fails later can only show in `notificationsFailed`. Both are written in `openapi.yaml`. 19 green.

## Backpressure (Step 5)

The burst against the bound: 30 bookings saved, 11 confirmations accepted, 19 refused, and 19 guests told `notificationFailed: true`; 11 s later all 11 were sent. With a mail server that stops answering (10 minutes an email) the bookings were just as fast and the refusals just as counted: S3's response, apart from a send that hangs for ever, which needs a timeout in a real sender.

Two tests in `NotificationQueueTests.cs`: `A_booking_does_not_wait_for_a_slow_email` (under 500 ms with a 1 s sender, email not sent yet) and `A_burst_bigger_than_the_bound_is_refused_counted_and_reported` (checks what the bound promises, not an exact split, plus that every refusal reached its guest). 21 green. With the sender called directly inside `SendConfirmation` again, both failed ("the booking took 1000 ms"); put back, 21 green.

## Stopping the app (Step 6)

`Close(drainLimit)` completes the channel (new confirmations are refused and reported), waits for the workers up to the limit, then cancels them and returns the counts. The wiring calls it from `ApplicationStopped` with 15 s and prints what was sent and not sent. I chose `ApplicationStopped` rather than `ApplicationStopping` because it comes after the last request has finished, so nothing new arrives while the queue drains. 15 s is the bound times the send time plus a margin: longer would let a dead mail server hang every deploy.

Checked on the running app: a polite stop with 7 queued took 8.1 s and sent all 11; with a dead mail server it gave up after 15.1 s and logged "not sent 11"; `kill -9` left 30 reservations and no trace of 8 emails. Test `Closing_sends_everything_that_was_accepted_first`: 22 green.

## Six shapes for the email job (Step 7)

The job: after a booking is saved, send one email that nobody waits for, with a limit on how much can pile up and a count of what is refused. I compared six ways to organise concurrent work against that.

| Shape | What it would look like here | Fit |
|---|---|---|
| Bounded queue and worker pool | A channel of at most 10 confirmations; `HOTEL_WORKERS` workers take them off and send them. | **Chosen.** One kind of job, no shared state, order does not matter, and the bound gives backpressure in one line (`TryWrite` answers false). |
| Actor | A mailbox and one worker per guest (or per room) that owns that guest's state, e.g. "never two emails to one guest at once". | Not needed: an email has no state to protect between messages. My single worker is an actor without state. Actor mailboxes are usually unbounded by default, which is the Step 3 problem again. |
| Reactive pipeline | Bookings as a stream through operators: buffer, batch every 5 s, throttle to the provider's rate, with demand flowing back from the slow end. | Too much for one stage. Worth it if the provider charged per call (batching) or limited the rate. TPL Dataflow with `BoundedCapacity` is the .NET way, if it comes to that. |
| Fork–join | Split one request into parts that run at the same time and wait for all of them, e.g. email and SMS together, or the search asking about R7 and R8 at once. | Wrong for this: the whole point is not to wait, and fork–join always waits for every part. It fits work inside one request, not work after it. |
| Structured concurrency | Every task has an owner that cannot finish before its tasks finish or are cancelled; errors reach the owner. | I used the idea. In Steps 2–5 the worker was `_ = Task.Run(...)`: started and owned by nobody. Step 6 gave it an owner: `Close` completes the queue, waits for the workers up to a limit, then cancels them, and the app calls it before it exits. The owner is the app, not the request, because the email outlives the request on purpose. |
| Software transactional memory | Shared values changed in memory transactions that retry on a conflict. | Nothing to use it on. The only shared memory is five counters that change one at a time (`Interlocked`). The values that must change together, a reservation and its rule, live in PostgreSQL, whose transactions already do this (P09). .NET has no STM in its standard library either. |

What decided it: the job has no state, no order and one stage, and the only hard question is what happens when it cannot keep up. A bounded queue answers that question directly.

## ADR-004 (Step 8)

`adr-004-notification-concurrency.md`: the email goes after the answer through a bounded queue that refuses, counts and reports when full, and drains for at most 15 s on a polite stop. Rejected: sending in the request, no limit, waiting for space, dropping silently; the outbox is deferred to P17. Writing the consequences showed a gap: S3 says every failed message is counted, and no test covered a send that fails after the answer. I added `A_send_that_fails_after_the_answer_is_counted` (the existing failing fake behind the queue): 23 green, and with the failure counter removed exactly that test failed. With `Close` giving up at once instead of waiting, the drain test failed (sent 0 of 10, queued 10), and so did this one, which needs the drain. I also updated S3 in `quality-scenarios.md` (met for a slow or dead mail server; not for a killed process or a hung send) and R6 in `requirements.md` (where each kind of failure is reported).

## After

Run on 2026-12-04 at 17:33:
- Checks: 23 passed, 0 failed (9 behaviour, 3 architecture, 7 API, 4 queue). Five runs in a row, all green.
- `--demo` prints the same nine lines as Before; `--race` prints "Only one guest has R7."
- One booking with a 1 s mail server: 36 ms (was 1.17 s). 30 bookings: 0.4 s (was 30.4 s).
- A burst of 30 into a queue of 10: 30 saved, 11 emails sent, 19 refused, counted and reported.

## Check and hand-over

Checked on 2026-12-04 against the P10 checklist:

- [x] Checks: 23 green.
- [x] The booking no longer waits for the email: 36 ms with a 1 s sender, measured with curl.
- [x] The queue has a bound (10) and the burst shows it: queued never above 10.
- [x] A full queue refuses at once, counts it and tells the guest: 19 rejected, 19 `notificationFailed: true`, 0 bookings lost.
- [x] `GET /stats` shows accepted, rejected, completed, failed and queued; `openapi.yaml` is 1.2.0.
- [x] A polite stop drains the queue (11 of 11 sent) and gives up after 15 s with a dead mail server ("not sent 11").
- [x] `kill -9` described as it is: 8 emails lost without a trace, 30 reservations kept.
- [x] `docs/queue-trace.md`: my measurements for every step.
- [x] `docs/adr-004-notification-concurrency.md`: decision, rejected alternatives with costs, consequences, revisit when.

PostgreSQL and Redis are stopped with `docker compose down` (without `-v`), so P11 starts from this data. The folder is pushed to GitHub.

# P11 design notes

P11 makes `POST /reservations` safe to send again when its answer was lost: the retry gets the answer the first attempt got, and clients retry without causing a storm.

## Before

Run on 2026-12-06 at 09:34, on the unchanged copy of the P10 folder, with PostgreSQL started from the P10 data: 23 passed (9 behaviour, 3 architecture, 7 API, 4 queue). `--demo` printed its nine lines; `--race` printed "Only one guest has R7."

## The bug (Step 1)

Test `The_same_key_twice_makes_one_booking_and_returns_the_same_id` sends Maya's booking twice with `Idempotency-Key: k-7f3a` and expects two 201s with the same body and one reservation. Today the retry gets 409 Unavailable for Maya's own room: 1 failed, 23 passed. On the real app the same with curl: R331 then 409, and one row in psql (`retry-trace.md`). The count of reservations is 1 either way, so the test checks the answer, not the count.

## The key table (Step 2)

`idempotency_keys` in `db/init.sql`: `key` is the primary key, then `request_hash`, `reservation_id`, `notification_failed` and `created_at`. Two columns are mine, not the sheet's:
- `reservation_id` is a foreign key to `reservations`, so the database itself refuses a key that names a booking that was never made.
- `notification_failed` keeps the rest of the first answer. Since P10 a 201 can say `notificationFailed: true`, and a retry should say the same, not `false`.

I did not run `docker compose down -v`: it deletes the volume every practice folder shares, with all the data from P07–P10. I ran the `CREATE TABLE` on the running database by hand, as P09 did for its constraint. A throwaway container from the same `postgres:18-alpine` image, started with only `db/init.sql`, has the three tables, and it refused a key pointing at R999, which does not exist. Nothing uses the table yet: 23 passed, and the Step 1 test still fails.

## Claiming the key (Step 3)

- `IIdempotencyStore` and `KeyClaim` are in the Reservations module's public contract. There are two stores: `InMemoryIdempotencyStore` (a dictionary under one lock, for the tests) and `PostgresIdempotencyStore` (on the same `ReservationsDb`, so on the same transaction).
- `UnitOfWork` hands each request both stores. In `Program.cs` it opens one transaction and commits unless the answer is an error (400 or more). A search's 200 has no status set, so "not an error" is the test, not "2xx". An exception rolls back when the transaction is disposed.
- `POST /reservations` reads `Idempotency-Key`. Without it the endpoint is exactly P10's. With it, the endpoint claims the key, books, then stores the id and `notificationFailed` under the key, or releases the key if the booking was refused. A key that is empty or over 100 characters is a 400: it is a primary key, and a client should not be able to store a megabyte in it.
- The hash is md5 of `guestName|guestEmail|room|checkIn|checkOut`. It holds nothing that changes between attempts.
- The Step 1 test now fails on "key already claimed" instead of on a 409. On the real app a retry is a 500 on 23505 (`retry-trace.md`).

Before the transaction went in I found a deadlock left from P09: two INSERTs for one room at exactly the same moment wait for each other inside the exclusion constraint, and one of them got a 500 instead of a 409. `PostgresReservationStore.Save` now retries a deadlocked INSERT once. It finds `40P01` anywhere in the exception chain, because EF Core wraps errors it considers transient. Eight simultaneous pairs: 6 deadlocks, 8 × 201 and 8 × 409, no 500. 23 passed, 1 failed (the Step 1 test).

## Answering the retry (Step 4)

The duplicate-key error now means "this request was seen before". `PostgresIdempotencyStore.Claim` catches exactly 23505 on `idempotency_keys_pkey`, the way P09 catches 23P01 on its constraint by name. It detaches the refused row (EF Core has already rolled back to its savepoint) and reads what is stored under the key. The endpoint answers that through the same `ToHttp` as a new booking, so the body is the same byte for byte: the id, and `notificationFailed` as the first answer had it. The in-memory store returns the same claim from its dictionary. 24 green: the Step 1 test passes.

On the real app (`retry-trace.md`): a lost reply and a retry got R355 twice with identical bodies, with one reservation and one key row. A retry sent while the first attempt was still running waited about 1.1 s behind the primary key, then got the same R356. A retry of a booking whose email the full queue had refused said `notificationFailed: true` again and queued nothing.

## A reused key (Step 5)

When the key was seen before but the stored hash differs from this request's hash, the endpoint answers 422 `IdempotencyKeyReused`. It does not answer the old booking, and it does not book under a key that already means something else. Test `The_same_key_on_a_different_booking_answers_422`: k-7f3a for R7, then for R8, gives 422 and one reservation. 25 green. On the real app, k-7f3a (R355) with R8 gave 422 and booked nothing; an empty key gave 400.

`docs/openapi.yaml` is 1.3.0: the optional `Idempotency-Key` header (1–100 characters, kept 24 hours), the replay described under 201, `InvalidRequest` for a bad key under 400, and the new 422. A client that sends no header sees no change. The md5 hash is for catching a client's mistake, not for security, so md5 is enough.

## Retrying without a storm (Step 6)

`Api/Retry.cs`: `WithBackoff` retries with a ceiling of 100 ms doubled up to 3200 ms. Each wait is random from 0 to the ceiling (full jitter). It stops when the next wait would end after the deadline, measured on a `Stopwatch` started before the first attempt, so slow attempts use up the deadline too. My addition is `retryOn`: only failures that might succeed next time are retried. A 400 or a 422 would be wrong again, in larger numbers.

`RetryTests.cs` has two tests with a fake clock:
- the deadline: 4 attempts and 700 ms of waiting in 1000 ms; with 300 ms attempts, 3 attempts and 300 ms;
- the filter: a wrong request gets 1 attempt, and two timeouts then an answer return the answer after 100 + 200 ms.

27 green. Broken on purpose: with the deadline counting only the waits, the first test got 4 attempts instead of 3; with the filter removed, the second retried the "422" until the deadline. Put back, 27 green.

`tools/retry-booking.cs` uses the helper for real, as a phone that waits 0.5 s against an app that needs 1 s: two attempts with no answer, waits of 69 and 139 ms, and the third attempt got R360, one reservation (`retry-trace.md`).

## ADR-005 (Step 7)

`adr-005-idempotent-booking.md`. It records the decision, what it costs (a table, a cleanup timer, a transaction per request, a 24-hour lifetime that must not be shortened) and its limits:
- a replay says Confirmed even after a cancel;
- the email is queued before COMMIT, which the outbox in P17 fixes;
- clients without a key are not protected.

It also lists what I rejected: looking for a matching booking, telling clients not to retry, a key made by the server, storing the whole body, a key column in reservations, and retrying without jitter or a deadline.

Writing it showed that `openapi.yaml` already promised a 24-hour lifetime that nothing enforced. I added the cleanup rather than drop the promise: `PostgresIdempotencyStore.DeleteOlderThan` runs on a timer when the app starts and every hour. A failed cleanup is only logged, because an exception on a timer thread would stop the app. On the database, with a 25-hour-old key and a 23-hour-old key planted by hand, starting the app printed "Idempotency keys older than 24 hours deleted: 1", and the 23-hour one stayed. 27 green.

## After

Run on 2026-12-06 at 09:47:
- Checks: 29 passed, 0 failed (9 behaviour, 3 architecture, 11 API, 4 queue, 2 retry), three runs in a row. The API tests added for P11: same key twice, reused key (422), two keys make two bookings, and a retry repeats `notificationFailed`. Breaking the replay to always say `false` failed exactly the last one.
- `--demo` prints the same nine lines as Before; `--race` prints "Only one guest has R7."
- A retry after a lost answer: 201 with the first body, byte for byte (was 409 for Maya's own room). The same key on another room: 422. On two instances: the same R361 from both.
- Two bookings of one room at the same instant: 201 and 409 (was sometimes 201 and 500).

I also updated R2 in `requirements.md` (sending a booking again) and S2 in `quality-scenarios.md` (the deadlock).

## Check and hand-over

Checked on 2026-12-06 against the P11 checklist:

- [x] The Step 1 test passes: two identical requests with one key get the same 201, and one booking exists.
- [x] A reused key is refused: the same key with a different room answers 422.
- [x] Two different keys make two bookings (test `Two_different_keys_make_two_bookings`).
- [x] A request with no `Idempotency-Key` still works: every P07–P10 API test sends none and passes unchanged.
- [x] `--demo` and `--race` behave as before.
- [x] `docs/adr-005-idempotent-booking.md`: Context, Decision, Consequences, Rejected, and Revisit when.
- [x] `db/init.sql` has `idempotency_keys` (checked on a throwaway container); `openapi.yaml` is 1.3.0.
- [x] `docs/retry-trace.md`: my own runs for every step, the deadlock, and two instances.

PostgreSQL and Redis are stopped with `docker compose down` (without `-v`), so P12 starts from this data. The folder is pushed to GitHub.

# P12 design notes

P12 adds a read replica, measures how far behind it runs, sends the reads that may be a moment old to it, and keeps a guest's own reads on the primary so that she always sees her own change.

## Before

Run on 2026-12-06 at 09:51, on the unchanged copy of the P11 folder, with PostgreSQL started from the P11 data: 29 passed (9 behaviour, 3 architecture, 11 API, 4 queue, 2 retry). `--demo` printed its nine lines; `--race` printed "Only one guest has R7."

## The replica (Step 1)

- `docker-compose.yml` has a second service, `replica`, from the same `postgres:18-alpine` image (it has `bash` and `pg_basebackup`, so nothing was downloaded), published on 127.0.0.1:15433 beside the primary's 15432.
- `db` now starts with its own `db/pg_hba.conf`, which allows replication connections for `hotel`, and with `max_slot_wal_keep_size=1GB`, so a replica that is gone for a long time cannot fill the primary's disk.
- `db/init.sql` creates the replication slot `replica`.

As in P11, I did not run `docker compose down -v`: it would delete the volume all the practice folders share. I created the slot on the running primary by hand, and `docker compose up -d --wait` recreated `db` with the new settings (same volume) and started the replica.

The three checks passed: `streaming | async`, `pg_is_in_recovery = t`, and an `INSERT` on the replica refused as read-only. Both servers held 248 reservations and 8 keys. A throwaway container started with only `db/init.sql` created the slot and the 3 tables. 29 green: the app does not use the replica yet (`replica-lag.md`).

## Measuring the lag (Step 2)

Three bursts of 200 000 rows: the replica had the last row 141, 126 and 89 ms after the commit, and was 16–32 MB behind straight after. A single row took 1–3 ms. I timed them with a loop on the replica watching for the last row by primary key, against the same host clock as the primary's commit time. Doing it that way, rather than only reading `pg_stat_replication`, showed that `replay_lag` straight after a burst (225–356 ms) overstated the real wait; the sheet expected it to show the old quiet value. `bytes_behind` is the number to trust right after a write. My first run read the two columns in a second `docker compose exec`, about 100 ms later, and saw 0 bytes behind every time; reading them in the same session as the INSERT fixed that. Table in `replica-lag.md`.

## Reading from the replica (Step 3)

- `GET /reservations/{id}` is the guest's booking page: id, room, dates and status, or 404 `NotFound`. It shows no name and no email, because ids are easy to guess (R101, R102, ...); anyone can still see which rooms are booked when, which is a question for S4. It uses `BookingService.FindReservation`, which is the store's existing `Find`.
- `Program.cs` has a second connection, to the replica on 15433 (`HOTEL_REPLICA_PORT`). `Reads` runs one read there with no transaction. If Npgsql fails to reach the replica (it finds `NpgsqlException` anywhere in the chain), `Reads` asks the primary instead.
- `Api/Reads.cs` holds `ReadFrom`, `ReadAnswer` and `ReadWork`. Every read answers with `Hotel-Read-From`.
- The search's cache miss now reads through `Reads`. Writes keep P11's unit of work, untouched.
- In the tests, `replicaIsBehind` gives the app a replica store that never receives a write.

New test `A_booking_can_be_read_back` passes. `A_guest_sees_her_own_booking_while_the_replica_is_behind` fails with 404, as it should until Step 4: 30 passed, 1 failed.

Live, with the replica's replay paused, Maya booked R362 and her refresh got 404 from the replica, 13 696 bytes behind. After resuming: 200, from the replica (`replica-lag.md`). The refresh said 404 because it read a copy that had not yet applied her commit. Her booking existed only on the primary for that moment.

## Read your own writes (Step 4)

`Api/ReadYourWrites.cs`: after a 201 from a booking or a 204 from a cancel, `Remember` sets the cookie `hotel-wrote-at` (milliseconds since 1970, `max-age` 5 s, HttpOnly, SameSite=Lax). `Choose` sends the booking page and the search's cache miss to the primary while the cookie is younger than the window, and to the replica otherwise. A cookie it cannot read counts as none. The clock is a `TimeProvider`, so a test can move it. The window is `HOTEL_READ_YOUR_WRITES_SECONDS` (default 5), about 30 times the worst lag I measured.

The note lives in a cookie, not in the app's memory, because there can be two copies of the app (P09), and a cookie reaches whichever one answers. It ends with the device: on her laptop Maya is a reader like anybody else.

Two new tests: `Someone_who_has_not_written_reads_the_replica` and `Her_reads_go_back_to_the_replica_when_the_window_ends` (4.9 s: primary; 5.1 s: replica). With them the Step 3 test passes: 33 green. With `Choose` always answering the replica, the Step 3 test and the window test failed; put back, 33 green.

Live, with the replica's replay paused: Maya's refresh came from the primary (200), anybody else's from the replica (404), and her own 6 s later from the replica (404). After a cancel, the replica still said Confirmed to everyone else while she saw Cancelled (`replica-lag.md`). `openapi.yaml` is 1.4.0: `GET /reservations/{id}`, `ReservationDetails`, `Hotel-Read-From` on reads and `Set-Cookie` on the 201 and the 204.

## The search cache (my extra step, after Step 4)

The sheet's ADR names a consequence: a search that misses the cache straight after a booking can read the replica before it has the booking, and Redis keeps that answer for 30 s. I measured it before deciding whether to accept it. With the replica paused, Omar's search after Maya's booking of R7 read the replica, and Redis said R7 was free for its full 30 s. It said so even to Maya, whose search asks Redis first. Omar acted on it and got 409. So a lag of milliseconds became 30 seconds of wrong answers.

`AvailabilityCache.Invalidate` now also sets `availability:written` in Redis for the same 5 s window (before raising the version). While it is there, a search that misses the cache reads the primary. That is read-your-writes for the one reader everybody shares. Test `A_search_right_after_a_booking_does_not_cache_the_replicas_old_answer`: the first search after a booking (no cookie, replica behind) comes from the primary and shows only R8, and so does the cached copy. 34 green; without the marker exactly this test failed. Live, with the replica paused, the search after the booking came from the primary and Redis kept "R8 only", and 6 s later a miss read the replica again (`replica-lag.md`).

## When a machine stops (Step 5)

- Replica stopped, as built: reads fell back to the primary (`Connection refused` in the log), and a booking took 0.19 s. The slot kept the missed changes; the restarted replica caught up by itself (R366 included) and took the reads again.
- Every commit waiting for the replica (`remote_apply`), then the replica stopped: Ali's COMMIT hung in `SyncRep` and his curl gave up after 10 s with no answer. The booking (R368) appeared when the replica came back, without Ali ever being told. His retry with the same `Idempotency-Key` got R368 in 0.11 s, so P11's key is what made that safe.
- Commit cost: 1.5–2.4 ms without waiting, 2.7–3.6 ms waiting for the replica's disk, 3.1–3.5 ms waiting for it to apply.

The primary is back to asynchronous (`sync_state = async`). Both experiments are in `replica-lag.md`.

## ADR-006 (Step 6)

`adr-006-read-replica.md`, with my numbers. Writes and every read inside a write stay on the primary. The booking page and the search's cache miss go to the replica, except for a client that wrote in the last 5 s (cookie) and for any cache miss in the 5 s after anybody's write (Redis marker). The read falls back to the primary if the replica does not answer, and replication stays asynchronous. The consequences include who may see the hotel behind, the 5 s bet, the undetected hung replica, the lost-primary case, and the guessable ids for S4. Rejected: every read on the primary, waiting for the replica on every commit (measured), carrying the LSN, remembering writers in memory, and accepting the stale cache (measured).

## After

Run on 2026-12-06 at 10:03:
- Checks: 34 passed, 0 failed (9 behaviour, 3 architecture, 16 API, 4 queue, 2 retry), three runs in a row. The five API tests added for P12: the booking page, her own booking while the replica is behind, someone without a cookie, the end of the window, and the search cache after a booking. Breaking the cookie router failed exactly the two that depend on it; removing the cache marker failed exactly the cache test.
- `--demo` prints the same nine lines as Before; `--race` prints "Only one guest has R7."
- Two copies of the app: Maya booked R369 on 5080 with the replica paused; her refresh on 5081 came from the primary (200), anybody else's from the replica (404).

I also updated R5 in `requirements.md` (the booking page shows it directly now), S1 in `quality-scenarios.md` (a wrong list for 30 s found and fixed) and S4 (the booking page shows room and dates to anyone with an id).

## Check and hand-over

Checked on 2026-12-06 against the P12 checklist:

- [x] The replica streams: `pg_stat_replication` shows `streaming`, `async`, 0 bytes behind.
- [x] A guest sees her own booking: with replay paused, a read with the booking's cookie answers 200 from the primary.
- [x] Everybody else reads the replica: the same read with no cookie answers 404 from the replica while it is paused.
- [x] The window ends: after 5 s the cookie no longer sends the read to the primary (test at 4.9 s and 5.1 s; live at 6 s).
- [x] A stopped replica does not stop the app: reads answered from the primary, a booking took 0.19 s.
- [x] The primary does not wait for the replica: `sync_state = async`, `synchronous_commit = on`, `synchronous_standby_names` empty, `postgresql.auto.conf` empty.
- [x] `docs/replica-lag.md` and `docs/adr-006-read-replica.md`: my measurements, the two experiments, the stale cache before and after, and Context, Decision, Consequences, Rejected and Revisit when.
- [x] `openapi.yaml` is 1.4.0; `db/init.sql` creates the slot, and `db/pg_hba.conf` lets the replica connect.

`docker compose ps` showed db, cache and replica up (replica healthy). Then all three were stopped with `docker compose down` (without `-v`), so P12b starts from this data: both volumes are kept, and the replica comes back as a replica.

# P12b design notes

P12b adds the payments database: a second PostgreSQL that holds the guests' money and commits on its own. A booking takes its deposit there, and the booking and the deposit commit together or not at all, with two-phase commit.

## Before

Run on 2026-12-06 at 10:12, on the unchanged copy of the P12 folder: 34 passed (9 behaviour, 3 architecture, 16 API, 4 queue, 2 retry). `--demo` printed its nine lines; `--race` printed "Only one guest has R7." PostgreSQL started from the P12 data: 256 reservations (highest R369), `max_prepared_transactions` 0.

## The deposit (my decision, before Step 1)

The activity sheet takes 120 EUR a night as the deposit, worked out in `BookingService`. I kept my P05 decision on card 6 instead (`contexts.md`): money rules belong to Payments.
- Rooms keeps the nightly price: 120 EUR for every room for now. Card 5 says it will depend on the room type.
- Reservations works out the stay's price (nightly price times nights) and sends it with the deposit request.
- Payments takes 30% of it: 72 EUR for a two-night stay.

So the numbers below are smaller than the sheet's: Maya pays 72 for 12–14 November, not 240. Ali, with 100 EUR, can pay two nights (72) but not three (108), so a three-night booking is how he gets refused.

## The payments database (Step 1)

- `docker-compose.yml`: a `payments` service on 127.0.0.1:15434, from the same `postgres:18-alpine` image (nothing downloaded), with its own volume `payments-data`. `max_prepared_transactions=10` on db, the replica and payments; the default, 0, refuses `PREPARE TRANSACTION`.
- `db/payments.sql` (new, runs on the payments database's first start): `accounts` and `payments`. Maya, Omar and Nora have 500 EUR, Ali 100, and P10's 30 burst guests 500 each.
- `db/init.sql`: the `decisions` table at the end, the coordinator's notebook.

The sheet recreates all three databases with `docker compose down -v`, so that `init.sql` runs again. I kept the hotel's data, as since P09, and applied the change by hand:
- I created `decisions` on the primary with the same statement as `init.sql`, and it replicated.
- I restarted the replica first with the new setting, then the primary, so the replica never allowed fewer promises than the primary.
- Only the payments database is new, so only `payments.sql` ran.

Checks: `SHOW max_prepared_transactions` gives 10 on all three. The accounts show Ali 100.00 and Maya, Nora, Omar 500.00, plus 30 burst accounts. `decisions` has 0 rows, on the replica too. The replica is streaming, `async`, 0 bytes behind; its log shows the primary's restart and then "started streaming WAL" again. The hotel still has 256 reservations and 9 keys. Tests: 34 green, nothing in the app has changed.

## Both or neither, by hand (Step 2)

I played the app in two psql sessions (`two-databases.md`). Omar's one night on R8, 24 December, has a stay price of 120 and a deposit of 36.

One after the other (R901): the hotel database committed, then the payments session ended without its COMMIT. R901 stayed Confirmed, with no payment, and Omar still had 500.00. Nothing recorded that the two belonged together; I deleted R901 by hand.

Promises first (R902): `PREPARE TRANSACTION` on both, then both sessions quit. Reopened, both promises were still listed in `pg_prepared_xacts`, R902 was invisible and Omar still showed 500.00. I wrote the decision, then `COMMIT PREPARED` on both: R902 Confirmed, 36 taken, Omar at 464.00, nothing left prepared. The replica never listed the promise; it showed R902 once it was committed.

## The deposit (Step 3, first half)

Tests first: `A_booking_takes_the_deposit` (Maya's two nights: 72 taken, 428 left) and `A_declined_deposit_books_nothing` (Ali's three nights: deposit 108, he has 100; 402 `DepositDeclined`, no booking, still 100). The test app gets a `payments` argument; without it a `FakePaymentService` pays every deposit, so the tests from before P12b book as often as they like. The tests did not compile (the contract had no guest), as they should.

Then the code:
- Rooms: `Room.NightlyPrice` (120 for every room for now).
- Reservations: `DateRange.Nights()`, and `BookingService` takes an `IPaymentService`. After the id and before the save it asks for the deposit with the stay's price. Declined gives `DepositDeclined`; Unavailable gives `PaymentsUnavailable`.
- Payments: `TakeDeposit(reservationId, guestEmail, stayPrice)`, with `PaymentStatus.Unavailable`. `Deposit.For` is the 30% rule, moved out of `SimulatedPaymentService`, which is removed. There are two services: `InMemoryPaymentService` (demo, race, tests) and `PostgresPaymentService`. The PostgreSQL one runs a conditional `UPDATE` of the account, then the payment row, in the request's own transaction on the payments database. It begins that transaction with the first deposit, so a cancel never connects there.
- API: 402 `DepositDeclined`, and 503 `NotBooked` when the payments database does not answer.
- `Program.cs`: the payments database on 15434, with `Timeout=2` and `Pooling=false`. For now the unit of work commits the hotel database and then the payments database, the Part A order, with the gap Step 2 showed. Reads get a payment service with no accounts; they never take a deposit.

36 green. With the Declined check removed, exactly `A_declined_deposit_books_nothing` failed. `--demo` prints the same nine lines; `--race` still gives one booking.

## The coordinator (Step 3, second half)

Tests first: `The_decision_is_written_before_anybody_is_told_to_commit` and `A_no_from_payments_undoes_the_promise_of_bookings`. They use databases that only write down, as SQL, what they were asked, and they compare the whole list in order. They did not compile, as they should.

`Api/TwoPhaseCommit.cs`:
- `TwoPhaseCommit` runs the protocol: prepare all, the decision, commit all. After a no it writes abort and rolls back every participant it asked. If the decision cannot be written, both stay prepared and it throws. After the decision it never undoes; a failed `COMMIT PREPARED` is logged "Not finished".
- `PostgresParticipant` prepares on the request's own connection and finishes on a connection of the coordinator's own. It undoes nothing after PostgreSQL said no out loud (any SQLSTATE but classes 08 and 57), because then the name holds no promise of ours.
- `PostgresDecisionLog` writes the decision as one statement on its own connection, committed when it returns.

`Program.cs`: the unit of work rolls both back on an error answer. When no deposit was taken (a cancel, a retry answered from its key) it commits the hotel alone; otherwise it hands both to the coordinator, and an abort answers 503 `NotBooked`. `openapi.yaml` is 1.5.0: 402 and 503 on the booking, and three titles added to `Problem`. `IdempotencyKeyReused` had been missing from that list since 1.3.0.

38 green. With the decision moved after phase two, exactly the order test failed.

Live (`two-databases.md`): Nora 201 (R370); Ali 402 with 100.00 untouched; payments stopped, Maya 503 in 0.01 s; payments started, Maya 201 (R373). Three decisions, three payments, nothing prepared on either. I also ran the no vote live by filling the payments database's 10 promise slots by hand. Omar got 503 with `53200`, the notebook said abort, the hotel's promise was undone, and nothing was booked or taken. With the slots freed, the same booking became R375.

One thing I noticed: the 201 handler queues the confirmation email and invalidates the cache before the unit of work commits. So a booking that the coordinator aborts can still send an email, and its guest gets the read-your-writes cookie. The cookie and the cache only cost a few primary reads. The email is wrong, and ADR-007 names it.

## What a promise costs (Step 4)

`tools/commit-cost.cs` does one row in each database 200 times each way, taking turns, after 20 to warm up, on scratch tables it drops at the end. It gets Npgsql through `#:project` on the app, so nothing was downloaded. In the two-phase way both INSERTs come before both PREPAREs, the order the app uses.

Three runs: one after the other 3.3–3.6 ms at the median, two-phase commit 8.1–8.7 ms: 4.8–5.1 ms more, about 2.4 times. That is five waits for the disk instead of two. The bigger cost is that both databases hold their locks for the whole exchange (`two-phase-cost.md`). Afterwards nothing was left prepared and no scratch table was left.

## Kill the coordinator between the phases (Step 5)

`HOTEL_CRASH_BETWEEN_PHASES=1` makes `BetweenPhases` (in `Program.cs`, handed to `TwoPhaseCommit`) print the two names and kill the process, after the decision and before phase two.
- Maya booked R7 12–14 April 2028. curl got "Empty reply from server". booking-R376 and payment-R376 were prepared, and the notebook said R376 commit. Her balance still showed 428.00.
- App restarted normally. Omar's overlapping booking waited on the hotel promise, and Maya's next booking waited on her own account row in payments. Both were blocked by `{0}`; there were six locks without a pid on the hotel database and four on payments.
- I kept the default 30 s statement timeout. The sheet's app switches it off, so a guest waits until somebody finishes the promise. With 30 s each guest gets an answer and the app gets its connection back. Neither frees the room or the money: Omar got 500 and Maya 503, both at 30 s, and both promises were still there. Maya's 503 says the payments database "did not answer", which is wrong here: it was a lock wait. A 503 that names the stuck promise would need a lock timeout on the deposit, kept apart from "not answering".
- Omar tried again. I read `decisions` (R376 commit) and ran `COMMIT PREPARED` on the hotel, and 0.15 s later his request answered 409. Then `COMMIT PREPARED` on payments: Maya 356.00, nothing prepared on either side.

## ADR-007 (Step 6)

`adr-007-two-phase-commit.md`, with my numbers.
- Context: the deposit in the payments database, and R901, the booking with no payment.
- Decision: the coordinator's order (deposit, booking, two PREPAREs, the decision, two COMMIT PREPAREDs); abort on a no; nothing undone after the decision; only the booking uses it; the settings; no refund on cancel yet.
- Consequences: what a no and a crash measured; 5 ms and the locks held for the whole exchange; the stuck promise and that nothing finishes it by itself; what the 30 s timeout does and does not do; the ten slots; the email sent before the commit.
- Rejected: one after the other, one database, a saga, no statement timeout, and the deposit rule in `BookingService`.

## After

Run on 2026-12-06 at 10:22:
- Checks: 38 passed, 0 failed (9 behaviour, 3 architecture, 18 API, 4 queue, 2 retry, 2 two-phase commit), three runs in a row. The four tests added for P12b are the deposit taken, a declined deposit, the decision before anybody is told, and a no that undoes the other promise. Ignoring a declined deposit failed exactly its test; writing the decision after phase two failed exactly the order test.
- `--demo` prints the same nine lines as Before; `--race` prints "Only one guest has R7."
- The databases agree. There are 261 reservations (256 + R902, R370, R373, R375, R376). The notebook has six rows: five commit and R374 abort. Payments has five rows, 324.00 in all: one per commit, none for the abort.

I also updated R2 in `requirements.md` (the deposit) and the deposit rows and the Reservations → Payments message in `contexts.md` (called since P12b, with the guest's email and `Unavailable`).

## Check and hand-over

Checked on 2026-12-06 against the P12b checklist:

- [x] Every server allows promises: `SHOW max_prepared_transactions` is 10 on db, the replica and payments.
- [x] A booking takes its deposit on both databases: a 201 leaves the reservation, the payment and a decisions row, commit (R370, R373).
- [x] A guest who cannot pay books nothing: Ali's three nights answered 402, and he still has 100.00.
- [x] A stopped payments database books nothing: 503, and neither database changed.
- [x] Nothing is left prepared: `pg_prepared_xacts` is 0 on the hotel database, the replica and payments.
- [x] Checks: 38 green (34 from P12 and four new).
- [x] `docs/two-databases.md`, `docs/two-phase-cost.md` and `docs/adr-007-two-phase-commit.md` exist. `openapi.yaml` is 1.5.0; `db/payments.sql` and the `decisions` table in `db/init.sql` are there.

`docker compose ps` showed all four services up (replica and payments healthy), and the replica streaming, `async`, 0 bytes behind. Then they were stopped with `docker compose down` (without `-v`). P12c starts from this data: the hotel, the replica and the payments database keep their volumes.

# P12c design notes

P12c moves the confirmation email into the booking's own commit (an outbox, carried by a relay through a broker to an email service). It makes the booking a saga with a card company that commits on its own, replacing P12b's two-phase commit. And it gives the guest's special request one counter per machine, so that a clash shows up instead of one edit silently winning.

## Before

Run on 2026-12-06 at 10:26, on the unchanged copy of the P12b folder: 38 passed. `--demo` printed its nine lines; `--race` printed "Only one guest has R7." The hotel had 261 reservations (highest app id R376, plus P12b's R902).

The broker is a second Redis in `docker-compose.yml` on 127.0.0.1:16380, from the same `redis:8-alpine` image as the cache (nothing downloaded). It has `--appendonly yes --appendfsync always`, so a note is on disk before Redis answers, and its own volume `broker-data`. The cache may forget; the broker may not. `redis-cli ping`: PONG.

## The lost email (Step 1)

P12b's app with `HOTEL_EMAIL_SECONDS=10`: Maya booked R380 (201), `/stats` said accepted 1, completed 0, and the app was killed with SIGKILL. After the restart R380 was Confirmed with its 72 paid, `/stats` said 0, and no email ever went. P10's drain only runs on a polite stop (`outbox-trace.md`).

## The outbox (Step 2)

Decisions:
- The confirmation is a row in `outbox`, in the booking's own transaction (`OutboxNotificationSender`, on the request's DbContext). The booking and "an email is owed" commit together, through P12b's two-phase commit too.
- BookingService no longer catches a failed confirmation. A note that cannot be written fails the booking, and the transaction takes both back. That reverses R6's old wording: there is no more "booked, but the email will not come".
- The relay, the broker, the email service and the two tables are Notifications' business, in `Notifications/Internal`. The architecture rules still hold: Notifications names only EF Core's `DbContext`, never Reservations.
- The relay publishes, then marks; the email service records, sends, commits, then acknowledges. Each of the four can die at any point and the email is still sent at least once. A second email needs a send that happened and a record that never committed.
- P10's in-memory queue is gone: `QueuedNotificationSender`, `NotificationCounts` and their four tests. `HOTEL_QUEUE_CAPACITY` and `HOTEL_WORKERS` are not read any more, and nothing drains on stop. The five notification counters stay in `GET /stats` at 0, so a client written for contract 1.5.0, which requires them, still finds them. Contract 1.6.0 marks them deprecated.
- The P11 test that a retry repeats `notificationFailed: true` is gone too: no booking can be answered that way any more.
- The broker connection fails fast and reconnects by itself (`AbortOnConnectFail=false`, `BacklogPolicy.FailFast`, 2 s timeouts). The app starts with the broker down, and the loops recovered on their own when it came back. The cache's connection is unchanged: it still stops the app at start if the cache is down.

Checks: 36 green (38 − 4 queue tests − 1 retry test + 3 outbox tests). Publishing after marking failed exactly the two relay tests; ignoring the `emails` record failed exactly the once-per-note test.

Live (`outbox-trace.md`): an ordinary booking emailed within 1.5 s. With the broker stopped Nora still got 201 in 0.08 s, and her note 9002 waited unsent until the broker was started, then went out. A relay killed before marking left note 9003 twice in the broker, and the guest got one email, with 0 pending. The crash also cost Omar his answer, though R383 was committed: the relay picks up a note within 200 ms, so a crash there lands right after the commit.

## The saga (Step 3)

Decisions:
- The payments database is the card company now, and its two calls are `ICardCompany.Charge` and `Refund`, each with a request id the hotel makes once. I wrote my own `PostgresCardCompany` around the sheet's one idea: the decision for a request id is a row in `charges`, written in the same transaction as the money, so a repeat is answered from the row. A refund of a charge it never received writes a void under the charge's id, so a late charge is declined. A closed card refuses a refund, and the refund rolls back.
- The deposit stays 30% of the stay's price (card 6, P12b's decision), not the sheet's 120 EUR a night. So it is 72 for two nights, and `Deposit` moved from `Payments.Internal` to Payments' public contract: the saga works the amount out once, when the run starts, and keeps it in `saga_runs`.
- The saga is orchestrated in `Api/BookingSaga.cs`, next to the API, like the two-phase commit coordinator it replaces (deleted, with its two tests). `BookingService` lost `Reserve` and the payment service. It has `Hold`, `CanConfirm`, `Confirm` and `Release` and knows nothing of money.
- Every step after the first starts with the compare-and-set on `saga_runs` (`UPDATE ... WHERE state = <the state it read>`). If another driver moved the run, the step rolls back and this driver stops.
- "Not booked" lets the hold go and frees the Idempotency-Key in the same transaction as the decision. Only the money waits.
- Pending holds the room: `reservations_no_overlap` and the status check were dropped and added again by hand on the live database, with `status IN ('Pending', 'Confirmed')`. `HasOverlap` and the in-memory store count it too, and `CountConfirmed` became `CountHolding`. A Pending reservation cannot be cancelled by the guest (404): it belongs to its saga.
- The front desk is `IFrontDesk` in Rooms, reading `rooms.in_service` (a new column, default true) on the caller's DbContext. A room out of service is also left out of the search.
- `UnitOfWork` now serves only the cancel (and takes no keys). A booking is the saga's steps, each in `Hotel(...)`, one hotel transaction. The search cache is emptied by the saga after each committed step that held or let go of a room. If the cache cannot be reached it says so and goes on: the step has already committed.
- The card company keeps P12b's settings: 2 s to connect, no pool, and the 30 s statement timeout.
- `decisions` (hotel) and `payments` (payments database) stay as P12b's history; nothing writes them now. `notification_failed` in `idempotency_keys` is no longer written.
- The demo and the race run the saga over lists. The demo's nine lines are unchanged; the race says "Reservations holding R7" instead of "Confirmed reservations for R7".

Checks: 39 green (36 − 2 two-phase commit tests + 5 saga tests). Mutations:
- A new request id on every charge failed the crash test and the four tests that read `c-R101` by name.
- Not freeing the key failed exactly the declined test.
- Treating a refused refund as no answer failed exactly the stuck test.

Live (`saga-trace.md`): Maya's R384 is done with one charge of 72. Ali's three nights (108 > 100) left R385 Cancelled and compensated, with a declined record, and his 100.00 untouched.

## A later step refused (Step 4)

Decisions:
- At start, before the app takes a request, `ResumeUnfinished` drives every run in `room_reserved`, `charged` or `compensating` on from its state, with the code a request runs. It prints one `Recovery:` line per run. The relay and the email service start after it, so a note the recovery writes is carried on the usual way.
- Recovery runs only at start. A refund the card company cannot be reached for stays `compensating` until the next start. That is why the in-tray query is "not `done` and not `compensated`", which shows waiting runs as well as stuck ones. A timer that retries would be the next piece (ADR-008).
- A run found at `room_reserved` whose card call gets no answer is decided "not booked" (DepositUnconfirmed), with a refund owed in case. Its guest got no answer anyway: their request died with the app.
- A repeat with the same Idempotency-Key while its booking is unfinished answers 409 BookingInProgress with `Retry-After: 1`. It neither books again nor waits; P11's repeat waited and got 201. Contract 1.6.0 says so.
- After the demo I put R8 back in service, so the next practice can book it. Nora's card stays closed, and R387 stays stuck in the in-tray, on purpose.

Checks: 40 green (39 + the repeat test). Answering an unfinished run as Booked failed exactly that test.

Live (`saga-trace.md`):
- Nora's R387: charged, the app killed, R8 out of service and her card closed, then a normal start. "Recovery: R387 was room_reserved, now stuck." Still one charge, R387 Cancelled, and 72 owed by hand.
- Maya's R388, with an open card: "now compensated", a charge and its refund, and her balance back to 212.00.
- With no app running, R387's Pending hold made PostgreSQL refuse a booking of R8 typed in psql.

## One counter per machine (Step 5)

Decisions:
- The special request and its version are two new columns on `reservations` (`special_request` up to 200 characters, `version` jsonb `{}`), added by hand on the live database. Clashes go into a new `clashes` table, where the same edit from the same machine is kept once (`UNIQUE NULLS NOT DISTINCT`).
- This app is machine A. Two copies of it on one database are still one machine, because they share one copy of every booking. Only the tablet, which keeps its own copy offline, is a second machine.
- The edit reads the row `FOR UPDATE`, so two edits at the same moment are compared one after the other.
- The version is in the body, not in an `If-Match` header: this write has four answers (stored, stale, clash, invalid), and the clash answer writes something.
- So the unit of work now commits whatever the answer, and only an exception rolls back. The cancel was the only other user, and its 404 writes nothing. The booking's old reason for rolling back errors (P11's key) went with the saga.
- An edit is only for a Confirmed reservation: a Pending one belongs to its saga, and a Cancelled one is history (404).
- The booking page shows `specialRequest` and `version` too: two new fields, contract 1.6.0. A 200 sets P12's read-your-writes cookie, so Maya sees her own change, not the replica's old version.
- Parsing is strict: text 1 to 200 characters, counted as PostgreSQL counts them, or null; counters whole numbers from 0 that fit in 32 bits; machine names 1 to 20 characters (my limit, so a version cannot grow without bound).

Checks: 47 green (40 + 4 version tests + 3 API tests). Writing a clash over the stored request (last write wins) failed exactly the clash test; writing a stale copy over it failed exactly the stale test.

Live (`clash-report.md`): on R384, late checkout 200 {"A":1}, early check-in 409 VersionStale, the tablet's extra bed 409 EditClash with both kept. Then the tablet's synced edit {"A":1,"B":1} was stored as {"A":2,"B":1}.

## ADR-008 (Step 6)

If the hotel could keep its own money, I would move the booking and its deposit back inside one database. A guest's account would be a table next to the reservations, and the booking would be one transaction: no saga, no Pending, no refunds and no in-tray.

## After

Run on 2026-12-06:
- Checks: 47 passed, 0 failed (9 behaviour, 3 architecture, 21 API, 2 retry, 3 outbox, 5 saga, 4 version), three runs in a row. From P12b's 38:
  - removed: P10's 4 queue tests, P11's retry of `notificationFailed: true`, and the 2 two-phase commit tests;
  - added: 3 outbox, 5 saga, 1 repeat while unfinished, 4 version and 3 special-request tests.
- `--demo` prints the same nine lines as Before, now through the saga over lists. `--race` prints "Only one guest has R7."
- The hotel has 271 reservations (highest app id R389): R380 to R389 from this practice, and none is Pending.
- A last booking after Step 5's new columns, through PostgreSQL: Ali's three nights again, 402. R389 was held, declined (`c-R389`) and released; it reads back with `specialRequest` null and version `{}`, and the app's log had no errors. `saga_runs`: 1 done, 4 compensated, 1 stuck.

I also updated:
- `requirements.md`: R2 (the saga), R6 (the outbox) and a new R7 (the special request).
- `contexts.md`: the deposit row, Pending, the card company's two calls, the event through the outbox, and "Sent" as an `emails` row.
- `openapi.yaml`, now 1.6.0.

## Check and hand-over

Checked on 2026-12-06 against the P12c checklist:

- [x] Checks: 47 green (the sheet counts 48 from its own P12b; ours differ by our own P12b tests and by the five P10/P11/P12b tests retired above).
- [x] No email owed by nobody: `SELECT count(*) FROM outbox WHERE NOT sent` is 0. All four notes (9001 to 9004) are in `emails` once each. The broker's stream holds 5 entries (9003 twice) and 0 pending.
- [x] No booking held by nobody: the in-tray lists only R387, stuck on purpose (Nora's 72, card closed). No reservation is Pending.
- [x] The money adds up for every guest: 500 (Ali 100), minus P12b's deposits, minus charges, plus refunds:
  - Maya 212.00 = 500 − 216 − 144 + 72
  - Nora 284.00 = 500 − 144 − 72 (closed)
  - Omar 248.00 = 500 − 252
  - Ali 100.00
- [x] The notes: `docs/outbox-trace.md`, `docs/saga-trace.md`, `docs/clash-report.md` and ADR-008, with ADR-007 marked superseded.

The replica was streaming, `async`, 0 bytes behind, and it has every table added by hand: `outbox`, `emails`, `saga_runs`, `clashes`, the new columns and the new overlap rule. R8 is back in service; Nora's card stays closed. Then everything was stopped with `docker compose down` (without `-v`). P13 starts from this data: the hotel, the replica, payments and the broker keep their volumes.

