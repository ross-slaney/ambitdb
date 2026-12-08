# AmbitDB Retail .NET 10 Example

This example shows a .NET 10 Minimal API (`Retail.Api`) using `AmbitDb.EntityFrameworkCore` against a 6-level retail resource hierarchy (`root -> division -> chain -> region -> store -> product`).

## How it works

1. `RetailDbContext` registers `.UseNpgsql(connectionString).UseAmbitDb(...)` with the pooled `retail_api` delegate role.
2. On autocommit reads, the interceptor opens a `READ ONLY` transaction, runs `SELECT ambit.set_principal($1)`, executes the query, and commits before returning the connection to the Npgsql pool.
3. On writes and explicit transactions, the interceptor binds `SELECT ambit.set_principal($1)` once per transaction and clears the tracking entry on commit or rollback.
4. Endpoints in `Retail.Api/Program.cs` contain plain EF Core queries without tenant `WHERE` clauses or role checks. `GET /api/products?pageSize=20` uses `ToAmbitPageAsync` to paginate through `pg_ambit`'s GiST sort index (`idx_retail_products_price`).
5. Column policies on `retail.products` allow store managers to update `price` (`products.update_price`) while rejecting `name` or `description` edits (`products.update_details`) with PostgreSQL SQLSTATE `42501`, which middleware maps to HTTP `403`.

## Running the tests

Start AmbitDB (for example `docker run -d --name ambitdb -e POSTGRES_HOST_AUTH_METHOD=trust -p 5432:5432 ambitdb:dev`) and run MSTest 4:

```bash
cd examples/retail-dotnet
dotnet test --project Retail.Tests/Retail.Tests.csproj
```

Set `AMBIT_PG_HOST` and `AMBIT_PG_PORT` if PostgreSQL listens on another host or port. Each test creates a fresh database from `ambit_template`, seeds the hierarchy, runs security proofs through HTTP and SQL, and drops the database on disposal.
