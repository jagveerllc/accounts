using Accounts.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Accounts.Infrastructure.Migrations;

/// <summary>Like the existing payment ledger, these PostgreSQL tables live outside the EF entity model.</summary>
[DbContext(typeof(AccountsDbContext))]
[Migration("20261229100100_CreatorListings")]
public sealed class CreatorListings : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            -- Both the sale and the tip for one work must always identify the same beneficiary.
            CREATE TABLE market_resources (
                product text NOT NULL, resource text NOT NULL, owner_id text NOT NULL,
                workspace_id text NOT NULL, artifact_type text NOT NULL,
                PRIMARY KEY (product,resource),
                UNIQUE (product,resource,owner_id,workspace_id,artifact_type));

            CREATE TABLE market_listings (
                id uuid PRIMARY KEY, product text NOT NULL, resource text NOT NULL, owner_id text NOT NULL,
                workspace_id text NOT NULL, artifact_type text NOT NULL, version text NOT NULL,
                kind text NOT NULL CHECK (kind IN ('sale','tip')), revision integer NOT NULL CHECK (revision>0),
                state text NOT NULL CHECK (state IN ('pending','approved','active','paused','rejected','suspended')),
                reason text, created_at timestamptz NOT NULL DEFAULT now(), updated_at timestamptz NOT NULL DEFAULT now(),
                UNIQUE (product,resource,kind),
                FOREIGN KEY (product,resource,owner_id,workspace_id,artifact_type)
                  REFERENCES market_resources(product,resource,owner_id,workspace_id,artifact_type));
            CREATE INDEX market_listing_owner ON market_listings(owner_id,updated_at DESC);
            CREATE INDEX market_listing_review ON market_listings(state,updated_at);

            CREATE TABLE market_revisions (
                listing uuid NOT NULL REFERENCES market_listings(id), revision integer NOT NULL CHECK (revision>0),
                label text NOT NULL, amount bigint NOT NULL CHECK (amount>0), evidence jsonb NOT NULL,
                created_at timestamptz NOT NULL DEFAULT now(), PRIMARY KEY (listing,revision));
            ALTER TABLE market_listings ADD CONSTRAINT market_current_revision
                FOREIGN KEY (id,revision) REFERENCES market_revisions(listing,revision) DEFERRABLE INITIALLY DEFERRED;

            CREATE TABLE market_quotes (
                subject text NOT NULL, listing uuid NOT NULL, revision integer NOT NULL, policy_revision integer NOT NULL,
                expires_at timestamptz NOT NULL, PRIMARY KEY(subject,listing),
                FOREIGN KEY (listing,revision) REFERENCES market_revisions(listing,revision));
            CREATE UNIQUE INDEX market_withdrawal_receipts ON market_audit(reference) WHERE action='creator-withdrawal';
            CREATE INDEX market_quote_expiry ON market_quotes(expires_at);
            CREATE INDEX market_quote_listing ON market_quotes(listing);
            CREATE INDEX market_journal_state ON market_journal(charge) WHERE reference LIKE 'state:%';
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DO $$ BEGIN
                IF EXISTS (SELECT FROM market_resources) THEN
                    RAISE EXCEPTION 'Retain creator resource bindings and listing history';
                END IF;
            END $$;
            DROP INDEX market_withdrawal_receipts;
            DROP INDEX market_journal_state;
            DROP TABLE market_quotes,market_revisions,market_listings,market_resources;
            """);
    }
}
