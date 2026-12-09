using System.Data;
using System.Data.Common;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiCare.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
namespace AiCare.Api;
public sealed partial class ReportingComplianceController
{
    [HttpGet("evidence-pack.csv")]
    public async Task<IActionResult> EvidencePack([FromQuery]Guid? branchId,[FromQuery]string? domain,[FromQuery]string? status,[FromQuery]string format="csv",CancellationToken cancellationToken=default)
    {
        if(user.UserId is null||tenant.OrganizationId==Guid.Empty)return Unauthorized();
        if(branchId==Guid.Empty||(domain?.Length??0)>100||format is not ("csv" or "zip")||(!string.IsNullOrWhiteSpace(status)&&!EvidenceStatuses.Contains(status)))return BadRequest(new{message="Use a valid branch/domain/status and csv or zip format."});
        if(branchId.HasValue&&!tenant.IsOrganizationWide&&branchId!=tenant.BranchId)return Forbid();
        if(branchId.HasValue&&!await db.Branches.AnyAsync(x=>x.Id==branchId&&x.OrganizationId==tenant.OrganizationId,cancellationToken))return NotFound();
        domain=domain?.Trim()??"";status=string.IsNullOrWhiteSpace(status)?"":EvidenceStatuses.Single(x=>x.Equals(status,StringComparison.OrdinalIgnoreCase));
        try{return await db.Database.CreateExecutionStrategy().ExecuteAsync(async()=>{
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead,cancellationToken);
            var id=Guid.NewGuid();var generatedAt=DateTimeOffset.UtcNow;
            void Bind(DbCommand c){Add(c,"filterBranch",branchId??Guid.Empty);Add(c,"domain",domain);Add(c,"status",status);Add(c,"asOf",generatedAt);}
            const string scope="organization_id=@organization and (@organizationWide or branch_id=@branch) and (@filterBranch='00000000-0000-0000-0000-000000000000'::uuid or branch_id=@filterBranch)";
            var evidence=await PackRows($"""
                select domain,requirement,evidence_type,evidence_reference,status,owner,review_due_at,id,branch_id,created_at,notes,
                  (status<>'Archived' and review_due_at<@asOf) review_overdue
                from compliance_evidence_items where {scope} and (@domain='' or domain=@domain) and (@status='' or status=@status)
                order by domain,requirement,id limit 5001
                """,Bind,cancellationToken);
            List<JsonElement> actions=[],reports=[];
            if(format=="zip")
            {
                actions=await PackRows($"""
                    select id,evidence_id,branch_id,action_type,detail,owner,status,due_at,completed_at,created_at
                    from compliance_actions a where {scope}
                      and ((@domain='' and @status='') or exists(select 1 from compliance_evidence_items e where e.id=a.evidence_id and e.organization_id=a.organization_id and e.branch_id=a.branch_id and (@domain='' or e.domain=@domain) and (@status='' or e.status=@status)))
                    order by created_at,id limit 5001
                    """,Bind,cancellationToken);
                reports=await PackRows($"""
                    select id,branch_id,name,category,format,status,filters_json,metrics_json,generated_by,generated_at
                    from report_runs where {scope} order by generated_at,id limit 5001
                    """,Bind,cancellationToken);
            }
            if(evidence.Count>5000||actions.Count>5000||reports.Count>5000)return (IActionResult)Conflict(new{message="An export dataset exceeds 5,000 records. Narrow the branch/domain/status; incomplete exports are refused."});
            var files=new Dictionary<string,byte[]>{["evidence.csv"]=PackCsv(evidence,["domain","requirement","evidence_type","evidence_reference","status","owner","review_due_at","id","branch_id","created_at","notes","review_overdue"])};
            if(format=="zip"){files["actions.csv"]=PackCsv(actions,["id","evidence_id","branch_id","action_type","detail","owner","status","due_at","completed_at","created_at"]);files["report-runs.csv"]=PackCsv(reports,["id","branch_id","name","category","format","status","filters_json","metrics_json","generated_by","generated_at"]);}
            var manifest=new{id,generatedAt,organizationId=tenant.OrganizationId,branchId=branchId??(tenant.IsOrganizationWide?null:tenant.BranchId),domain,status,format,
                evidenceCount=evidence.Count,actionCount=actions.Count,reportCount=reports.Count,
                missingOwners=evidence.Count(x=>string.IsNullOrWhiteSpace(x.GetProperty("owner").GetString())),
                overdueEvidence=evidence.Count(x=>x.GetProperty("review_overdue").ValueKind==JsonValueKind.True),
                externalEvidenceFilesIncluded=false,regulatorAcceptance="Human governance and client acceptance remain required. This export contains the evidence register, actions and report metadata; referenced clinical/private files are not embedded.",
                reportScope="Report metadata covers the selected permitted branches independently of evidence domain/status filters. Historical metric units/currencies are retained as recorded and are not recomputed.",
                files=files.Select(x=>new{name=x.Key,bytes=x.Value.Length,sha256=Convert.ToHexString(SHA256.HashData(x.Value))}).ToArray()};
            byte[] bytes;
            if(format=="zip")
            {
                using var buffer=new MemoryStream();using(var archive=new ZipArchive(buffer,ZipArchiveMode.Create,true))
                {
                    foreach(var file in files){using var stream=archive.CreateEntry(file.Key).Open();stream.Write(file.Value);}
                    using var output=archive.CreateEntry("manifest.json").Open();var json=JsonSerializer.SerializeToUtf8Bytes(manifest,new JsonSerializerOptions{WriteIndented=true});output.Write(json);
                }
                bytes=buffer.ToArray();
            }
            else bytes=files["evidence.csv"];
            if(bytes.Length>10485760)return (IActionResult)Conflict(new{message="Export exceeds 10 MB. Narrow the scope; incomplete exports are refused."});
            var hash=Convert.ToHexString(SHA256.HashData(bytes));
            await Exec("insert into compliance_export_snapshots(id,organization_id,branch_id,format,filters,manifest,sha256,content,generated_by) values(@id,@organization,@scopeBranch,@format,cast(@filters as jsonb),cast(@manifest as jsonb),@hash,@bytes,@actorId)",c=>{
                Add(c,"id",id);var p=c.CreateParameter();p.ParameterName="scopeBranch";p.DbType=DbType.Guid;p.Value=(object?)(branchId??(tenant.IsOrganizationWide?null:tenant.BranchId))??DBNull.Value;c.Parameters.Add(p);
                Add(c,"format",format);Add(c,"filters",JsonSerializer.Serialize(new{branchId,domain,status}));Add(c,"manifest",JsonSerializer.Serialize(manifest));Add(c,"hash",hash);Add(c,"bytes",bytes);Add(c,"actorId",user.UserId);
            },cancellationToken);
            Audit("compliance_evidence_pack.exported","ComplianceExportSnapshot",id);await db.SaveChangesAsync(cancellationToken);await tx.CommitAsync(cancellationToken);
            Response.Headers.CacheControl="no-store";Response.Headers["X-AiCare-Export-Id"]=id.ToString();Response.Headers["X-AiCare-Content-SHA256"]=hash;Response.Headers["X-AiCare-Row-Count"]=evidence.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return (IActionResult)File(bytes,format=="zip"?"application/zip":"text/csv","compliance-evidence-pack."+format);
        });}catch(PackSizeException){return Conflict(new{message="Export source data is too large. Narrow the scope; incomplete exports are refused."});}
    }
    [HttpGet("evidence-packs/{id:guid}/download")]
    public async Task<IActionResult> DownloadEvidencePack(Guid id,CancellationToken t)
    {
        var rows=await Query("select content,format,sha256 from compliance_export_snapshots where id=@id and organization_id=@organization and (@organizationWide or branch_id=@branch)",c=>Add(c,"id",id),r=>new{Bytes=(byte[])r[0],Format=r.GetString(1),Hash=r.GetString(2)},t);
        if(rows.Count!=1)return NotFound();Audit("compliance_evidence_pack.downloaded","ComplianceExportSnapshot",id);await db.SaveChangesAsync(t);
        Response.Headers.CacheControl="no-store";Response.Headers["X-AiCare-Content-SHA256"]=rows[0].Hash;return File(rows[0].Bytes,rows[0].Format=="zip"?"application/zip":"text/csv","compliance-evidence-pack."+rows[0].Format);
    }
    async Task<List<JsonElement>> PackRows(string sql,Action<DbCommand> bind,CancellationToken t)
    {
        var rows=new List<JsonElement>();await using var c=await Command("select row_to_json(q)::text from ("+sql+")q",t);bind(c);await using var reader=await c.ExecuteReaderAsync(t);long chars=0;
        while(await reader.ReadAsync(t)){var text=reader.GetString(0);chars+=text.Length;if(chars>5000000)throw new PackSizeException();rows.Add(JsonSerializer.Deserialize<JsonElement>(text));}return rows;
    }
    static byte[] PackCsv(List<JsonElement> rows,string[] columns)
    {
        var csv=new StringBuilder(string.Join(',',columns)+"\r\n");foreach(var row in rows){csv.AppendLine(string.Join(',',columns.Select(column=>{var value=row.GetProperty(column);return Escape(value.ValueKind==JsonValueKind.Null?"":value.ValueKind==JsonValueKind.String?value.GetString()!:value.GetRawText());})));}return Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
    }
    sealed class PackSizeException:Exception { }
}
