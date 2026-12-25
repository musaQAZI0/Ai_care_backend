using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AiCare.Infrastructure.Migrations;
[DbContext(typeof(CareDbContext)), Migration("20261222120000_AddBrowserPush")]
public sealed class AddBrowserPush : Migration
{
    protected override void Up(MigrationBuilder m) => m.Sql("""
        create table push_devices(
          id uuid primary key,organization_id uuid not null,branch_id uuid not null references "Branches"("Id"),
          user_id uuid not null references "AppUsers"("Id"),session_id uuid not null references auth_sessions(id),
          fid_hash char(64) null unique,protected_fid bytea null,key_id varchar(40) not null,
          consent_version varchar(32) not null check(consent_version='generic-v1'),
          consented_at timestamptz not null default now(),last_seen_at timestamptz not null default now(),
          expires_at timestamptz not null default now()+interval '30 days',disabled_at timestamptz null,
          check(disabled_at is not null or (fid_hash is not null and protected_fid is not null)),
          unique(id,organization_id,user_id)
        );
        create table push_deliveries(
          id uuid primary key,device_id uuid not null,organization_id uuid not null,user_id uuid not null,
          source_id uuid not null,kind varchar(24) not null check(kind in ('Test','RotaPublished')),
          status varchar(24) not null default 'Pending' check(status in ('Pending','Processing','Retryable','Accepted','Failed','Cancelled')),
          attempt integer not null default 0 check(attempt between 0 and 5),next_attempt_at timestamptz not null default now(),
          lease_until timestamptz null,last_error varchar(40) null,created_at timestamptz not null default now(),updated_at timestamptz not null default now(),
          foreign key(device_id,organization_id,user_id) references push_devices(id,organization_id,user_id),
          unique(device_id,source_id,kind)
        );
        create index ix_push_delivery_due on push_deliveries(next_attempt_at,created_at) where status in ('Pending','Retryable','Processing');
        create table push_events(
          id uuid primary key,organization_id uuid not null,user_id uuid not null,device_id uuid not null references push_devices(id),
          delivery_id uuid null references push_deliveries(id),event_type varchar(32) not null,attempt integer not null default 0,
          created_at timestamptz not null default now()
        );
        create function guard_push_scope() returns trigger language plpgsql as $$
        begin
          if TG_OP='UPDATE' then
            if (new.id,new.organization_id,new.user_id,new.branch_id) is distinct from
              (old.id,old.organization_id,old.user_id,old.branch_id) then raise exception 'Push ownership is immutable';end if;
            if new.disabled_at is not null and new.protected_fid is null and new.fid_hash is null then return new;end if;
          end if;
          if not exists(select 1 from "AppUsers" u join auth_sessions s on s.user_id=u."Id"
            where u."Id"=new.user_id and u."OrganizationId"=new.organization_id and u."BranchId"=new.branch_id
            and s.id=new.session_id and s.organization_id=new.organization_id)
          then raise exception 'Push device scope mismatch';end if;
          return new;
        end$$;
        create trigger push_scope before insert or update on push_devices for each row execute function guard_push_scope();
        create function guard_push_events() returns trigger language plpgsql as $$
        begin raise exception 'Push lifecycle evidence is immutable';end$$;
        create trigger push_events_immutable before update or delete on push_events for each row execute function guard_push_events();
        """);
    protected override void Down(MigrationBuilder m) => throw new NotSupportedException("Disable browser push and roll back the application; retain delivery evidence.");
}
