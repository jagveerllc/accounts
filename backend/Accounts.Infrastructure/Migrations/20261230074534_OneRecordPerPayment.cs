using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Accounts.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class OneRecordPerPayment : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "Value",
                table: "StaffDecisions",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(255)",
                oldMaxLength: 255,
                oldNullable: true);

            // A payment that waits is a record of its own. Only the buyer opens a question about their order.
            migrationBuilder.Sql("""
                ALTER TABLE market_payments ADD COLUMN dispute_due timestamptz;
                DROP TRIGGER market_payment_case ON market_payments;
                DROP FUNCTION market_payment_support();
                -- With the whole payment back there is nothing left to answer. The buyer can still disagree once.
                CREATE OR REPLACE FUNCTION market_refund_answered() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                  UPDATE market_support_cases SET status=CASE WHEN appealed_at IS NULL THEN 'resolved' ELSE 'final' END,due_at=NULL,
                      updated_at=now(),revision=revision+1,response='Your payment was refunded in full.'
                    WHERE order_id=NEW.order_id AND due_at IS NOT NULL
                      AND NOT EXISTS (SELECT FROM market_payments p WHERE p.order_id=NEW.order_id
                        AND (p.refunded<p.gross OR p.pending OR p.review OR p.hold IS NOT NULL));
                  RETURN NEW;
                END $$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The version before works without the trigger that opened a case for every refund and dispute.
            migrationBuilder.Sql("ALTER TABLE market_payments DROP COLUMN dispute_due;");
            migrationBuilder.AlterColumn<string>(
                name: "Value",
                table: "StaffDecisions",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(500)",
                oldMaxLength: 500,
                oldNullable: true);
        }
    }
}
