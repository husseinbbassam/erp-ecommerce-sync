-- Where the last successful read of each feed ended.
create table if not exists sync_cursor (
    feed        text primary key,
    position    text not null
);

-- One row per shop order ever seen. The primary key is what stops a second import.
create table if not exists imported_order (
    external_id     text primary key,
    imported_at     timestamptz not null default now(),
    erp_document_no text
);

-- The newest ERP version of each item that has reached the shop.
create table if not exists pushed_item (
    sku     text primary key,
    version bigint not null
);

create table if not exists outbox (
    id              bigint generated always as identity primary key,
    type            text not null,
    partition_key   text not null,          -- messages with the same key are sent one at a time
    idempotency_key text not null unique,   -- the same change can only be queued once
    payload         jsonb not null,
    status          text not null default 'pending'
                    check (status in ('pending', 'in_flight', 'done', 'dead', 'superseded')),
    attempts        int not null default 0,
    attempt_limit   int not null,
    next_attempt_at timestamptz not null default now(),
    lease_id        uuid,
    lease_until     timestamptz,
    last_error      text,
    created_at      timestamptz not null default now(),
    completed_at    timestamptz
);

create index if not exists outbox_open on outbox (next_attempt_at, id) where status in ('pending', 'in_flight');
create index if not exists outbox_open_by_key on outbox (partition_key, id) where status in ('pending', 'in_flight', 'dead');

-- The database itself refuses two senders for the same order or item.
create unique index if not exists outbox_one_in_flight_per_key on outbox (partition_key) where status = 'in_flight';

create table if not exists reconciliation_report (
    id          bigint generated always as identity primary key,
    created_at  timestamptz not null default now(),
    mismatches  jsonb not null
);
