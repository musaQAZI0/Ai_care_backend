using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AiCare.Infrastructure.Migrations;

[DbContext(typeof(CareDbContext))]
[Migration("20261222150000_AddIntegrationPreferences")]
public sealed class AddIntegrationPreferences : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        create table integration_preferences (
            organization_id uuid primary key,
            accounting_product varchar(30) not null,
            accounting_other varchar(100) not null,
            accounting_version varchar(100) not null,
            payroll_product varchar(100) not null,
            backup_provider varchar(30) not null,
            backup_destination varchar(100) not null,
            backup_region varchar(100) not null,
            revision integer not null check (revision > 0),
            updated_at timestamptz not null default now()
        );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Preserve customer integration preferences during application rollback.");
}
