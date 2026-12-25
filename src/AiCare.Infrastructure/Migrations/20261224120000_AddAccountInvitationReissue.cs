using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AiCare.Infrastructure.Migrations;

[DbContext(typeof(CareDbContext))]
[Migration("20261224120000_AddAccountInvitationReissue")]
public sealed class AddAccountInvitationReissue : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        create table account_invitation_reissues(
          request_id uuid primary key,organization_id uuid not null,actor_id uuid not null,
          source_id uuid not null unique references account_invitations(id),
          replacement_id uuid not null unique references account_invitations(id),
          user_id uuid not null,expires_at timestamptz not null,
          reconciliation text not null check(reconciliation='ProviderReconciled'),
          created_at timestamptz not null default now());
        create function reject_invitation_reissue_mutation() returns trigger language plpgsql as $$
        begin raise exception 'Invitation reissue evidence is immutable'; end; $$;
        create trigger immutable_invitation_reissue before update or delete or truncate on account_invitation_reissues
          for each statement execute function reject_invitation_reissue_mutation();
        """);
    // Preserve durable replay identity and audit on code rollback.
    protected override void Down(MigrationBuilder migrationBuilder) { }
}
