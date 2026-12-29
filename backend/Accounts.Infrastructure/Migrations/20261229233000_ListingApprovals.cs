using Accounts.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Accounts.Infrastructure.Migrations;

/// <summary>An approved listing is on sale at once. It keeps which of its revisions a review approved, to go back on sale without another.</summary>
[DbContext(typeof(AccountsDbContext))]
[Migration("20261229233000_ListingApprovals")]
public sealed class ListingApprovals : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE market_listings ADD COLUMN approved_revision integer,
            ADD CONSTRAINT market_approved_revision FOREIGN KEY (id,approved_revision) REFERENCES market_revisions(listing,revision);
        UPDATE market_listings SET approved_revision=revision WHERE state IN ('approved','active','paused');
        UPDATE market_listings SET state='paused' WHERE state='approved';
        ALTER TABLE market_listings DROP CONSTRAINT market_listings_state_check,
            ADD CONSTRAINT market_listings_state_check CHECK (state IN ('pending','active','paused','rejected','suspended'));
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE market_listings DROP CONSTRAINT market_approved_revision, DROP COLUMN approved_revision,
            DROP CONSTRAINT market_listings_state_check,
            ADD CONSTRAINT market_listings_state_check CHECK (state IN ('pending','approved','active','paused','rejected','suspended'));
        """);
}
