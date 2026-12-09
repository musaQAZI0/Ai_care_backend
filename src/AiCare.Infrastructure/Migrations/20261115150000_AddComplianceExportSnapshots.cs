using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace AiCare.Infrastructure.Migrations;
[DbContext(typeof(CareDbContext))]
[Migration("20261115150000_AddComplianceExportSnapshots")]
public sealed class AddComplianceExportSnapshots:Migration
{
    protected override void Up(MigrationBuilder m)=>m.Sql("""
        create table compliance_export_snapshots(
          id uuid primary key,organization_id uuid not null,branch_id uuid null,format text not null check(format in ('csv','zip')),
          filters jsonb not null,manifest jsonb not null,sha256 char(64) not null,content bytea not null check(octet_length(content) between 1 and 10485760),
          generated_by uuid not null,generated_at timestamptz not null default now());
        create index ix_compliance_export_scope on compliance_export_snapshots(organization_id,branch_id,generated_at);
        create function guard_compliance_export_snapshot() returns trigger language plpgsql as $$begin
          raise exception 'Compliance export evidence is immutable' using errcode='23514';
        end $$;
        create trigger compliance_export_snapshot_history before update or delete on compliance_export_snapshots for each row execute function guard_compliance_export_snapshot();
        """);
    protected override void Down(MigrationBuilder m)=>throw new NotSupportedException("Retain compliance export scope, hashes, manifests and source snapshots.");
}
