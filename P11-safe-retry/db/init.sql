-- The hotel booking app's tables. PostgreSQL runs this file once, when the database is first created.
-- Rooms owns the rooms table and Reservations owns the reservations table. There is no foreign key
-- between them: each module keeps its own data (L03).

-- P09: btree_gist lets one GiST index compare the room with = next to the dates with && (overlap).
-- Without it PostgreSQL refuses the exclusion constraint below: GiST has no = for text on its own.
CREATE EXTENSION IF NOT EXISTS btree_gist;

CREATE TABLE rooms (
    number text PRIMARY KEY,
    type   text NOT NULL
);

CREATE TABLE reservations (
    id          text PRIMARY KEY,   -- R101, R102 ...: a second R101 is refused
    guest_name  text NOT NULL,
    guest_email text NOT NULL,
    room        text NOT NULL,
    check_in    date NOT NULL,
    check_out   date NOT NULL,
    status      text NOT NULL CHECK (status IN ('Confirmed', 'Cancelled')),
    CHECK (check_out > check_in),       -- a stay has at least one night

    -- P09: the booking rule itself. A room never has two Confirmed reservations sharing a night,
    -- whatever writes the row: the app, a second copy of it, a script or someone in psql.
    -- Cancelled rows do not count, so a cancelled stay can be booked again. The name is fixed
    -- because the Reservations module recognises this one refusal by it.
    CONSTRAINT reservations_no_overlap EXCLUDE USING gist (
        room WITH =,
        daterange(check_in, check_out, '[)') WITH &&
    ) WHERE (status = 'Confirmed')
);

-- P09: reservation ids come from a sequence, not from counting the rows. Two bookings that counted
-- the rows at the same moment both got R101; nextval never gives the same number to two callers.
CREATE SEQUENCE reservation_ids START 101;

INSERT INTO rooms (number, type) VALUES ('R7', 'Standard'), ('R8', 'Deluxe');
