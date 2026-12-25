using FirebaseAdmin;
using FirebaseAdmin.Messaging;
using Google.Apis.Auth.OAuth2;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AiCare.Infrastructure;
public enum BrowserPushResult { Accepted, InvalidDevice, Retryable, ConfigurationFailure }
public interface IBrowserPushTransport { Task<BrowserPushResult> Send(string fid, Guid delivery, CancellationToken ct); }
public sealed class FirebaseBrowserPushTransport(IConfiguration config) : IBrowserPushTransport, IDisposable
{
    private FirebaseApp? app;
    public static Message MessageFor(string fid, Guid delivery) => new()
    {
        Fid = fid,
        Data = new Dictionary<string, string> { ["type"] = "aicare.update", ["deliveryId"] = delivery.ToString("D") },
        Webpush = new WebpushConfig { Headers = new Dictionary<string, string> { ["TTL"] = "300", ["Urgency"] = "normal" } }
    };
    public async Task<BrowserPushResult> Send(string fid, Guid delivery, CancellationToken ct)
    {
        try
        {
            app ??= FirebaseApp.Create(new AppOptions { ProjectId = config["Push:ProjectId"], Credential = await GoogleCredential.GetApplicationDefaultAsync(ct) }, "AiCarePush-" + Guid.NewGuid().ToString("N"));
            await FirebaseMessaging.GetMessaging(app).SendAsync(MessageFor(fid, delivery), ct);
            return BrowserPushResult.Accepted;
        }
        catch (FirebaseMessagingException e) when (e.MessagingErrorCode is MessagingErrorCode.Unregistered or MessagingErrorCode.SenderIdMismatch)
        { return BrowserPushResult.InvalidDevice; }
        catch (FirebaseMessagingException e) when (e.MessagingErrorCode is MessagingErrorCode.Unavailable or MessagingErrorCode.Internal or MessagingErrorCode.QuotaExceeded)
        { return BrowserPushResult.Retryable; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (HttpRequestException) { return BrowserPushResult.Retryable; }
        catch (Exception) { return BrowserPushResult.ConfigurationFailure; }
    }
    public void Dispose() => app?.Delete();
}

public sealed class BrowserPushDeliveryWorker(IServiceScopeFactory scopes, IConfiguration config, ILogger<BrowserPushDeliveryWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.GetValue<bool>("Push:Enabled")) return;
        if (!BrowserPushSecurity.Configured(config)) { log.LogError("Browser push configuration is incomplete; delivery is disabled."); return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                await ProcessOne(scope.ServiceProvider.GetRequiredService<CareDbContext>(), scope.ServiceProvider.GetRequiredService<BrowserPushStore>(),
                    scope.ServiceProvider.GetRequiredService<IBrowserPushTransport>(), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception) { log.LogError("Browser push processing failed; queued evidence is retained."); }
            try { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        }
    }
    public async Task ProcessOne(CareDbContext db, BrowserPushStore store, IBrowserPushTransport sender, CancellationToken ct)
    {
        if (!config.GetValue<bool>("Push:Enabled")) return;
        var rows = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var expiredDevices = await store.Rows("select d.id,d.organization_id,d.user_id " + BrowserPushStore.DeviceJoins + " where d.disabled_at is null and not (" + BrowserPushStore.Eligible + ") order by d.last_seen_at limit 100", ct);
            foreach (var expired in expiredDevices)
            {
                var retired = await store.Rows("update push_devices set disabled_at=now(),protected_fid=null,fid_hash=null where id=@id and disabled_at is null returning organization_id,user_id", ct, ("id", expired.GetProperty("id").GetGuid()));
                if (retired.Count == 1) await store.Event(retired[0].GetProperty("organization_id").GetGuid(), retired[0].GetProperty("user_id").GetGuid(), expired.GetProperty("id").GetGuid(), null, "ExpiredOrAccessRemoved", 0, ct);
            }
            await store.Exec("""
                with cancelled as(update push_deliveries j set status='Cancelled',last_error='consent_or_access_removed',lease_until=null,updated_at=now()
                  from push_devices d where d.id=j.device_id and d.disabled_at is not null and j.status in ('Pending','Processing','Retryable')
                  returning j.id,j.organization_id,j.user_id,j.device_id,j.attempt)
                insert into push_events(id,organization_id,user_id,device_id,delivery_id,event_type,attempt)
                select gen_random_uuid(),organization_id,user_id,device_id,id,'Cancelled',attempt from cancelled
                """, ct);
            await store.Exec("""
                with changed as(update push_deliveries set status='Failed',last_error='retry_or_age_limit',lease_until=null,updated_at=now()
                where status in ('Pending','Retryable','Processing') and
                  (created_at<now()-interval '1 day' or (status='Processing' and lease_until<now() and attempt>=5))
                returning id,organization_id,user_id,device_id,attempt)
                insert into push_events(id,organization_id,user_id,device_id,delivery_id,event_type,attempt)
                select gen_random_uuid(),organization_id,user_id,device_id,id,'Failed',attempt from changed
                """, ct);
            var claimed = await store.Rows("""
                with candidate as(select id from push_deliveries where attempt<5 and created_at>now()-interval '1 day'
                  and ((status in ('Pending','Retryable') and next_attempt_at<=now()) or (status='Processing' and lease_until<now()))
                  order by next_attempt_at,created_at,id for update skip locked limit 1),
                claimed as(update push_deliveries j set status='Processing',attempt=j.attempt+1,lease_until=now()+interval '90 seconds',updated_at=now()
                  from candidate c where j.id=c.id returning j.*)
                select j.id,j.attempt,d.id device_id,d.organization_id,d.user_id,d.branch_id,d.key_id,
                  encode(d.protected_fid,'base64') ciphertext,
                """ + "(" + BrowserPushStore.Eligible + ") eligible " + BrowserPushStore.DeviceJoins + " join claimed j on j.device_id=d.id", ct);
            if (claimed.Count != 0)
            {
                var j = claimed[0]; await store.Event(j.GetProperty("organization_id").GetGuid(), j.GetProperty("user_id").GetGuid(), j.GetProperty("device_id").GetGuid(), j.GetProperty("id").GetGuid(), "Processing", j.GetProperty("attempt").GetInt32(), ct);
            }
            await tx.CommitAsync(ct); return claimed;
        });
        if (rows.Count == 0) return;
        var row = rows[0]; var id = row.GetProperty("id").GetGuid(); var org = row.GetProperty("organization_id").GetGuid();
        var user = row.GetProperty("user_id").GetGuid(); var device = row.GetProperty("device_id").GetGuid(); var attempt = row.GetProperty("attempt").GetInt32();
        var status = "Cancelled"; var error = "consent_or_access_removed";
        var fresh = await store.Rows("select d.id " + BrowserPushStore.DeviceJoins + " where d.id=@device and " + BrowserPushStore.Eligible +
            " and exists(select 1 from push_deliveries j where j.id=@delivery and j.device_id=d.id and j.status='Processing' and j.attempt=@attempt)",
            ct, ("device", device), ("delivery", id), ("attempt", attempt));
        if (fresh.Count == 1 && config.GetValue<bool>("Push:Enabled") && BrowserPushSecurity.BranchAllowed(config, row.GetProperty("branch_id").GetGuid()))
        {
            BrowserPushResult result;
            try
            {
                var fid = BrowserPushSecurity.Unprotect(Convert.FromBase64String(row.GetProperty("ciphertext").GetString()!), row.GetProperty("key_id").GetString()!, config, org, user, device);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(30));
                result = await sender.Send(fid, id, deadline.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) { result = BrowserPushResult.Retryable; }
            catch (Exception) { result = BrowserPushResult.ConfigurationFailure; }
            (status, error) = result switch
            {
                BrowserPushResult.Accepted => ("Accepted", "none"), BrowserPushResult.InvalidDevice => ("Failed", "invalid_device"),
                BrowserPushResult.Retryable when attempt < 5 => ("Retryable", "provider_unavailable"),
                BrowserPushResult.Retryable => ("Failed", "retry_limit"), _ => ("Failed", "configuration_failure")
            };
        }
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var changed = await store.Rows("""
                with changed as(update push_deliveries set status=@status,last_error=@error,lease_until=null,
                  next_attempt_at=now()+make_interval(secs=>@delay),updated_at=now()
                  where id=@id and status='Processing' and attempt=@attempt returning id) select id from changed
                """, ct, ("id", id), ("attempt", attempt), ("status", status), ("error", error), ("delay", Math.Min(300, 10 * (int)Math.Pow(3, attempt - 1))));
            if (changed.Count != 0)
            {
                await store.Event(org, user, device, id, status, attempt, ct);
                if (error == "invalid_device") await store.Disable(device, org, user, ct);
            }
            await tx.CommitAsync(ct);
        });
    }
}
