# AmbitDB

AmbitDB is a PostgreSQL 17 distribution with the `pg_ambit` C extension compiled in and preloaded. It moves hierarchical authorization, row-level and column-level enforcement, and subtree-aware sorted pagination inside PostgreSQL so application servers, background workers, and direct `psql` sessions share one policy boundary.

## What pg_ambit provides

1. **Tamper-proof principal binding.** Application connection pools connect as a `delegate` role and bind each transaction with `SELECT ambit.set_principal($1)`. The active principal lives in backend C memory rather than a PostgreSQL GUC, so `SET` or `set_config()` cannot forge it, and PostgreSQL clears it unconditionally on `COMMIT` or `ROLLBACK`. Direct database roles (`support_ro`, `auditor_direct`) bind automatically to a fixed principal on login.
2. **Hierarchical resource tree and interval algebra.** Resources live in `ambit.resources` with Euler tour intervals `(tin, tout)` maintained automatically on inserts and subtree moves. Effective access is computed in C as `(Grants ∩ Scope) \ Deactivated`, supporting nested groups, time-bounded grants (`valid_from`, `valid_until`), and instant subtree deactivation.
3. **Row, verb, and column policies.** Calling `ambit.protect_table(...)` enables and forces Row Level Security for `SELECT`, `UPDATE`, and `DELETE` (preventing cross-tenant existence oracles by returning zero rows for unseen records) and attaches `BEFORE` triggers that enforce per-verb permissions, per-column `UPDATE` permissions, immutable columns, and action-only columns executed via `ambit.run(...)`.
4. **Subtree-aware GiST sort indexes.** Calling `ambit.create_sort_index(...)` builds a native GiST index (`ambit.ambit_key_ops`) that packs sort order, Euler bounds, and a 4,096-bit ancestor Bloom filter into one index per ordering. Sparse paginated queries return sorted pages without scanning rejected rows or storing separate 6x projection tables.

## Quick start

Pull the image from GitHub Container Registry or build it locally from this repository.

```bash
docker build -t ambitdb:dev .
docker run -d --name ambitdb \
  -e POSTGRES_HOST_AUTH_METHOD=trust \
  -p 5432:5432 \
  ambitdb:dev
```

Cluster initialization creates an `ambit_template` database with `pg_ambit` already installed so test harnesses can create isolated databases in under 300 ms with `CREATE DATABASE test_db TEMPLATE ambit_template`. Use SCRAM-SHA-256 authentication and TLS outside local development.

## Benchmarks on 1,000,000 products

The benchmark in [benchmarks/RESULTS.md](benchmarks/RESULTS.md) reproduces the 1,000,000-product, 6-level retail hierarchy (`1,010,556` resources across root, divisions, chains, regions, stores, and products) on PostgreSQL 17.12 using a non-superuser `delegate` role with `FORCE ROW LEVEL SECURITY` enabled. Every query returns the first 20 products sorted by `(price, id)` and verifies exact equality against ground truth.

| Caller | Visible Rows | AmbitDB GiST + RLS (ms) | Plain Postgres RLS (ms) | Paper 2 PG16 Projections (ms) |
| --- | ---: | ---: | ---: | ---: |
| Administrator | 1,000,000 | **1.03** | 0.71 | 14.0 |
| Region manager | 2,000 | **0.80** | 170.70 | 18.6 |
| Store manager | 100 | **0.95** | 3,711.59 | 22.6 |
| 100 stores | 10,000 | **1.34** | 38.65 | 21.8 |
| 10,000 single products | 10,000 | **60.72** | 86.84 | 390.2 |
| Far end (`chain:50`) | 20,000 | **0.85** | 19,339.11 | 16.4 |
| Scoped DB role (`store:5000`) | 100 | **1.11** | 3,613.22 | — |

The GiST price index takes **193.8 MB** on disk (compared to 706 MB for a 6-million-row ancestor projection table), inserting one product with automatic resource allocation takes **2.99 ms**, and moving `region:123` (2,000 products) to another chain takes **480.64 ms** with immediate visibility through the index. Run `./benchmarks/run.sh` to reproduce all measurements and the 1-to-500 store RQ3 sweep.

## Repository layout

- `pg_ambit/` contains the PostgreSQL 17 C extension, SQL install script (`pg_ambit--1.0.sql`), and SQL/shell test suite (`pg_ambit/tests/run_tests.sh`).
- `sdks/dotnet/AmbitDb.EntityFrameworkCore/` contains a thin .NET 10 EF Core package providing `UseAmbitDb(...)` interceptors, `ToAmbitPageAsync(...)` keyset GiST pagination, and `AmbitDbAdmin` catalog helpers. Packages publish to GitHub Packages (`https://nuget.pkg.github.com/ross-slaney/index.json`).
- `examples/retail-dotnet/` contains a .NET 10 Minimal API (`Retail.Api`) and MSTest 4 security test suite (`Retail.Tests`) covering the 6-level retail hierarchy.
- `examples/fastapi-react/` contains a Python FastAPI and React example using plain `psycopg` (psycopg3) with no custom Python SDK.
- `examples/todo-react/` (standalone mirror: [`ross-slaney/ambitdb-postgrest-todo`](https://github.com/ross-slaney/ambitdb-postgrest-todo)) contains a zero-backend React + stock PostgREST + OIDC (`oidc-client-ts`) to-do app organized strictly by the `org → list → item` resource tree in `ambit.resources` with zero shadow org/tenant tables and zero `tenant_id` columns.
- `benchmarks/` contains the 1,000,000-product benchmark script (`run.sh`, `benchmark.py`) and recorded results (`RESULTS.md`, `results.json`).

## Running all tests

```bash
# 1. Build image and run pg_ambit C extension tests
docker build -t ambitdb:dev .
AMBIT_IMAGE=ambitdb:dev bash pg_ambit/tests/run_tests.sh

# 2. Start a local container for SDK and example suites
docker run -d --name ambitdb-test -e POSTGRES_HOST_AUTH_METHOD=trust -p 5432:5432 ambitdb:dev

# 3. Run .NET 10 Retail security tests
dotnet test --project examples/retail-dotnet/Retail.Tests/Retail.Tests.csproj

# 4. Run FastAPI pytest integration tests
cd examples/fastapi-react/backend && pytest -v

# 5. Run PostgREST + OIDC E2E security suite
cd examples/todo-react && npm ci && npm run build && AMBIT_IMAGE=ambitdb:dev npm run test:e2e
```

## License

Copyright © 2026 **Genius Technology, Inc.**

- **AmbitDB Server & `pg_ambit` C Extension (`pg_ambit/`, `docker/`, `Dockerfile`, `benchmarks/`):** Dual-licensed under the **GNU Affero General Public License v3.0 (`AGPL-3.0-only`)** (see [LICENSE](LICENSE)) or a separate **Commercial License** from Genius Technology, Inc.
- **Client SDKs & Examples (`sdks/`, `examples/`):** Licensed under the **Apache License, Version 2.0** (see [sdks/LICENSE](sdks/LICENSE) and [examples/LICENSE](examples/LICENSE)).

### Commercial & Enterprise Licensing

If you wish to use AmbitDB or `pg_ambit` in a proprietary production deployment, hosted service, or commercial product without the copyleft obligations of the GNU AGPL-3.0, commercial and enterprise licenses are available from **Genius Technology, Inc.** Please contact `me@rossslaney.com` for commercial licensing inquiries.
