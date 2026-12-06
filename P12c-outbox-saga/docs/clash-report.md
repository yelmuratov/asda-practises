# A clash, reported

Three edits of the special request on Maya's R384 (R7, 12-14 July 2028), sent to the running app on 2026-12-06 with the files in `docs/requests/`. This app is machine A. The front desk's tablet, which kept its own copy of R384 while its Wi-Fi was down, is machine B.

| Edit | Based on | Stored then | Answer |
|---|---|---|---|
| Maya's phone: late checkout (`maya-late-checkout.json`) | {} | {} | 200, version {"A":1} |
| Maya's phone: early check-in (`maya-early-check-in.json`) | {} | {"A":1} | 409 VersionStale: older |
| The tablet: extra bed (`front-desk-extra-bed.json`) | {"B":1} | {"A":1} | 409 EditClash: both kept |

Afterwards R384 still said "late checkout", version {"A":1}. The booking page showed that, read from the replica. The `clashes` table had one row: kept "late checkout" {"A": 1}, other "extra bed" {"B": 1}.

- The early check-in was written from a copy that never saw the late checkout. Stored, it would have wiped the late checkout out without a word. So it was refused, and the phone has to read again before it changes anything.
- The extra bed and the late checkout each had a change the other never saw. Neither is "the newer one", so the app picked neither: both went to the front desk.

Edge cases I tried after the three:
- The late checkout sent again, as after a lost answer, got 200 with {"A":1}: it is already stored.
- The tablet sent the extra bed twice; `clashes` still has one row.
- basedOn {"A":5} got 400: only machine A counts A's changes, and it has made one.
- An empty text got 400 (null is the only "nothing"), and an edit of the Cancelled R385 got 404.
- The front desk decided. The tablet synced and sent "late checkout, extra bed" based on {"A":1,"B":1}: newer than {"A":1}, so it was stored as {"A":2,"B":1}.

## The same two edits, decided by a clock (worked out, not observed)

Last write wins keeps the edit with the later timestamp. Say machine A's clock is right and the tablet's runs 200 ms fast, and the late checkout really was made after the extra bed:

| Edit | Really made | Stamped | Kept by last write wins |
|---|---|---|---|
| Maya's late checkout, machine A | 10:00:00.040 | 10:00:00.040 | no |
| The tablet's extra bed, machine B | 10:00:00.000 | 10:00:00.200 | yes |

The tablet's stamp is larger, so "extra bed" wins and "late checkout" disappears, with no error and no log line, although it was the later change. Even with perfect clocks, last write wins would still drop one of two edits that never saw each other. The counters do not ask which came later: they see that neither saw the other.
