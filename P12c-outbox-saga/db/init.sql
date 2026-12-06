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

-- P11: one row per booking attempt a client has claimed with an Idempotency-Key header.
-- key is the PRIMARY KEY, so a second request carrying the same key collides here instead of
-- booking again, and a second request arriving while the first is still running waits for it.
-- The row is written in the same transaction as the reservation, so the two exist together or
-- not at all; the foreign key makes the database refuse a key that names a booking that was
-- never made. notification_failed is the rest of the first answer (P10), so a retry gets that
-- answer and not a guess. Keys are kept 24 hours (ADR-005).
CREATE TABLE idempotency_keys (
    key                 text PRIMARY KEY,
    request_hash        text NOT NULL,                        -- md5 of the booking the key was first used for
    reservation_id      text REFERENCES reservations (id),    -- filled in once the booking is made
    notification_failed boolean NOT NULL DEFAULT false,
    created_at          timestamptz NOT NULL DEFAULT now()
);

-- P12: the replica's place in the primary's memory. The primary keeps every change the replica has
-- not received yet (up to max_slot_wal_keep_size), so a replica that was stopped for a while catches up.
SELECT pg_create_physical_replication_slot('replica');

-- P12b: the coordinator's notebook. One row per booking that changed both this database and the
-- payments database, written in a transaction of its own before either database is told to finish.
-- "commit" means: finish both. No row means nobody was ever told to commit, so undoing both is safe.
CREATE TABLE decisions (
    reservation_id text PRIMARY KEY,
    decision       text NOT NULL CHECK (decision IN ('commit', 'abort')),
    decided_at     timestamptz NOT NULL DEFAULT now()
);

-- P12c: the outbox (Notifications). The confirmation email a booking owes is a row here, written in the
-- booking's own transaction: the booking and "an email is owed" commit together or not at all. The relay
-- hands each unsent row to the broker, then marks it sent. One note per booking and event.
CREATE TABLE outbox (
    id             bigint GENERATED ALWAYS AS IDENTITY (START WITH 9001) PRIMARY KEY,
    event          text NOT NULL,                 -- BookingConfirmed
    reservation_id text NOT NULL,
    payload        jsonb NOT NULL,                -- the Confirmation's five fields
    sent           boolean NOT NULL DEFAULT false,
    created_at     timestamptz NOT NULL DEFAULT now(),
    UNIQUE (reservation_id, event)
);

-- P12c: the email service's memory. One row per note it has sent an email for, committed after the email
-- and before the broker is told the note is done. A note delivered again finds its row and sends nothing.
CREATE TABLE emails (
    note_id        bigint PRIMARY KEY,
    reservation_id text NOT NULL,
    sent_at        timestamptz NOT NULL DEFAULT now()
);
