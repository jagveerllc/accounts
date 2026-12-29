using Accounts.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Accounts.Infrastructure.Migrations;

[DbContext(typeof(AccountsDbContext))]
[Migration("20261229100000_SellerApplications")]
public sealed class SellerApplications : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE market_seller_applications (
            account_id text PRIMARY KEY, status text NOT NULL CHECK (status IN ('pending','approved','declined','suspended')),
            terms text NOT NULL, terms_url text NOT NULL, country text NOT NULL CHECK (country='US'),
            description text NOT NULL CHECK (length(description) BETWEEN 10 AND 1000),
            revision integer NOT NULL CHECK (revision > 0), reason text,
            submitted_at timestamptz NOT NULL DEFAULT now(), updated_at timestamptz NOT NULL DEFAULT now()
        );
        CREATE INDEX market_application_queue ON market_seller_applications(status,updated_at,account_id);
        CREATE TABLE market_seller_consents (
            account_id text NOT NULL, revision integer NOT NULL, terms text NOT NULL, terms_url text NOT NULL,
            policy jsonb NOT NULL, accepted_at timestamptz NOT NULL DEFAULT now(), country text NOT NULL CHECK(country='US'),
            adult boolean NOT NULL CHECK(adult), owns_rights boolean NOT NULL CHECK(owns_rights),
            accepts_terms boolean NOT NULL CHECK(accepts_terms), PRIMARY KEY(account_id,revision)
        );
        CREATE TABLE market_creator_policy (
            singleton boolean PRIMARY KEY DEFAULT true CHECK(singleton),
            revision int NOT NULL CHECK(revision>0), basis_points int NOT NULL CHECK(basis_points BETWEEN 0 AND 5000),
            minimum_cents bigint NOT NULL CHECK(minimum_cents BETWEEN 50 AND 999999),
            maximum_cents bigint NOT NULL CHECK(maximum_cents BETWEEN minimum_cents AND 999999),
            payout_cents bigint NOT NULL CHECK(payout_cents BETWEEN 0 AND 1000000),
            hold_days int NOT NULL CHECK(hold_days BETWEEN 0 AND 90),
            refund_days int NOT NULL CHECK(refund_days BETWEEN 0 AND hold_days)
        );
        INSERT INTO market_creator_policy VALUES (true,1,1000,99,19999,2500,14,14);
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE market_seller_consents, market_seller_applications, market_creator_policy;
        """);
}
