# Design notes

Why the engine is built the way it is. Each section names the problem, the choice, and what the
choice costs.

## 1. Transactional outbox

**Problem.** Importing an order means two things: remember it here, and create it in the ERP. A
database and a remote API cannot share a transaction. Save first and crash, and the ERP never gets
the order. Call first and crash, and we forget that we called.

**Choice.** `ImportStore` saves the order, a message in the `outbox` table and the feed cursor in one
database transaction. `Dispatcher` sends the message later. A crash at any point leaves either
nothing (the feed is read again) or a message that is still waiting.

**Cost.** Delivery is *at least once*, not exactly once. The receiver may see a message twice, which
is why sections 2 and 3 exist. It also adds a delay: up to one poll plus one idle wait.

**Why no message broker?** There is one producer and one consumer, and they share a database. A
broker would still need an outbox to be filled safely.

## 2. Idempotency at both ends

- **Coming in:** `imported_order.external_id` is the primary key. Reading the same order again, even
  from two processes at once, inserts nothing. So the cursor may safely be too old, never too new.
- **Going out:** every message has a key built from business data (`order:WEB-1001`,
  `item:MUG-01:v7`). It is the same on every attempt and after a replay. A random key made at send
  time would be new after a crash and protect nothing.

## 3. A timeout is not a failure

**Problem.** The ERP saves the order, then the answer is lost. We see a timeout and cannot tell this
from "nothing happened".

**Choice.** Two protections, because many ERPs do not support idempotency keys:

1. The key is always sent. An ERP that supports it returns the first order again.
2. From the second attempt on, the dispatcher first asks the ERP for an order with this shop number.

**Cost and remaining gap.** Each retry costs one more call. With an ERP that ignores keys, a request
could still be running inside the ERP when the lookup says "not found"; both requests would then
create an order. Only the ERP can close that gap, with a unique index on the external reference.
Reconciliation reports such duplicates.

## 4. Claiming work with a lease

**Problem.** Several workers must not take the same message, and a message must not be lost when its
worker dies.

**Choice.** One `UPDATE ... FOR UPDATE SKIP LOCKED` marks a message `in_flight` with a random
`lease_id` and an end time, and commits. The HTTP call happens *outside* any transaction, so a slow
ERP does not hold locks or connections. If the worker dies, the lease ends and another worker takes
the message. Every later status update checks `lease_id`, so a worker that lost its lease changes nothing.

**Details that matter.**
- The attempt is counted when the message is claimed. A message that crashes the process every time
  therefore still ends as a dead letter.
- The lease must be longer than two HTTP timeouts; the service refuses to start otherwise.
- Only the database clock is used, so clock differences between servers do not matter.

## 5. Order per item

**Problem.** Stock 10, then stock 5. If the first message is retried late, the shop ends at 10.

**Choice.**
- Messages carry **absolute values**, not differences, so sending one twice is harmless.
- Messages with the same `partition_key` are sent one at a time. A partial unique index enforces
  this in the database, not only in the query.
- A newer change marks older unsent ones `superseded`. A burst of changes costs one call.
- Before sending, the version is compared with the last one that reached the shop. A dead letter
  replayed a day later cannot bring back yesterday's price.

**Cost.** A shop call that timed out may still arrive late and overwrite a newer value. Most shop
APIs accept no version to prevent that. Reconciliation finds it.

## 6. Retries, throttling and dead letters

| Answer | Treated as | Reaction |
|---|---|---|
| timeout, connection error, 5xx, 408 | transient | exponential backoff with jitter |
| 401, 403 | transient | an expired credential is our problem; it should not kill every message |
| 429 | throttled | wait as told; the attempt is not counted |
| other 4xx | permanent | dead letter at once |

Retries live only in the outbox. A second retry layer in the HTTP client would multiply the
attempts and would be forgotten on restart.

A replay keeps the idempotency key and the attempt counter, and only raises the limit. The counter
is what tells the dispatcher that the order may already exist.

The wait grows only with *counted* failures. An earlier version used the total number of attempts,
so rate-limited messages waited far too long after their next real error. The demo showed it: 40
orders took 38.8 s before the fix and 17.8 s after it (one run each).

**Known weakness.** In a long ERP outage every message uses up its attempts and must be replayed. A
circuit breaker that pauses sending would be the next improvement.

## 7. Reconciliation

**Problem.** People edit data by hand, calls arrive late, code has bugs. The outbox can only say what
we *tried*.

**Choice.** The job reads both systems and compares them directly. It adds the outbox state to each
mismatch ("dead: item unknown"), which is usually the explanation.

The two systems cannot be read at the same instant, so a single comparison would also report orders
that are just on their way. The job compares twice, with a pause, and reports only what is wrong
both times.

It never repairs anything. If a price differs, only a person knows which side is right.

**Cost.** It reads everything, every time. That is fine for thousands of orders, not for millions; a
real one would compare a time window.

## 8. Things left out on purpose

- **No EF Core.** The important parts are a handful of SQL statements (`SKIP LOCKED`, partial
  indexes, `ON CONFLICT`). Dapper keeps them visible.
- **No separate projects for domain, application and infrastructure.** One service with three
  folders is enough. The interfaces `IErpClient` and `IShopClient` exist because there really are
  two other systems that will be replaced.
- **No migration tool.** v0.1 has one schema, created at startup. The first change to it needs one.
