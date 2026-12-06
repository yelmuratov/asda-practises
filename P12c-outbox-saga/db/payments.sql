-- P12b: the payments database: a second PostgreSQL, standing in for the system that holds the guests'
-- money. PostgreSQL runs this file once, when the payments database is first created.
-- P12c: it is the card company now: another company's system, which the hotel reaches only through
-- two calls, a charge and a refund (HotelBooking/Payments/ICardCompany.cs).

-- What each guest has. Nobody may spend money they do not have.
CREATE TABLE accounts (
    guest_email text PRIMARY KEY,
    balance     numeric(10,2) NOT NULL CHECK (balance >= 0),
    closed      boolean NOT NULL DEFAULT false   -- P12c: a closed card takes nothing and gives nothing back
);

-- The deposits taken, one per reservation: a second one for R101 is refused. The amount is the
-- deposit (30% of the stay's price, card 6), not the price.
-- P12c: nothing writes it any more (charges below replaced it); kept as P12b's history.
CREATE TABLE payments (
    reservation_id text PRIMARY KEY,
    guest_email    text NOT NULL,
    amount         numeric(10,2) NOT NULL CHECK (amount > 0)
);

INSERT INTO accounts (guest_email, balance) VALUES
    ('maya@example.com', 500),
    ('omar@example.com', 500),
    ('nora@example.com', 500),
    ('ali@example.com',  100);

-- P10's tools/burst.cs books as guest1R7@example.com ... guest15R8@example.com: accounts for them too,
-- so that tool still books.
INSERT INTO accounts (guest_email, balance)
SELECT format('guest%s%s@example.com', night, room), 500
FROM generate_series(1, 15) AS night, unnest(ARRAY['R7', 'R8']) AS room;

-- P12c: every decision the card company made, one per request id, written in the same transaction as the
-- money. A request id it has seen is answered from here and never acted on twice. A refund of a charge it
-- never received writes a void under the charge's id, so that charge can never land later.
CREATE TABLE charges (
    request_id     text PRIMARY KEY,           -- c-R101 for a charge, r-R101 for its refund
    reservation_id text NOT NULL,
    guest_email    text NOT NULL,
    kind           text NOT NULL CHECK (kind IN ('charge', 'declined', 'refund', 'void')),
    amount         numeric(10,2) NOT NULL CHECK (amount >= 0)
);

