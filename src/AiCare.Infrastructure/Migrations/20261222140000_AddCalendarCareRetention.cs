using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AiCare.Infrastructure.Migrations;

[DbContext(typeof(CareDbContext)), Migration("20261222140000_AddCalendarCareRetention")]
public sealed class AddCalendarCareRetention : Migration
{
    protected override void Up(MigrationBuilder m) => m.Sql("""
        alter table "RetentionPolicies" add column "CalendarYears" integer null;
        alter table "RetentionPolicies" add column "StartEvent" text null;
        alter table "RetentionPolicies" add column "ApprovalReference" text null;
        alter table "RetentionPolicies" add constraint retention_calendar_shape check (
          ("CalendarYears" is null and "StartEvent" is null and "ApprovalReference" is null) or
          ("CalendarYears" is not null and "StartEvent" is not null and "ApprovalReference" is not null
           and "CalendarYears" between 1 and 100 and "StartEvent"='CareClosure'
           and length(trim("ApprovalReference"))>0 and "DispositionAction"='Review'));
        """);
    protected override void Down(MigrationBuilder m) => throw new NotSupportedException("Retain policy approval history; use a reviewed forward migration.");
}
