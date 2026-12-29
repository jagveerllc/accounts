# Accounts and Administration integration tests

Check out matching revisions of `accounts` and `administration` as sibling directories. With .NET 10 and
the package source used for the Accounts backend, run this project explicitly from the Accounts root.
It sits outside the normal backend solution.

```sh
dotnet test test/administration/AccountsAdministrationInterop.csproj -c Release
```

Both APIs run in process with synthetic users, test JWTs and fresh service credentials. The tests exercise
profile report retries, rejection of a changed replay, enforcement and acknowledgement of a restriction,
and the private deletion receipt before and after the issuer worker runs. The identity provider is simulated.
The mail check remains outstanding and the privacy case stays open. Another test sends signed
requests from the Administration provider client to Accounts. A reviewer who lacks the underlying
operation in Administration cannot approve it, even when Accounts grants both permissions.

By default each API uses in-memory SQLite. For a PostgreSQL rehearsal, set `ACCOUNTS_TEST_POSTGRES` to a
local test server connection with permission to create temporary databases. Set `ADMINISTRATION_TEST_POSTGRES`
to a disposable database. Administration applies migrations and retains synthetic rows there. Each run
uses unique queues. Use only isolated test services.
