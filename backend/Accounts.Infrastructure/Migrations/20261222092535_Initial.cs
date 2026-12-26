using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Accounts.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AccountDeletions",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false),
                    AccountId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Sub = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    DeletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    IdentityDeletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    IdentityAttempts = table.Column<int>(type: "integer", nullable: false),
                    IdentityNextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    IdentityError = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccountDeletions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Accounts",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Sub = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Email = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: false),
                    EmailNormalized = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: false),
                    EmailVerified = table.Column<bool>(type: "boolean", nullable: false),
                    Name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Username = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastSeenAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastSignInAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ClaimSyncedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ClaimSyncAttemptedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ClaimSyncError = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    DeletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Accounts", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "BillingCustomerUpdates",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    WorkspaceId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Field = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    From = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    AccountId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    EnqueuedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    LastError = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BillingCustomerUpdates", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ClaimSyncRequests",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    AccountId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    EnqueuedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    LastError = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClaimSyncRequests", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CreditGrants",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    WorkspaceId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    AmountMicros = table.Column<long>(type: "bigint", nullable: false),
                    Reason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    GrantedByAccountId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    SourceReference = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CreditGrants", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DuplicateSubscriptions",
                columns: table => new
                {
                    SubscriptionId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    WorkspaceId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    DetectedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Reason = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RefundedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Refunded = table.Column<bool>(type: "boolean", nullable: false),
                    CanceledAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastError = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DuplicateSubscriptions", x => x.SubscriptionId);
                });

            migrationBuilder.CreateTable(
                name: "IdentityEventCursors",
                columns: table => new
                {
                    Source = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    LastEventTime = table.Column<long>(type: "bigint", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IdentityEventCursors", x => x.Source);
                });

            migrationBuilder.CreateTable(
                name: "IdentityProvisioningRetries",
                columns: table => new
                {
                    Sub = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    FirstFailedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastError = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IdentityProvisioningRetries", x => x.Sub);
                });

            migrationBuilder.CreateTable(
                name: "MeterEventReports",
                columns: table => new
                {
                    Identifier = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    WorkspaceId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    PeriodStart = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Cents = table.Column<long>(type: "bigint", nullable: false),
                    Timestamp = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ReportedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AbandonedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastError = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MeterEventReports", x => x.Identifier);
                });

            migrationBuilder.CreateTable(
                name: "NotificationEmails",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    AccountId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Address = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: true),
                    WorkspaceId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    ActorAccountId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    SubjectAccountId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    FromRole = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    ToRole = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    Product = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: true),
                    IdempotencyKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Content = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    SentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastError = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    DroppedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NotificationEmails", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "OnDemandPeriods",
                columns: table => new
                {
                    WorkspaceId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    PeriodStart = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PeriodEnd = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    BilledMicros = table.Column<long>(type: "bigint", nullable: false),
                    QueuedCents = table.Column<long>(type: "bigint", nullable: false),
                    ReconciledAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    MeterCents = table.Column<long>(type: "bigint", nullable: true),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OnDemandPeriods", x => new { x.WorkspaceId, x.PeriodStart });
                });

            migrationBuilder.CreateTable(
                name: "OperatorDecisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Target = table.Column<string>(type: "text", nullable: false),
                    Scope = table.Column<string>(type: "text", nullable: false),
                    Action = table.Column<string>(type: "text", nullable: false),
                    Actor = table.Column<string>(type: "text", nullable: false),
                    Reason = table.Column<string>(type: "text", nullable: false),
                    Profile = table.Column<string>(type: "text", nullable: true),
                    Override = table.Column<bool>(type: "boolean", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReplacedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SettledAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OperatorDecisions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ProcessedStripeEvents",
                columns: table => new
                {
                    EventId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Type = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    ProcessedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Outcome = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProcessedStripeEvents", x => x.EventId);
                });

            migrationBuilder.CreateTable(
                name: "ServingLossEvents",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false),
                    SourceKey = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    Product = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    WorkspaceId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    EffectiveAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ServingLossEvents", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SystemStates",
                columns: table => new
                {
                    Key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Value = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SystemStates", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "UsageDailyRollups",
                columns: table => new
                {
                    WorkspaceId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    PeriodStart = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Day = table.Column<DateOnly>(type: "date", nullable: false),
                    Product = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Meter = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    AccountId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    AmountMicros = table.Column<long>(type: "bigint", nullable: false),
                    Quantity = table.Column<decimal>(type: "numeric(38,9)", precision: 38, scale: 9, nullable: false),
                    RecordCount = table.Column<long>(type: "bigint", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UsageDailyRollups", x => new { x.WorkspaceId, x.PeriodStart, x.Day, x.Product, x.Meter, x.AccountId });
                });

            migrationBuilder.CreateTable(
                name: "UsageRecords",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    WorkspaceId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Product = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    ClientId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    AccountId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Meter = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Quantity = table.Column<decimal>(type: "numeric(28,9)", precision: 28, scale: 9, nullable: false),
                    AmountMicros = table.Column<long>(type: "bigint", nullable: false),
                    IncludedMicros = table.Column<long>(type: "bigint", nullable: false),
                    CreditMicros = table.Column<long>(type: "bigint", nullable: false),
                    OnDemandMicros = table.Column<long>(type: "bigint", nullable: false),
                    OnDemandBilledMicros = table.Column<long>(type: "bigint", nullable: false),
                    PeriodStart = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ReservationId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    IdempotencyKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UsageRecords", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "UsageReservations",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    WorkspaceId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Product = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    ClientId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    AccountId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Meter = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Quantity = table.Column<decimal>(type: "numeric(28,9)", precision: 28, scale: 9, nullable: false),
                    HoldMicros = table.Column<long>(type: "bigint", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CommittedQuantity = table.Column<decimal>(type: "numeric(28,9)", precision: 28, scale: 9, nullable: true),
                    ChargedMicros = table.Column<long>(type: "bigint", nullable: true),
                    UsageRecordId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UsageReservations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Workspaces",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Slug = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    Kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DeletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    ClaimRevision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Workspaces", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "NotificationPreferences",
                columns: table => new
                {
                    AccountId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Activity = table.Column<bool>(type: "boolean", nullable: false),
                    Digest = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    UnsubscribeToken = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    IncludedUsageAlerts = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    SpendLimitAlerts = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NotificationPreferences", x => x.AccountId);
                    table.ForeignKey(
                        name: "FK_NotificationPreferences_Accounts_AccountId",
                        column: x => x.AccountId,
                        principalTable: "Accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AllowedEmailDomains",
                columns: table => new
                {
                    WorkspaceId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Domain = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: false),
                    AddedByAccountId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AllowedEmailDomains", x => new { x.WorkspaceId, x.Domain });
                    table.ForeignKey(
                        name: "FK_AllowedEmailDomains_Workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "Workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Invitations",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    WorkspaceId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Email = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: false),
                    EmailNormalized = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: false),
                    Role = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    InvitedByAccountId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    AcceptedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AcceptedByAccountId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    RevokedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastSentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Invitations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Invitations_Workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "Workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "InviteLinks",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    WorkspaceId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Role = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedByAccountId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    MaxUses = table.Column<int>(type: "integer", nullable: false),
                    UseCount = table.Column<int>(type: "integer", nullable: false),
                    LastUsedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RevokedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RenewedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InviteLinks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_InviteLinks_Workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "Workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ReportCases",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Product = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ItemId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    AuthorWorkspaceId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Version = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Url = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    Title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Text = table.Column<string>(type: "character varying(10000)", maxLength: 10000, nullable: true),
                    Context = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Hidden = table.Column<bool>(type: "boolean", nullable: false),
                    OpenedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ClosedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReportCases", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReportCases_Workspaces_AuthorWorkspaceId",
                        column: x => x.AuthorWorkspaceId,
                        principalTable: "Workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "UsageAlerts",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    WorkspaceId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    PeriodStart = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PeriodEnd = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Threshold = table.Column<int>(type: "integer", nullable: false),
                    UsedMicros = table.Column<long>(type: "bigint", nullable: false),
                    LimitMicros = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    SentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Recipients = table.Column<int>(type: "integer", nullable: false),
                    LastError = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    DroppedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UsageAlerts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_UsageAlerts_Workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "Workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "WorkspaceActivity",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    WorkspaceId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    At = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Action = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ActorAccountId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    ActorProduct = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    TargetAccountId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Subject = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    Product = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    From = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    To = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkspaceActivity", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WorkspaceActivity_Workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "Workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "WorkspaceAgents",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    WorkspaceId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Product = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    AgentRef = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Role = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    CreatedBySub = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkspaceAgents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WorkspaceAgents_Workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "Workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "WorkspaceBillings",
                columns: table => new
                {
                    WorkspaceId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    StripeCustomerId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    StripeSubscriptionId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    Status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    Interval = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    Items = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    OnDemandItemId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    CurrentPeriodStart = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CurrentPeriodEnd = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CancelAtPeriodEnd = table.Column<bool>(type: "boolean", nullable: false),
                    PastDueSince = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PendingItems = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    PendingRequestedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PendingEffectiveAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PendingRequestedBy = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    RetainedItems = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    RetainedUntil = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RetainedPeriodStart = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CheckoutSessionId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    CheckoutSessionUrl = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    CheckoutKey = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    CheckoutExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PaidThrough = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RefundedPeriodStart = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RefundedPeriodEnd = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EndedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    OnDemandEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    SpendLimitMicros = table.Column<long>(type: "bigint", nullable: false),
                    SyncedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NextEntitlementChangeAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CustomerDeletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CustomerCheckAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkspaceBillings", x => x.WorkspaceId);
                    table.ForeignKey(
                        name: "FK_WorkspaceBillings_Workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "Workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "WorkspaceLedgers",
                columns: table => new
                {
                    WorkspaceId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    PeriodStart = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    IncludedUsedMicros = table.Column<long>(type: "bigint", nullable: false),
                    IncludedGrantedMicros = table.Column<long>(type: "bigint", nullable: false),
                    IncludedPlanMicros = table.Column<long>(type: "bigint", nullable: false),
                    IncludedGrantSet = table.Column<bool>(type: "boolean", nullable: false),
                    IncludedCapMicros = table.Column<long>(type: "bigint", nullable: true),
                    PeriodEnd = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreditMicros = table.Column<long>(type: "bigint", nullable: false),
                    ReservedMicros = table.Column<long>(type: "bigint", nullable: false),
                    OnDemandUsedMicros = table.Column<long>(type: "bigint", nullable: false),
                    OnDemandBilledMicros = table.Column<long>(type: "bigint", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkspaceLedgers", x => x.WorkspaceId);
                    table.ForeignKey(
                        name: "FK_WorkspaceLedgers_Workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "Workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "WorkspaceMembers",
                columns: table => new
                {
                    WorkspaceId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    AccountId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Role = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    JoinedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkspaceMembers", x => new { x.WorkspaceId, x.AccountId });
                    table.ForeignKey(
                        name: "FK_WorkspaceMembers_Accounts_AccountId",
                        column: x => x.AccountId,
                        principalTable: "Accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_WorkspaceMembers_Workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "Workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ReportDecisions",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    CaseId = table.Column<string>(type: "character varying(32)", nullable: false),
                    Hidden = table.Column<bool>(type: "boolean", nullable: false),
                    Reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    ModeratorAccountId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Version = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    DecidedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReportDecisions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReportDecisions_ReportCases_CaseId",
                        column: x => x.CaseId,
                        principalTable: "ReportCases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ReportImages",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    CaseId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Type = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Data = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReportImages", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReportImages_ReportCases_CaseId",
                        column: x => x.CaseId,
                        principalTable: "ReportCases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Reports",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CaseId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ReporterAccountId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Product = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Category = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Version = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DecidedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Reports", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Reports_Accounts_ReporterAccountId",
                        column: x => x.ReporterAccountId,
                        principalTable: "Accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_Reports_ReportCases_CaseId",
                        column: x => x.CaseId,
                        principalTable: "ReportCases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ServingDeadlines",
                columns: table => new
                {
                    InstanceId = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    WorkspaceId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Deadline = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ServingDeadlines", x => new { x.InstanceId, x.WorkspaceId });
                    table.ForeignKey(
                        name: "FK_ServingDeadlines_WorkspaceBillings_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "WorkspaceBillings",
                        principalColumn: "WorkspaceId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ConnectorGrants",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ClientId = table.Column<string>(type: "text", nullable: false),
                    LoopbackPort = table.Column<int>(type: "integer", nullable: true),
                    Product = table.Column<string>(type: "text", nullable: false),
                    Resource = table.Column<string>(type: "text", nullable: false),
                    Scope = table.Column<string>(type: "text", nullable: false),
                    Challenge = table.Column<string>(type: "text", nullable: false),
                    State = table.Column<string>(type: "text", nullable: true),
                    TicketHash = table.Column<string>(type: "text", nullable: true),
                    AccountId = table.Column<string>(type: "character varying(32)", nullable: true),
                    WorkspaceId = table.Column<string>(type: "character varying(32)", nullable: true),
                    CodeHash = table.Column<string>(type: "text", nullable: true),
                    AccessHash = table.Column<string>(type: "text", nullable: true),
                    AccessExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ConnectorGrants", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ConnectorGrants_WorkspaceMembers_WorkspaceId_AccountId",
                        columns: x => new { x.WorkspaceId, x.AccountId },
                        principalTable: "WorkspaceMembers",
                        principalColumns: new[] { "WorkspaceId", "AccountId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ReportAppeals",
                columns: table => new
                {
                    DecisionId = table.Column<long>(type: "bigint", nullable: false),
                    AccountId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Text = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReportAppeals", x => x.DecisionId);
                    table.ForeignKey(
                        name: "FK_ReportAppeals_ReportDecisions_DecisionId",
                        column: x => x.DecisionId,
                        principalTable: "ReportDecisions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ConnectorRefreshes",
                columns: table => new
                {
                    Hash = table.Column<string>(type: "text", nullable: false),
                    GrantId = table.Column<string>(type: "character varying(32)", nullable: false),
                    Spent = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ConnectorRefreshes", x => x.Hash);
                    table.ForeignKey(
                        name: "FK_ConnectorRefreshes_ConnectorGrants_GrantId",
                        column: x => x.GrantId,
                        principalTable: "ConnectorGrants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AccountDeletions_AccountId",
                table: "AccountDeletions",
                column: "AccountId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AccountDeletions_IdentityNextAttemptAt",
                table: "AccountDeletions",
                column: "IdentityNextAttemptAt",
                filter: "\"IdentityDeletedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Accounts_EmailNormalized",
                table: "Accounts",
                column: "EmailNormalized");

            migrationBuilder.CreateIndex(
                name: "IX_Accounts_Sub",
                table: "Accounts",
                column: "Sub",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AllowedEmailDomains_Domain",
                table: "AllowedEmailDomains",
                column: "Domain");

            migrationBuilder.CreateIndex(
                name: "IX_BillingCustomerUpdates_NextAttemptAt",
                table: "BillingCustomerUpdates",
                column: "NextAttemptAt");

            migrationBuilder.CreateIndex(
                name: "IX_BillingCustomerUpdates_WorkspaceId",
                table: "BillingCustomerUpdates",
                column: "WorkspaceId");

            migrationBuilder.CreateIndex(
                name: "IX_ClaimSyncRequests_AccountId",
                table: "ClaimSyncRequests",
                column: "AccountId");

            migrationBuilder.CreateIndex(
                name: "IX_ClaimSyncRequests_NextAttemptAt",
                table: "ClaimSyncRequests",
                column: "NextAttemptAt");

            migrationBuilder.CreateIndex(
                name: "IX_ConnectorGrants_AccessHash",
                table: "ConnectorGrants",
                column: "AccessHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ConnectorGrants_AccountId",
                table: "ConnectorGrants",
                column: "AccountId");

            migrationBuilder.CreateIndex(
                name: "IX_ConnectorGrants_CodeHash",
                table: "ConnectorGrants",
                column: "CodeHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ConnectorGrants_ExpiresAt",
                table: "ConnectorGrants",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_ConnectorGrants_TicketHash",
                table: "ConnectorGrants",
                column: "TicketHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ConnectorGrants_WorkspaceId_AccountId",
                table: "ConnectorGrants",
                columns: new[] { "WorkspaceId", "AccountId" });

            migrationBuilder.CreateIndex(
                name: "IX_ConnectorRefreshes_GrantId",
                table: "ConnectorRefreshes",
                column: "GrantId");

            migrationBuilder.CreateIndex(
                name: "IX_CreditGrants_SourceReference",
                table: "CreditGrants",
                column: "SourceReference",
                unique: true,
                filter: "\"SourceReference\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_CreditGrants_WorkspaceId",
                table: "CreditGrants",
                column: "WorkspaceId");

            migrationBuilder.CreateIndex(
                name: "IX_DuplicateSubscriptions_NextAttemptAt",
                table: "DuplicateSubscriptions",
                column: "NextAttemptAt");

            migrationBuilder.CreateIndex(
                name: "IX_DuplicateSubscriptions_WorkspaceId",
                table: "DuplicateSubscriptions",
                column: "WorkspaceId");

            migrationBuilder.CreateIndex(
                name: "IX_Invitations_TokenHash",
                table: "Invitations",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Invitations_WorkspaceId_EmailNormalized",
                table: "Invitations",
                columns: new[] { "WorkspaceId", "EmailNormalized" });

            migrationBuilder.CreateIndex(
                name: "IX_InviteLinks_TokenHash",
                table: "InviteLinks",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_InviteLinks_WorkspaceId_CreatedAt",
                table: "InviteLinks",
                columns: new[] { "WorkspaceId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_MeterEventReports_ReportedAt_NextAttemptAt",
                table: "MeterEventReports",
                columns: new[] { "ReportedAt", "NextAttemptAt" });

            migrationBuilder.CreateIndex(
                name: "IX_MeterEventReports_WorkspaceId_PeriodStart",
                table: "MeterEventReports",
                columns: new[] { "WorkspaceId", "PeriodStart" });

            migrationBuilder.CreateIndex(
                name: "IX_NotificationEmails_CreatedAt",
                table: "NotificationEmails",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_NotificationEmails_NextAttemptAt",
                table: "NotificationEmails",
                column: "NextAttemptAt",
                filter: "\"SentAt\" IS NULL AND \"DroppedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_NotificationEmails_Product_IdempotencyKey",
                table: "NotificationEmails",
                columns: new[] { "Product", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_NotificationPreferences_Digest",
                table: "NotificationPreferences",
                column: "Digest");

            migrationBuilder.CreateIndex(
                name: "IX_NotificationPreferences_UnsubscribeToken",
                table: "NotificationPreferences",
                column: "UnsubscribeToken",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OnDemandPeriods_ReconciledAt",
                table: "OnDemandPeriods",
                column: "ReconciledAt");

            migrationBuilder.CreateIndex(
                name: "IX_OperatorDecisions_Scope_Target_Revision",
                table: "OperatorDecisions",
                columns: new[] { "Scope", "Target", "Revision" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OperatorDecisions_SettledAt_ExpiresAt",
                table: "OperatorDecisions",
                columns: new[] { "SettledAt", "ExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_OperatorDecisions_Target_ReplacedAt",
                table: "OperatorDecisions",
                columns: new[] { "Target", "ReplacedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ProcessedStripeEvents_ProcessedAt",
                table: "ProcessedStripeEvents",
                column: "ProcessedAt");

            migrationBuilder.CreateIndex(
                name: "IX_ReportCases_AuthorWorkspaceId",
                table: "ReportCases",
                column: "AuthorWorkspaceId");

            migrationBuilder.CreateIndex(
                name: "IX_ReportCases_ClosedAt_Id",
                table: "ReportCases",
                columns: new[] { "ClosedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_ReportCases_OpenedAt_Id",
                table: "ReportCases",
                columns: new[] { "OpenedAt", "Id" },
                filter: "\"State\" <> 'Closed'");

            migrationBuilder.CreateIndex(
                name: "IX_ReportCases_Product_Kind_ItemId",
                table: "ReportCases",
                columns: new[] { "Product", "Kind", "ItemId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReportDecisions_CaseId",
                table: "ReportDecisions",
                column: "CaseId");

            migrationBuilder.CreateIndex(
                name: "IX_ReportImages_CaseId",
                table: "ReportImages",
                column: "CaseId");

            migrationBuilder.CreateIndex(
                name: "IX_Reports_CaseId_ReporterAccountId",
                table: "Reports",
                columns: new[] { "CaseId", "ReporterAccountId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Reports_ReporterAccountId_CreatedAt",
                table: "Reports",
                columns: new[] { "ReporterAccountId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ServingDeadlines_InstanceId_Deadline_WorkspaceId",
                table: "ServingDeadlines",
                columns: new[] { "InstanceId", "Deadline", "WorkspaceId" });

            migrationBuilder.CreateIndex(
                name: "IX_ServingDeadlines_WorkspaceId",
                table: "ServingDeadlines",
                column: "WorkspaceId");

            migrationBuilder.CreateIndex(
                name: "IX_ServingLossEvents_Product_Id",
                table: "ServingLossEvents",
                columns: new[] { "Product", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_ServingLossEvents_SourceKey",
                table: "ServingLossEvents",
                column: "SourceKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ServingLossEvents_WorkspaceId",
                table: "ServingLossEvents",
                column: "WorkspaceId");

            migrationBuilder.CreateIndex(
                name: "IX_UsageAlerts_NextAttemptAt",
                table: "UsageAlerts",
                column: "NextAttemptAt",
                filter: "\"SentAt\" IS NULL AND \"DroppedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_UsageAlerts_WorkspaceId_PeriodStart_Kind_Threshold",
                table: "UsageAlerts",
                columns: new[] { "WorkspaceId", "PeriodStart", "Kind", "Threshold" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_UsageDailyRollups_WorkspaceId_AccountId_PeriodStart",
                table: "UsageDailyRollups",
                columns: new[] { "WorkspaceId", "AccountId", "PeriodStart" });

            migrationBuilder.CreateIndex(
                name: "IX_UsageRecords_Product_IdempotencyKey",
                table: "UsageRecords",
                columns: new[] { "Product", "IdempotencyKey" },
                unique: true,
                filter: "\"IdempotencyKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_UsageRecords_ReservationId",
                table: "UsageRecords",
                column: "ReservationId");

            migrationBuilder.CreateIndex(
                name: "IX_UsageRecords_WorkspaceId_AccountId_PeriodStart_CreatedAt_Id",
                table: "UsageRecords",
                columns: new[] { "WorkspaceId", "AccountId", "PeriodStart", "CreatedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_UsageRecords_WorkspaceId_PeriodStart_CreatedAt_Id",
                table: "UsageRecords",
                columns: new[] { "WorkspaceId", "PeriodStart", "CreatedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_UsageReservations_Product_IdempotencyKey",
                table: "UsageReservations",
                columns: new[] { "Product", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_UsageReservations_Status_ExpiresAt",
                table: "UsageReservations",
                columns: new[] { "Status", "ExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_UsageReservations_WorkspaceId",
                table: "UsageReservations",
                column: "WorkspaceId");

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceActivity_At",
                table: "WorkspaceActivity",
                column: "At");

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceActivity_WorkspaceId_Id",
                table: "WorkspaceActivity",
                columns: new[] { "WorkspaceId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceAgents_WorkspaceId_Product_AgentRef",
                table: "WorkspaceAgents",
                columns: new[] { "WorkspaceId", "Product", "AgentRef" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceBillings_CurrentPeriodEnd",
                table: "WorkspaceBillings",
                column: "CurrentPeriodEnd");

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceBillings_NextEntitlementChangeAt",
                table: "WorkspaceBillings",
                column: "NextEntitlementChangeAt");

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceBillings_PendingEffectiveAt",
                table: "WorkspaceBillings",
                column: "PendingEffectiveAt");

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceBillings_StripeCustomerId",
                table: "WorkspaceBillings",
                column: "StripeCustomerId",
                unique: true,
                filter: "\"StripeCustomerId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceBillings_StripeSubscriptionId",
                table: "WorkspaceBillings",
                column: "StripeSubscriptionId",
                unique: true,
                filter: "\"StripeSubscriptionId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceMembers_AccountId",
                table: "WorkspaceMembers",
                column: "AccountId");

            migrationBuilder.CreateIndex(
                name: "IX_Workspaces_Slug",
                table: "Workspaces",
                column: "Slug",
                unique: true);

            // The marketplace's payment journal is SQL only: no EF change tracker and no cascades into financial history.
            migrationBuilder.Sql("""
            CREATE TABLE market_binding (
                singleton boolean PRIMARY KEY CHECK(singleton), installation text NOT NULL,
                platform text NOT NULL, live boolean NOT NULL);
            CREATE TABLE market_permits (
                subject text NOT NULL, product text NOT NULL, resource text NOT NULL, expires_at timestamptz NOT NULL,
                PRIMARY KEY(subject,product,resource));
            CREATE INDEX market_permits_expire ON market_permits(expires_at);
            CREATE TABLE market_sellers (
                owner_id text PRIMARY KEY, country text NOT NULL, stripe_id text UNIQUE,
                created_at timestamptz NOT NULL DEFAULT now(), suspended boolean NOT NULL DEFAULT false,
                payouts_due timestamptz NOT NULL DEFAULT now(), payout_cursor text);
            CREATE TABLE market_payouts (
                provider_id text PRIMARY KEY, seller text NOT NULL REFERENCES market_sellers(stripe_id),
                amount bigint NOT NULL, currency text NOT NULL, status text NOT NULL, arrival timestamptz NOT NULL,
                failure text, checked_at timestamptz NOT NULL DEFAULT now());
            CREATE INDEX market_payout_history ON market_payouts(seller,arrival DESC);
            CREATE TABLE market_orders (
                id uuid PRIMARY KEY, buyer text NOT NULL, seller text NOT NULL REFERENCES market_sellers(owner_id),
                product text NOT NULL, resource text NOT NULL, kind text NOT NULL, offer text NOT NULL,
                terms jsonb NOT NULL, session_id text UNIQUE, subscription text UNIQUE, invoice_cursor text,
                created_at timestamptz NOT NULL DEFAULT now(), closed boolean NOT NULL DEFAULT false,
                inspect_at timestamptz NOT NULL DEFAULT now()+interval '1 hour',
                CHECK (buyer <> seller), CHECK (kind IN ('sale','tip','monthly','yearly')));
            CREATE INDEX market_inspect ON market_orders(inspect_at) WHERE NOT closed;
            CREATE INDEX market_history ON market_orders(buyer,created_at DESC);
            CREATE INDEX market_sales ON market_orders(seller,created_at DESC);
            CREATE UNIQUE INDEX market_once ON market_orders(buyer,product,resource)
                WHERE NOT closed AND kind <> 'tip';
            CREATE TABLE market_inbox (
                event_id text PRIMARY KEY, order_id uuid, charge text, subscription text, invoice text,
                received_at timestamptz NOT NULL DEFAULT now(), processed_at timestamptz,
                retry_at timestamptz NOT NULL DEFAULT now(), attempts int NOT NULL DEFAULT 0, note text);
            CREATE INDEX market_pending ON market_inbox(retry_at) WHERE processed_at IS NULL;
            CREATE TABLE market_payments (
                charge text PRIMARY KEY, order_id uuid NOT NULL REFERENCES market_orders(id), currency text NOT NULL,
                gross bigint NOT NULL CHECK(gross > 0), tax bigint NOT NULL, refunded bigint NOT NULL,
                disputed bigint NOT NULL, payable bigint NOT NULL CHECK(payable BETWEEN 0 AND gross),
                paid_at timestamptz NOT NULL, valid_until timestamptz, release_at timestamptz NOT NULL,
                review boolean NOT NULL, entitled boolean NOT NULL, transferred bigint NOT NULL DEFAULT 0,
                observed_at timestamptz NOT NULL DEFAULT now(), pending boolean NOT NULL DEFAULT false,
                invoice text UNIQUE, balance_id text UNIQUE, balance_currency text, balance_amount bigint, processing_fee bigint,
                exchange_rate numeric, checked_at timestamptz NOT NULL DEFAULT now(),
                revision int NOT NULL DEFAULT 1, retry_at timestamptz NOT NULL DEFAULT now(),
                hold text CHECK (hold IN ('recovery','rounding','overlap','refused')), released boolean NOT NULL DEFAULT false,
                written_off bigint NOT NULL DEFAULT 0, review_since timestamptz);
            CREATE INDEX market_recheck ON market_payments(checked_at);
            CREATE INDEX market_due ON market_payments(retry_at, release_at) WHERE NOT review;
            CREATE INDEX market_access ON market_payments(order_id) WHERE entitled;
            CREATE TABLE market_moves (
                id uuid PRIMARY KEY, charge text NOT NULL REFERENCES market_payments(charge),
                transfer_ref text, amount bigint NOT NULL CHECK (amount <> 0),
                currency text, settlement bigint, settlement_reversed bigint NOT NULL DEFAULT 0,
                created_at timestamptz NOT NULL DEFAULT now(), provider_id text UNIQUE, reversed bigint NOT NULL DEFAULT 0,
                review boolean NOT NULL DEFAULT false, retry_at timestamptz NOT NULL DEFAULT now(),
                from_balance boolean NOT NULL DEFAULT false,
                CHECK ((amount > 0 AND transfer_ref IS NULL) OR (amount < 0 AND transfer_ref IS NOT NULL)));
            CREATE UNIQUE INDEX market_outgoing ON market_moves(charge) WHERE provider_id IS NULL;
            CREATE TABLE market_journal (
                seq bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, reference text UNIQUE NOT NULL,
                charge text NOT NULL REFERENCES market_payments(charge), currency text NOT NULL,
                cash bigint NOT NULL, seller bigint NOT NULL, operator_fee bigint NOT NULL, taxes bigint NOT NULL,
                recorded_at timestamptz NOT NULL DEFAULT now(), CHECK (cash+seller+operator_fee+taxes=0));
            CREATE TABLE market_balances (
                reference text PRIMARY KEY, charge text NOT NULL REFERENCES market_payments(charge),
                currency text NOT NULL, cash bigint NOT NULL, creator bigint NOT NULL, fees bigint NOT NULL,
                proceeds bigint NOT NULL, exchange_rate numeric, recorded_at timestamptz NOT NULL DEFAULT now(),
                CHECK (cash+creator+fees+proceeds=0));
            CREATE TABLE market_audit (
                seq bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, actor text NOT NULL, action text NOT NULL,
                reference text NOT NULL, created_at timestamptz NOT NULL DEFAULT now(), note text);
            CREATE UNIQUE INDEX market_open_requests ON market_audit(action,reference)
                WHERE action IN ('refund-request','resolve-session','reconcile-transfer');
            """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TABLE market_audit, market_balances, market_journal, market_moves, market_payments, market_inbox,
                    market_orders, market_payouts, market_sellers, market_permits, market_binding;
                """);

            migrationBuilder.DropTable(
                name: "AccountDeletions");

            migrationBuilder.DropTable(
                name: "AllowedEmailDomains");

            migrationBuilder.DropTable(
                name: "BillingCustomerUpdates");

            migrationBuilder.DropTable(
                name: "ClaimSyncRequests");

            migrationBuilder.DropTable(
                name: "ConnectorRefreshes");

            migrationBuilder.DropTable(
                name: "CreditGrants");

            migrationBuilder.DropTable(
                name: "DuplicateSubscriptions");

            migrationBuilder.DropTable(
                name: "IdentityEventCursors");

            migrationBuilder.DropTable(
                name: "IdentityProvisioningRetries");

            migrationBuilder.DropTable(
                name: "Invitations");

            migrationBuilder.DropTable(
                name: "InviteLinks");

            migrationBuilder.DropTable(
                name: "MeterEventReports");

            migrationBuilder.DropTable(
                name: "NotificationEmails");

            migrationBuilder.DropTable(
                name: "NotificationPreferences");

            migrationBuilder.DropTable(
                name: "OnDemandPeriods");

            migrationBuilder.DropTable(
                name: "OperatorDecisions");

            migrationBuilder.DropTable(
                name: "ProcessedStripeEvents");

            migrationBuilder.DropTable(
                name: "ReportAppeals");

            migrationBuilder.DropTable(
                name: "ReportImages");

            migrationBuilder.DropTable(
                name: "Reports");

            migrationBuilder.DropTable(
                name: "ServingDeadlines");

            migrationBuilder.DropTable(
                name: "ServingLossEvents");

            migrationBuilder.DropTable(
                name: "SystemStates");

            migrationBuilder.DropTable(
                name: "UsageAlerts");

            migrationBuilder.DropTable(
                name: "UsageDailyRollups");

            migrationBuilder.DropTable(
                name: "UsageRecords");

            migrationBuilder.DropTable(
                name: "UsageReservations");

            migrationBuilder.DropTable(
                name: "WorkspaceActivity");

            migrationBuilder.DropTable(
                name: "WorkspaceAgents");

            migrationBuilder.DropTable(
                name: "WorkspaceLedgers");

            migrationBuilder.DropTable(
                name: "ConnectorGrants");

            migrationBuilder.DropTable(
                name: "ReportDecisions");

            migrationBuilder.DropTable(
                name: "WorkspaceBillings");

            migrationBuilder.DropTable(
                name: "WorkspaceMembers");

            migrationBuilder.DropTable(
                name: "ReportCases");

            migrationBuilder.DropTable(
                name: "Accounts");

            migrationBuilder.DropTable(
                name: "Workspaces");
        }
    }
}
