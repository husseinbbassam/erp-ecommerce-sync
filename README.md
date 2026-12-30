# ERP to e-commerce sync (`erp-ecommerce-sync`)

[![ci](https://github.com/husseinbbassam/erp-ecommerce-sync/actions/workflows/ci.yml/badge.svg)](https://github.com/husseinbbassam/erp-ecommerce-sync/actions/workflows/ci.yml)

A small C#/.NET 10 service that keeps an ERP system and a web shop in step:

- **orders** go from the shop to the ERP
- **stock and prices** go from the ERP to the shop

It is built around what goes wrong between two systems that share no transaction.

## The problem

| What happens | What a simple integration does | What this one does |
|---|---|---|
| The service crashes after saving an order, before sending it | The ERP never gets the order | The order waits in the outbox and is sent after the restart |
| The ERP saves an order, but the answer is lost | A retry creates it twice | The retry finds the first one |
| The shop delivers the same order twice | Two orders in the ERP | The second one is ignored |
| An old stock value is retried after a newer one | The shop shows the old stock | Old values are dropped |
| An order contains an item the ERP does not know | Endless retries, or a lost order | Dead letter with the reason; replay after the repair |
| Somebody edits a price directly in the shop | Nobody notices | The reconciliation report shows it |

## How it works

```mermaid
flowchart LR
    Shop[Web shop]
    ERP[ERP]
    subgraph Service[Sync service]
        Import[Importer]
        Dispatch[Dispatcher<br/>4 workers]
        Reconcile[Reconciler]
    end
    DB[(PostgreSQL<br/>cursors, outbox,<br/>dead letters, reports)]

    Shop -- new orders --> Import
    ERP -- stock and price changes --> Import
    Import -- one transaction --> DB
    DB -- claim with a lease --> Dispatch
    Dispatch -- create order --> ERP
    Dispatch -- set stock and price --> Shop
    Shop -. compare .-> Reconcile
    ERP -. compare .-> Reconcile
```

1. The **importer** reads both change feeds. It saves the data, an outbox message and the feed
   position in one database transaction.
2. The **dispatcher** claims a message, calls the other system, and records the result. Failures are
   retried with growing delays. Messages that cannot succeed become dead letters.
3. The **reconciler** reads both systems, compares them directly, and reports the differences.

The reasons behind each decision are in [docs/design-notes.md](docs/design-notes.md).

## Quick start

You need Docker. Everything runs locally; there are no accounts or API keys.

```bash
git clone https://github.com/husseinbbassam/erp-ecommerce-sync.git
cd erp-ecommerce-sync
docker compose up --build
```

This starts PostgreSQL, a fake ERP, a fake shop, the sync service, and a demo that plays a working
day against them.

Output of a real run on a Windows 11 PC with Docker Desktop (the dead-letter JSON is left out):

```text
1. The ERP gets three items; stock and prices appear in the shop
   [ok] the shop shows all three items

2. 40 orders arrive while the ERP is slow, limited to 25 requests/s and failing 20% of calls
   [ok] all 40 orders are in the ERP exactly once
   took 17.8s

3. The ERP saves the next 3 orders but never answers
   [ok] the ERP has each of them exactly once

4. An order contains an item the ERP does not know
   [ok] it is dead-lettered with the reason
   [ok] after creating the item and replaying, the ERP has the order

5. A price changes in the ERP
   [ok] the shop shows the new price

6. Reconciliation
   [ok] both systems agree
   somebody edits MUG-01 directly in the shop
   StockDiffers MUG-01: Shop 999, ERP 480.
   PriceDiffers MUG-01: Shop 1.00, ERP 9.50.
   [ok] the report shows the wrong stock and the wrong price

All checks passed.
```

The services keep running afterwards, so you can try things yourself:

```bash
curl http://localhost:47182/status                             # outbox messages by status
curl http://localhost:47182/dead-letters                       # what failed, and why
curl -X POST http://localhost:47182/dead-letters/replay        # send all dead letters again
curl -X POST http://localhost:47182/dead-letters/7/replay      # send one again
curl -X POST http://localhost:47182/reconciliations            # compare both systems now

# make the ERP misbehave: latencyMs, errorRate, rateLimitPerSecond,
# failNext, hangAfterCommitNext, ignoreIdempotencyKeys
curl -X PUT http://localhost:47180/faults -H "Content-Type: application/json" -d '{"errorRate":0.5}'
```

`docker compose down` stops and removes the containers.

## Tests

```bash
dotnet test    # needs the .NET 10 SDK, and Docker for a temporary PostgreSQL
```

The integration tests use a real PostgreSQL and real HTTP calls to the fake systems. The hard cases:

| Case | Test |
|---|---|
| Crash between commit and publish | `CrashTests.Crash_between_commit_and_publish_loses_nothing` |
| Crash while the ERP is answering | `CrashTests.Crash_while_the_erp_is_answering_does_not_duplicate_the_order` |
| ERP timeout after the order was created | `OrderDeliveryTests.Erp_timeout_after_the_order_was_created_does_not_duplicate_it` |
| Duplicate delivery | `OrderDeliveryTests.Duplicate_delivery_from_the_shop_creates_one_order` |
| 12 workers, 30% errors, 5 lost answers | `OrderDeliveryTests.Many_workers_on_a_failing_erp_deliver_every_order_exactly_once` |
| Late replay of an old price | `StockAndPriceTests.Replaying_an_old_dead_letter_does_not_overwrite_a_newer_value` |

Crashes are simulated inside the test process: a worker is abandoned without cleanup, and a new one
continues from the database alone. The tests do not kill a real operating system process.

## Design trade-offs

- **PostgreSQL as the queue, no message broker.** One service less to run, and the outbox is needed
  either way. The price is polling, so a change takes a few seconds to arrive.
- **At least once, made harmless.** Exactly-once delivery between two systems is not possible. Stable
  keys, a lookup before each retry and absolute values make a repeated call harmless.
- **Reconciliation reports, it does not repair.** Which side is right is a business decision.
- **Simple SQL instead of an ORM.** The locking is the interesting part, so it stays visible.

## Known limitations

- New orders only. Changed or cancelled orders are not synced.
- Stock is sent as the ERP reports it. If the ERP changes an item while a shop order for it is still
  waiting, the shop briefly shows too much stock.
- If the ERP ignores idempotency keys *and* is still working on a timed-out request when the retry
  looks for it, a duplicate is possible. The reconciliation report shows it.
- During a long ERP outage every waiting message ends as a dead letter and must be replayed.
- Reconciliation reads all data every time, so it suits small catalogues and order volumes.
- Finished outbox rows are never deleted.
- The HTTP endpoints have no authentication. The compose file publishes them on localhost only.
- No taxes, shipping costs, discounts or currency conversion.

## Project layout

```
src/CommerceSync     the sync service: Adapters, Storage, Sync
src/FakeErp          an ERP that can be slow, limited, broken or silent
src/FakeShop         a minimal web shop
src/Demo             the scenario played by docker compose
tests/               unit and integration tests
```

To connect a real system, implement `IErpClient` or `IShopClient` from
[Contracts.cs](src/CommerceSync/Adapters/Contracts.cs).

All data here is invented, and no real vendor's API is used.

## License

[MIT](LICENSE)
