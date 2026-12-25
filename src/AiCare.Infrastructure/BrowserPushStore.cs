using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;

namespace AiCare.Infrastructure;
public sealed class BrowserPushPolicyException(string message) : Exception(message);
public sealed class BrowserPushStore(CareDbContext db, IConfiguration config)
{
    // A push registration is usable only while its consent, account, branch and bound login remain valid.
    internal const string Eligible = """
        d.disabled_at is null and d.expires_at>now() and u."IsActive" and u."OrganizationId"=d.organization_id
        and u."BranchId"=d.branch_id and o."Status"='Active' and b."Status"='Active'
        and s.user_id=d.user_id and s.organization_id=d.organization_id and s.revoked_at is null and s.expires_at>now()
        and exists(select 1 from auth_refresh_tokens r where r.session_id=s.id and r.revoked_at is null
          and r.consumed_at is null and r.expires_at>now())
        """;
    internal const string DeviceJoins = """
        from push_devices d join "AppUsers" u on u."Id"=d.user_id join auth_sessions s on s.id=d.session_id
        join "Organizations" o on o."Id"=d.organization_id join "Branches" b on b."Id"=d.branch_id
        """;
    public async Task<List<JsonElement>> List(Guid org, Guid user, CancellationToken ct) => await Rows("""
        select id,consented_at,last_seen_at,expires_at,disabled_at from push_devices
        where organization_id=@org and user_id=@user order by last_seen_at desc limit 20
        """, ct, ("org", org), ("user", user));
    public async Task Register(Guid id, Guid org, Guid branch, Guid user, Guid session, string fid, CancellationToken ct)
    {
        if (!BrowserPushSecurity.BranchAllowed(config, branch)) throw new BrowserPushPolicyException("Browser push is not enabled for this branch.");
        var usable = await Rows("""
            select s.id from auth_sessions s join "AppUsers" u on u."Id"=s.user_id
            where s.id=@session and s.user_id=@user and s.organization_id=@org and u."IsActive" and u."BranchId"=@branch
            and s.revoked_at is null and s.expires_at>now() and exists(select 1 from auth_refresh_tokens r
              where r.session_id=s.id and r.revoked_at is null and r.consumed_at is null and r.expires_at>now())
            """, ct, ("session", session), ("user", user), ("org", org), ("branch", branch));
        if (usable.Count != 1) throw new BrowserPushPolicyException("Sign in again before enabling browser notifications.");
        var existing = await Rows("select user_id,organization_id,branch_id from push_devices where id=@id for update", ct, ("id", id));
        if (existing.Count != 0 && (existing[0].GetProperty("user_id").GetGuid() != user || existing[0].GetProperty("organization_id").GetGuid() != org || existing[0].GetProperty("branch_id").GetGuid() != branch))
            throw new BrowserPushPolicyException("This browser registration belongs to another account. Disable it before switching accounts.");
        var count = await Rows("select count(*) total from push_devices where user_id=@user and organization_id=@org and disabled_at is null and expires_at>now() and id<>@id", ct, ("user", user), ("org", org), ("id", id));
        if (count[0].GetProperty("total").GetInt64() >= 5) throw new BrowserPushPolicyException("Disable an old browser before enabling another. Five active browsers are allowed.");
        var encrypted = BrowserPushSecurity.Protect(fid, config, org, user, id);
        await Exec("""
            insert into push_devices(id,organization_id,branch_id,user_id,session_id,fid_hash,protected_fid,key_id,consent_version)
            values(@id,@org,@branch,@user,@session,@hash,@bytes,@key,'generic-v1')
            on conflict(id) do update set session_id=excluded.session_id,fid_hash=excluded.fid_hash,protected_fid=excluded.protected_fid,
              key_id=excluded.key_id,consented_at=now(),last_seen_at=now(),expires_at=now()+interval '30 days',disabled_at=null
            """, ct, ("id", id), ("org", org), ("branch", branch), ("user", user), ("session", session),
            ("hash", BrowserPushSecurity.Hash(fid)), ("bytes", encrypted.Value), ("key", encrypted.KeyId));
        await Event(org, user, id, null, "ConsentGranted", 0, ct);
    }
    public async Task RefreshRegistration(Guid id, Guid org, Guid branch, Guid user, Guid session, string fid, CancellationToken ct)
    {
        var eligible = await Rows("""
            select d.id from push_devices d join auth_sessions s on s.id=d.session_id
            where d.id=@id and d.organization_id=@org and d.branch_id=@branch and d.user_id=@user and d.session_id=@session
              and d.disabled_at is null and d.expires_at>now() and s.revoked_at is null and s.expires_at>now()
            """, ct, ("id", id), ("org", org), ("branch", branch), ("user", user), ("session", session));
        if (eligible.Count != 1) throw new BrowserPushPolicyException("Renew browser consent for this signed-in session before updating its registration.");
        var encrypted = BrowserPushSecurity.Protect(fid, config, org, user, id);
        await Exec("""
            update push_devices set fid_hash=@hash,protected_fid=@bytes,key_id=@key,last_seen_at=now()
            where id=@id and organization_id=@org and branch_id=@branch and user_id=@user and session_id=@session and disabled_at is null
            """, ct, ("hash", BrowserPushSecurity.Hash(fid)), ("bytes", encrypted.Value), ("key", encrypted.KeyId),
            ("id", id), ("org", org), ("branch", branch), ("user", user), ("session", session));
        await Event(org, user, id, null, "RegistrationRefreshed", 0, ct);
    }
    public async Task<bool> Disable(Guid id, Guid org, Guid user, CancellationToken ct)
    {
        var owned = await Rows("select id from push_devices where id=@id and organization_id=@org and user_id=@user for update", ct, ("id", id), ("org", org), ("user", user));
        if (owned.Count == 0) return false;
        await Exec("update push_devices set disabled_at=coalesce(disabled_at,now()),protected_fid=null,fid_hash=null where id=@id", ct, ("id", id));
        await Exec("update push_deliveries set status='Cancelled',last_error='consent_removed',lease_until=null,updated_at=now() where device_id=@id and status in ('Pending','Retryable','Processing')", ct, ("id", id));
        await Event(org, user, id, null, "ConsentRemoved", 0, ct); return true;
    }
    public async Task<int> QueueRota(Guid publication, Guid org, Guid branch, CancellationToken ct)
    {
        if (!config.GetValue<bool>("Push:Enabled") || !BrowserPushSecurity.BranchAllowed(config, branch)) return 0;
        var devices = await Rows("select d.id,d.user_id " + DeviceJoins + " where d.organization_id=@org and d.branch_id=@branch and " + Eligible + """
             and (exists(select 1 from rota_publication_visits v where v.publication_id=@publication and v.care_worker_id=u."CareWorkerId")
              or exists(select 1 from rota_publication_additional_workers a where a.publication_id=@publication and a.care_worker_id=u."CareWorkerId"))
            """, ct, ("org", org), ("branch", branch), ("publication", publication));
        foreach (var d in devices) await Queue(Guid.NewGuid(), d.GetProperty("id").GetGuid(), org, d.GetProperty("user_id").GetGuid(), publication, "RotaPublished", ct);
        return devices.Count;
    }
    public async Task<bool> Test(Guid request, Guid device, Guid org, Guid user, CancellationToken ct)
    {
        var devices = await Rows("select d.id,d.branch_id " + DeviceJoins + " where d.id=@device and d.user_id=@user and d.organization_id=@org and " + Eligible, ct, ("device", device), ("org", org), ("user", user));
        if (devices.Count != 1 || !BrowserPushSecurity.BranchAllowed(config, devices[0].GetProperty("branch_id").GetGuid())) return false;
        var replay = await Rows("select id from push_deliveries where device_id=@device and source_id=@request and kind='Test'", ct, ("device", device), ("request", request));
        if (replay.Count != 0) return true;
        var recent = await Rows("select id from push_deliveries where organization_id=@org and user_id=@user and kind='Test' and created_at>now()-interval '1 minute' limit 1", ct, ("org", org), ("user", user));
        if (recent.Count != 0) throw new BrowserPushPolicyException("Wait one minute before requesting another test notification.");
        await Queue(Guid.NewGuid(), device, org, user, request, "Test", ct); return true;
    }
    private async Task Queue(Guid id, Guid device, Guid org, Guid user, Guid source, string kind, CancellationToken ct)
    {
        var rows = await Rows("""
            with added as(insert into push_deliveries(id,device_id,organization_id,user_id,source_id,kind)
            values(@id,@device,@org,@user,@source,@kind) on conflict(device_id,source_id,kind) do nothing returning id)
            select id from added
            """, ct, ("id", id), ("device", device), ("org", org), ("user", user), ("source", source), ("kind", kind));
        if (rows.Count != 0) await Event(org, user, device, id, "Queued", 0, ct);
    }
    public Task<List<JsonElement>> Deliveries(Guid org, Guid user, Guid device, CancellationToken ct) => Rows("""
        select id,status,attempt,last_error,created_at,updated_at from push_deliveries
        where organization_id=@org and user_id=@user and device_id=@device order by created_at desc limit 20
        """, ct, ("org", org), ("user", user), ("device", device));
    internal Task Event(Guid org, Guid user, Guid device, Guid? delivery, string kind, int attempt, CancellationToken ct) => Exec("""
        insert into push_events(id,organization_id,user_id,device_id,delivery_id,event_type,attempt)
        values(@event,@org,@user,@device,@delivery,@kind,@attempt)
        """, ct, ("event", Guid.NewGuid()), ("org", org), ("user", user), ("device", device), ("delivery", delivery), ("kind", kind), ("attempt", attempt));
    internal async Task<List<JsonElement>> Rows(string sql, CancellationToken ct, params (string, object?)[] values)
    {
        await using var c = await Command(sql, ct, values);
        var rows = new List<JsonElement>(); await using var r = await c.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var row = new Dictionary<string, object?>();
            for (var index = 0; index < r.FieldCount; index++) row[r.GetName(index)] = r.IsDBNull(index) ? null : r.GetValue(index);
            rows.Add(JsonSerializer.SerializeToElement(row));
        }
        return rows;
    }
    public async Task Exec(string sql, CancellationToken ct, params (string, object?)[] values)
    { await using var c = await Command(sql, ct, values); await c.ExecuteNonQueryAsync(ct); }
    private async Task<DbCommand> Command(string sql, CancellationToken ct, params (string, object?)[] values)
    {
        var connection = db.Database.GetDbConnection(); if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync(ct);
        var c = connection.CreateCommand(); c.CommandText = sql; c.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        foreach (var (name, value) in values) { var p = c.CreateParameter(); p.ParameterName = name; p.Value = value ?? DBNull.Value; c.Parameters.Add(p); } return c;
    }
}
