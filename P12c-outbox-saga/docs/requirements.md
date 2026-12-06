# Requirements: hotel booking app, version 1

The hotel has two rooms: R7 (standard) and R8 (deluxe). Guests book on the website; a receptionist books for guests who phone or walk in. Both go into one shared list.

Dates count nights, not days. A stay of 12–14 November uses the nights of the 12th and the 13th. The 14th is the check-out day, so the next guest can check in that day (a half-open date range: check-in counts, check-out does not).

Not in version 1: prices, payments, invoices, logins, housekeeping. (Since P12b a booking takes a deposit from the guest's account, at one price of 120 EUR a night: see R2.)

## R1 · Search
A guest or receptionist can list the rooms that are free for given dates.
Check: empty hotel, 12–14 November → R7, R8.
Proof: Free rooms 12-14 Nov: R7, R8

## R2 · Book
A guest or receptionist can book a free room. The app answers with a reservation id.
Check: Maya books R7 for 12–14 November → Accepted R101.
Proof: Maya books R7 12-14 Nov: Accepted R101
Sent again (since P11): when the answer is lost, the client sends the same booking with the same `Idempotency-Key` and gets the first answer, Accepted R101, not Unavailable for her own room; nothing is booked twice. The same key on a different booking is refused (422). Proof: tests `The_same_key_twice_makes_one_booking_and_returns_the_same_id` and `The_same_key_on_a_different_booking_answers_422`; on the running app, on one instance and across two (`retry-trace.md`, ADR-005).

Deposit (since P12b): a booking takes 30% of the stay's price from the guest's account in the payments database, and the booking and the deposit commit together or not at all (ADR-007). Since P12c the money is with a card company, and a booking is a saga: the room is held as Pending, the card is charged, and the booking is confirmed, each step committed on its own (ADR-008). A booking that is not made leaves its reservation Cancelled, its hold let go at once, and any money taken is refunded. Proof: the five `SagaTests`; on the running app R384 (Maya) was done with one charge of 72, and Ali's three nights left R385 Cancelled, its run compensated and a declined record, with his 100.00 untouched (`saga-trace.md`). Maya's 12–14 November costs 240, so 72 is taken. A guest who cannot pay gets DepositDeclined (402) and nothing is booked. Proof: tests `A_booking_takes_the_deposit` and `A_declined_deposit_books_nothing`; on the running app, R370 left a reservation, a payment of 72.00 and a decisions row, and Ali's three nights (deposit 108, he has 100) answered 402 with his 100.00 untouched (`two-databases.md`).

## R3 · No clash
A room never has two Confirmed bookings on the same night. Check-out must be after check-in.
Check: Omar asks for R7 on 13–15 November → Unavailable. 15–15 November → InvalidDates.
Proof: Omar books R7 13-15 Nov: Unavailable; Omar books R8 15-15 Nov: InvalidDates; Nora books R7 14-16 Nov: Accepted R102
Two requests at the same moment: before P09 the race gave R7 two Confirmed reservations for 12–14 November (design-notes.md, "The race"). Since P09 PostgreSQL itself refuses the second one (constraint `reservations_no_overlap`), on one instance and on two (interleaving.md).

More examples:
- Maya R7 12–14 → Confirmed (already booked: nights of the 12th and 13th)
- Omar R7 13–15 → Unavailable (night of the 13th is Maya's)
- Nora R7 14–16 → Accepted (no shared night: the 14th is Maya's check-out day)

My examples for R8, which is already booked for 20–22 November (nights of the 20th and 21st):
- R8 22–24 → Accepted (no shared night: the 22nd is the check-out day of the first guest)
- R8 19–21 → Unavailable (night of the 20th is shared)

## R4 · Cancel
A booking can be cancelled. It is kept as Cancelled and no longer blocks the room.
Check: Maya cancels R101 → R7 is free again for 12–14 November.
Proof: Maya cancels R101: True, then Free rooms 12-14 Nov: R7, R8

## R5 · View
A booking can be looked up by its id.
Check: R101 → Maya, R7, 12–14 November, Confirmed.
Proof (indirect): Maya cancels R101: True. Cancel finds R101 by its id with ReservationStore.Find("R101") before cancelling it. The demo does not print the booking's details, so the full view line is not shown yet.
Since P12 the booking page shows it directly: `GET /reservations/R101` → `{"id":"R101","room":"R7","checkIn":"2026-11-12","checkOut":"2026-11-14","status":"Confirmed"}` (test `A_booking_can_be_read_back`). It leaves out Maya's name and email on purpose, because ids are easy to guess (S4). It may be answered by the replica a moment behind, except for the guest who has just booked or cancelled (ADR-006).

## R6 · Failed message
If the confirmation cannot be sent, the booking stays saved and Accepted, and the failure is reported.
Check: the mail server is down when Maya books R7 for 12–14 November → Accepted R101, the failure is reported, and R101 is still in the store.
Proof until P12b: test `A_failed_confirmation_keeps_the_booking` passed (replaced in P12c, see below): with a sender that always fails, Maya gets Accepted R101, `NotificationFailed` is true, and the store has 1 reservation.
Since P10 the email is sent after the answer, by a queue with a limit (ADR-004), so the failure is reported in one of two places. If the queue is full and refuses the email, the guest is told: Accepted with `notificationFailed: true`, counted in `notificationsRejected` (test `A_burst_bigger_than_the_bound_is_refused_counted_and_reported`, removed with the queue in P12c). If the mail server fails after the answer, the guest already has Accepted with `notificationFailed: false`, and the failure is counted in `notificationsFailed` on `GET /stats` (test `A_send_that_fails_after_the_answer_is_counted`, removed with the queue in P12c). Either way the booking stays.
Since P12c the confirmation is a row in the `outbox` table, written in the booking's own transaction, and a relay and an email service send it afterwards (ADR-008). The email can no longer fail apart from the booking: a confirmation that cannot be written fails the booking, and nothing is saved (test `A_confirmation_that_cannot_be_written_fails_the_booking`). A mail server or broker that is down only delays the email, which is still owed on disk and goes out when they are back. So `notificationFailed` is always false. Proof: `outbox-trace.md`, Step 2: with the broker stopped Nora got 201 and her email went out when it was started again; a relay killed before marking published a note twice and the guest got one email.

## R7 · Special request (since P12c)
A guest can ask for something for a confirmed booking (a late checkout, an extra bed), up to 200 characters. Every change says which version of the request it was based on. A change made from an old copy is refused, never written over a newer one. Two changes made without seeing each other are both kept for the front desk, never decided by a clock.
Check: Maya asks for a late checkout on R101 → 200, version {"A":1}. Her phone then sends an early check-in based on {} → 409 VersionStale. The front-desk tablet, offline, sends an extra bed based on {"B":1} → 409 EditClash, both kept, and R101 still says late checkout.
Proof: tests `An_edit_based_on_the_stored_version_is_accepted_and_counted`, `An_edit_based_on_an_older_version_is_refused`, `Two_edits_that_never_saw_each_other_are_both_kept` and the four `VersionTests`; on the running app, the same three edits on R384 (`clash-report.md`).

