using System.Data;
using System.Data.Common;
using AiCare.Application;
using AiCare.Domain;
using AiCare.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace AiCare.Api;

[ApiController]
[Authorize(Policy="Phase1User")]
[Route("api/phase1/emar-safety")]
public sealed partial class ProductionEmarController(CareDbContext db,ITenantContext tenant,ICurrentUserContext user,IConfiguration configuration,IWebHostEnvironment environment,IMedicationDecisionSupport decisionSupport):ControllerBase
{
 [HttpGet("decision-support/status")]
 public IActionResult DecisionSupportStatus()=>Ok(new
 {
  mode=decisionSupport.Status.Mode.ToString(),
  decisionSupport.Status.ComprehensiveScreeningAvailable,
  decisionSupport.Status.Notice
 });

 [HttpGet("clinical-live/readiness")]
 public IActionResult ClinicalLiveReadiness()
 {
  var currentBranch=tenant.BranchId??(tenant.IsOrganizationWide?TenantDefaults.BranchId:Guid.Empty);
  var syntheticUat=EmarPilotGate.IsSyntheticUatEnabled(configuration,environment.EnvironmentName,tenant.OrganizationId,currentBranch);
  if(syntheticUat)
  {
   var controlledDrugSimulation=configuration.GetValue<bool>("MedicationSafety:UatControlledDrugSimulationEnabled");
   var uatChecks=new[]
   {
    new { key="uat_simulation", complete=true, evidence="MedicationSafety:UatSimulationEnabled (Staging only)" },
    new { key="uat_organization", complete=true, evidence="MedicationSafety:UatOrganizationId matches current tenant" },
    new { key="uat_branch", complete=true, evidence="MedicationSafety:UatBranchId matches current branch" },
    new { key="uat_controlled_drug_simulation", complete=controlledDrugSimulation, evidence="MedicationSafety:UatControlledDrugSimulationEnabled (synthetic records only)" }
   };
   return Ok(new
   {
    ready=uatChecks.All(x=>x.complete),
    mode="SyntheticUatSimulation",
    checks=uatChecks,
    message=uatChecks.All(x=>x.complete)
     ? "Full synthetic eMAR UAT is enabled only for this staging tenant and branch. This is not clinical-live approval."
     : "Synthetic eMAR UAT is scoped correctly, but controlled-drug simulation remains disabled."
   });
  }
  var branchConfigured=Guid.TryParse(configuration["MedicationSafety:PilotBranchId"],out var configuredBranch)&&
    configuredBranch!=Guid.Empty&&configuredBranch==currentBranch;
  var clinicalSafetyApproved=configuration.GetValue<bool>("MedicationSafety:ClinicalSafetyApproved");
  var downtimeValidated=configuration.GetValue<bool>("MedicationSafety:DowntimeProcedureValidated");
  var controlledDrugWorkflowValidated=configuration.GetValue<bool>("MedicationSafety:ControlledDrugWorkflowValidated");
  var checks=new[]
  {
   new { key="production_flag", complete=configuration.GetValue<bool>("MedicationSafety:EmarProductionEnabled"), evidence="MedicationSafety:EmarProductionEnabled" },
   new { key="pilot_branch", complete=branchConfigured, evidence="MedicationSafety:PilotBranchId must match the current branch" },
   new { key="clinical_safety_approval", complete=clinicalSafetyApproved, evidence="MedicationSafety:ClinicalSafetyApproved" },
   new { key="downtime_procedure", complete=downtimeValidated, evidence="MedicationSafety:DowntimeProcedureValidated" },
   new { key="controlled_drug_workflow", complete=controlledDrugWorkflowValidated, evidence="MedicationSafety:ControlledDrugWorkflowValidated" }
  };
  return Ok(new
  {
   ready=checks.All(x=>x.complete),
   checks,
   message=checks.All(x=>x.complete)
    ? "eMAR clinical-live prerequisites are configured. Confirm signed DCB0129/DCB0160 evidence before activation."
    : "eMAR remains pilot-gated until every clinical-live prerequisite is configured and evidenced."
  });
 }

 [HttpGet("witnesses")]
 public async Task<IActionResult> Witnesses(CancellationToken token)=>Ok(await db.AppUsers.AsNoTracking().Where(x=>x.OrganizationId==tenant.OrganizationId&&x.IsActive&&x.Id!=user.UserId&&(x.BranchId==null||x.BranchId==(tenant.BranchId??TenantDefaults.BranchId))&&(x.Role==UserRole.Administrator||x.Role==UserRole.CareManager||x.Role==UserRole.CareCoordinator||x.Role==UserRole.CareWorker)).OrderBy(x=>x.UserName).Select(x=>new{x.Id,x.UserName,x.Role}).ToListAsync(token));

 [HttpGet("mar/{marId:guid}/history")]
 public async Task<IActionResult> History(Guid marId,CancellationToken token){var mar=await Mar(marId,token);if(mar is null)return NotFound();if(!CanRecord(mar.Value.Worker))return Forbid();return Ok(new{entries=await Ledger(marId,token),escalations=await Escalations(marId,token)});}

 [HttpGet("mar/{marId:guid}/medication-authority")]
 public async Task<IActionResult> MedicationAuthority(Guid marId,CancellationToken token)
 {
  var mar=await Mar(marId,token);if(mar is null)return NotFound();if(!CanRecord(mar.Value.Worker))return Forbid();
  await using var command=await Command("""
   select authority.instructions,authority.family_medicine_applies,
     authority.family_recording_method,authority.family_responsible_person,
     authority.family_escalation_route,authority.prior_dose_check
   from care_plan_medication_authorities authority
   join care_plan_versions version on version.care_plan_id=authority.care_plan_id
   join "CarePlans" plan on plan."Id"=authority.care_plan_id
   where authority.organization_id=@organization and authority.branch_id=@branch
     and authority.service_user_id=@person and authority.medication_id=@medication
     and authority.support_type='Administer' and authority.review_due_at>now()
     and version.status='Active' and version.organization_id=@organization
     and version.branch_id=@branch and version.service_user_id=@person
     and plan."ServiceUserId"=@person and plan."OrganizationId"=@organization
     and plan."BranchId"=@branch and plan."Status"='Active' and plan."ReviewDueAt">now()
   limit 1
   """,token);
  Add(command,"person",mar.Value.Person);Add(command,"medication",mar.Value.Medication);
  await using var reader=await command.ExecuteReaderAsync(token);
  if(!await reader.ReadAsync(token))return Conflict(new{message=MedicationSupportAuthority.MissingMessage});
  return Ok(new{
   instructions=reader.GetString(0),familyMedicineApplies=reader.GetBoolean(1),
   familyRecordingMethod=reader.GetString(2),familyResponsiblePerson=reader.GetString(3),
   familyEscalationRoute=reader.GetString(4),priorDoseCheck=reader.GetString(5)
  });
 }

 [HttpPost("mar/{marId:guid}/record")]
 public async Task<IActionResult> Record(Guid marId,EmarRecordRequest request,CancellationToken token)
 {
  try { return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () => {
   await using var tx=await db.Database.BeginTransactionAsync(token);
   var result=await RecordCore(marId,request,token);
   await tx.CommitAsync(token);
   return result;
  }); }
  catch (DBConcurrencyException ex) { db.ChangeTracker.Clear(); return await ConflictBlock(marId,"emar.failed_submission",ex.Message,token); }
  catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation && ex.ConstraintName == "ux_emar_terminal_event")
  { db.ChangeTracker.Clear(); return await ConflictBlock(marId,"emar.failed_submission","A terminal MAR outcome already exists.",token); }
 }

 private async Task<IActionResult> RecordCore(Guid marId,EmarRecordRequest request,CancellationToken token)
 {
  if(!EmarProductionEnabled())return await Block(marId,"emar.disabled_or_rollback","eMAR administration is disabled until the medication clinical-safety gate is approved.",StatusCodes.Status423Locked,token);
  var idempotencyKey=Request.Headers["Idempotency-Key"].ToString();if(Missing(idempotencyKey)){await AuditNow("emar.failed_submission",marId,token);return BadRequest(new{message="Idempotency-Key is required for eMAR administration submissions."});}await Exec("select pg_advisory_xact_lock(hashtextextended(@lockKey,0))",c=>Add(c,"lockKey",$"emar:{tenant.OrganizationId}:{user.UserId}:{idempotencyKey.Trim()}"),token);
  var mar=await Mar(marId,token);if(mar is null)return NotFound();if(!CanRecord(mar.Value.Worker)){await AuditNow("emar.unauthorized_role_attempt",marId,token);return Forbid();}if(await TryGetIdempotentLedger("POST /api/phase1/emar-safety/mar/record",idempotencyKey,marId,request,token) is { } replay){await AuditNow("emar.idempotent_replay",marId,token);return Ok(replay);}if(await RecoverySubmissionClosed(marId,request,token))return await ConflictBlock(marId,"emar.reconciled_submission_block","This original submission has a completed manager reconciliation. Review the decision before recording a new outcome.",token);var medicationAuthorization=request.Outcome?.Trim()=="Administered"?await MedicationAuthorization(mar.Value.Worker,mar.Value.Route,token):null;if(medicationAuthorization is not null)return await ConflictBlock(marId,medicationAuthorization.Contains("competency",StringComparison.OrdinalIgnoreCase)?"emar.competency_block":"emar.worker_authorization_block",medicationAuthorization,token);if(mar.Value.Outcome!="Scheduled")return await ConflictBlock(marId,"emar.failed_submission","A terminal MAR outcome already exists.",token);
  var outcome=request.Outcome?.Trim();if(outcome is not("Administered" or "Omitted" or "Refused" or "Held" or "NotRequired"))return BadRequest(new{message="Outcome must be Administered, Omitted, Refused, Held, or NotRequired."});var serverNow=DateTimeOffset.UtcNow;var occurred=request.OccurredAt??serverNow;if(occurred>serverNow.AddMinutes(5))return Conflict(new{message="Dose occurrence time cannot be in the future; server time is authoritative."});
  if(outcome=="Administered"&&!await MedicationSupportAuthority.AllowsAdministrationAsync(db,tenant.OrganizationId,tenant.BranchId??TenantDefaults.BranchId,mar.Value.Person,mar.Value.Medication,serverNow,token))return await ConflictBlock(marId,"emar.care_plan_authority_block",MedicationSupportAuthority.MissingMessage,token);
  if(outcome=="Administered"&&!await CurrentVisitAssignment(marId,mar.Value.Person,mar.Value.Worker,token))return await ConflictBlock(marId,"emar.visit_assignment_block","The assigned worker or person on this MAR no longer matches an active visit. Review the assignment before administration.",token);
  var profile=await Profile(mar.Value.Medication,token);if(profile is null||Missing(profile.Value.Indication,profile.Value.Prescriber,profile.Value.ReconciledBy)||profile.Value.ReconciledAt is null)return await ConflictBlock(marId,"emar.blocked_unverified_medication","A complete reconciled medication safety profile is required.",token);if(outcome=="Administered"&&profile.Value.ReconciliationStatus!="Verified")return await ConflictBlock(marId,"emar.blocked_unverified_medication",$"Medication reconciliation status must be Verified before administration. Current status: {profile.Value.ReconciliationStatus}.",token);
  if(outcome=="Administered")
  {
   if(await DueMedicationChange(mar.Value.Medication,serverNow,token))return await ConflictBlock(marId,"emar.medication_change_pending","A medication change is effective or due for review. Activate the approved instruction before administration.",token);
   if(mar.Value.ProfileVersion!=profile.Value.Version&&(mar.Value.ProfileVersion is not null||await HasAppliedMedicationChange(mar.Value.Medication,token)))
    return await ConflictBlock(marId,"emar.stale_medication_schedule","This MAR dose was scheduled against an older medication version. Review and reschedule it before administration.",token);
  }
  if(outcome=="Administered"&&ClinicalSafetyRulesEnabled())
  {
   if(user.CareWorkerId is null)return await ConflictBlock(marId,"emar.actor_competency_block","Clinical administration requires the recording actor's linked care-worker identity and current route competency.",token);
   if(await MedicationAuthorization(user.CareWorkerId.Value,mar.Value.Route,token) is { } actorError)return await ConflictBlock(marId,"emar.actor_competency_block",actorError,token);
  }
  if(request.ReadBack is null && ClinicalSafetyRulesEnabled())
   return await ConflictBlock(marId,"emar.read_back_missing","Clinical administration requires explicit person, medicine, dose, route, time, indication, allergy and right-to-decline evidence.",token);
  if(request.ReadBack is not null)
  {
   var medicine=await db.Medications.AsNoTracking().SingleAsync(x=>x.Id==mar.Value.Medication&&x.OrganizationId==tenant.OrganizationId&&x.BranchId==(tenant.BranchId??TenantDefaults.BranchId),token);
   var readBackError=EmarReadBackValidation.Validate(request.ReadBack,mar.Value.Person,mar.Value.Medication,profile.Value.Version,medicine.Dosage,mar.Value.Route,mar.Value.Scheduled,profile.Value.Indication);
   if(readBackError is not null)return await ConflictBlock(marId,"emar.read_back_mismatch",readBackError,token);
  }
  if(outcome=="Administered"&&(profile.Value.Start is not null&&occurred<profile.Value.Start||profile.Value.End is not null&&occurred>profile.Value.End))return await ConflictBlock(marId,"emar.failed_submission","Medication is outside its prescribed active dates.",token);if(outcome=="Administered"){var medicationSafety=await MedicationSafety(mar.Value.Medication,mar.Value.Person,token);if(medicationSafety.AllergyConflict is not null)return await ConflictBlock(marId,"emar.allergy_block",medicationSafety.AllergyConflict,token);if(medicationSafety.DuplicateConflict is not null)return await ConflictBlock(marId,"emar.duplicate_medication_block",medicationSafety.DuplicateConflict,token);}
  var formSafetyRows=await Query("select administration_safety::text from medication_safety_profiles where medication_id=@medication and organization_id=@organization and branch_id=@branch",c=>Add(c,"medication",mar.Value.Medication),r=>r.IsDBNull(0)?null:System.Text.Json.JsonSerializer.Deserialize<MedicationAdministrationSafety>(r.GetString(0)),token);
  var formSafety=formSafetyRows.FirstOrDefault();
  if(outcome=="Administered")
  {
   if(formSafety is null && ClinicalSafetyRulesEnabled())return await ConflictBlock(marId,"emar.form_safety_missing","Structured form, stock-unit and prescribed quantity instructions require review before clinical administration.",token);
   if(formSafety is not null)
   {
    if(MedicationAdministrationSafetyValidation.Validate(formSafety) is { } formError)return await ConflictBlock(marId,"emar.form_safety_invalid",formError,token);
    if(MedicationAdministrationSafetyValidation.ValidateObservations(formSafety,request.Observations) is { } observationsError)return await ConflictBlock(marId,"emar.form_observations_missing",observationsError,token);
    if(request.DoseQuantity<formSafety.MinimumStockQuantity||request.DoseQuantity>formSafety.MaximumStockQuantity)return await ConflictBlock(marId,"emar.prescribed_quantity_block","Stock quantity is outside the approved prescribed range. Review the order; no unit conversion is inferred.",token);
    if(formSafety.Covert && formSafety.CovertReviewDueAt<=serverNow)return await ConflictBlock(marId,"emar.covert_authorisation_expired","Covert administration authorisation is due for review. Obtain clinical review before administration.",token);
    if(formSafety.ControlledDrug && !ControlledDrugWorkflowRulesEnabled())return await ConflictBlock(marId,"emar.controlled_drug_gate","The controlled-drug workflow must be approved for clinical use or explicitly enabled for the scoped synthetic staging simulation.",token);
   }
  }
  var minutes=Math.Abs((occurred-mar.Value.Scheduled).TotalMinutes);
  var overrideRequired=occurred<mar.Value.Scheduled.AddHours(-24)||outcome=="Administered"&&minutes>profile.Value.Window;
  var overrideProvided=!string.IsNullOrWhiteSpace(request.OverrideReason)||!string.IsNullOrWhiteSpace(request.OverrideEvidenceReference)||!string.IsNullOrWhiteSpace(request.OverrideAuthoriser);
  if((overrideRequired||overrideProvided)&&!user.HasAnyRole(UserRole.CareManager,UserRole.Administrator))return Forbid();
  if(overrideRequired&&Missing(request.OverrideReason,request.OverrideEvidenceReference,request.OverrideAuthoriser))return BadRequest(new{message="Manager override requires a clinical reason, instruction or evidence reference, and prescriber or pharmacist details."});
  if(!overrideRequired&&overrideProvided)return BadRequest(new{message="An override is only available when the scheduled time requires one."});
  if(outcome!="Administered"){var allowed=new[]{"NotAvailable","Refused","ClinicalHold","NotRequired","PersonAway","UnableToTake","Other"};if(!allowed.Contains(request.ReasonCode)||outcome=="Held"&&request.ReasonCode!="ClinicalHold"||outcome=="NotRequired"&&request.ReasonCode!="NotRequired")return BadRequest(new{message="A valid reason code for this outcome is required."});if(Missing(request.ReasonDetail))return BadRequest(new{message="Reason detail is required for non-administration outcomes."});}
  if(outcome=="NotRequired"&&!mar.Value.IsPrn)return BadRequest(new{message="Not required is only available for PRN medication in V1."});
  if(outcome!="Administered"&&request.DoseQuantity!=0)return BadRequest(new{message="A non-administration outcome must have zero dose quantity."});
  if(outcome=="Administered"&&request.DoseQuantity<=0)return BadRequest(new{message="Administered dose quantity must be greater than zero."});
  if(outcome=="Administered"&&(request.DoseQuantity>9999999999.99m||decimal.Round(request.DoseQuantity,2)!=request.DoseQuantity))return BadRequest(new{message="Stock quantity must fit the reconciled stock precision of at most two decimal places."});
  if(mar.Value.IsPrn&&outcome=="Administered")
  {
   if(Missing(request.PrnIndication)||profile.Value.MaxPrn is null||profile.Value.MinInterval is null||profile.Value.EffectReview is null)return BadRequest(new{message="PRN indication, limits, interval, and effect-review protocol are required."});
   var recent=await RecentPrn(mar.Value.Medication,occurred,token);if(recent.Count>=profile.Value.MaxPrn)return await ConflictBlock(marId,"emar.prn_limit_breach","Maximum PRN doses in 24 hours would be exceeded.",token);if(recent.Last is not null&&(occurred-recent.Last.Value).TotalMinutes<profile.Value.MinInterval)return await ConflictBlock(marId,"emar.prn_interval_breach","Minimum PRN interval has not elapsed.",token);
  }
  var witness=await Witness(request.WitnessUserId,profile.Value.Witness&&outcome=="Administered",mar.Value.Route,token);if(witness.Error is not null){await AuditNow(witness.Error.Contains("own",StringComparison.OrdinalIgnoreCase)?"emar.self_witness_rejected":"emar.witness_missing",marId,token);return BadRequest(new{message=witness.Error});}
  if(outcome=="Administered" && (profile.Value.Witness && (formSafety?.ControlledDrug==true || ClinicalSafetyRulesEnabled())) && !await HasIndependentAttestation(marId,request,token))
   return await ConflictBlock(marId,"emar.independent_witness_missing","The selected witness must sign in independently and approve this exact submission before it can be recorded.",token);
  if(outcome=="Administered"&&(profile.Value.Stock is null||profile.Value.Stock<request.DoseQuantity))return await ConflictBlock(marId,"emar.stock_shortage","Insufficient reconciled medication stock.",token);
  var id=Guid.NewGuid();var before=profile.Value.Stock;var after=outcome=="Administered"?before-request.DoseQuantity:before;
  await Exec("insert into emar_ledger(id,mar_record_id,medication_id,service_user_id,organization_id,branch_id,event_type,outcome,reason_code,reason_detail,prn_indication,dose_quantity,stock_before,stock_after,witness_user_id,witness_name,occurred_at,created_by_user_id,created_by,override_reason,override_evidence_reference,override_authoriser,submission_fingerprint,read_back_evidence,administration_safety_snapshot,administration_observations) values(@id,@mar,@medication,@person,@organization,@branch,@event,@outcome,@code,@detail,@prn,@dose,@before,@after,@witness,@witnessName,@occurred,@actorId,@actor,@overrideReason,@overrideEvidence,@overrideAuthoriser,@fingerprint,cast(@readBack as jsonb),cast(@formSafety as jsonb),cast(@observations as jsonb))",c=>{Add(c,"observations",request.Observations is null?null:System.Text.Json.JsonSerializer.Serialize(request.Observations));Add(c,"formSafety",formSafety is null?null:System.Text.Json.JsonSerializer.Serialize(formSafety));Add(c,"readBack",request.ReadBack is null?null:System.Text.Json.JsonSerializer.Serialize(request.ReadBack));Add(c,"fingerprint",SubmissionFingerprint(request));Add(c,"id",id);Add(c,"mar",marId);Add(c,"medication",mar.Value.Medication);Add(c,"person",mar.Value.Person);Add(c,"event",outcome switch {"Administered"=>"Administration","Omitted"=>"Omission","Refused"=>"Refusal","Held"=>"Held",_=>"NotRequired"});Add(c,"outcome",outcome);Add(c,"code",request.ReasonCode?.Trim()??"");Add(c,"detail",request.ReasonDetail?.Trim()??"");Add(c,"overrideReason",request.OverrideReason?.Trim()??"");Add(c,"overrideEvidence",request.OverrideEvidenceReference?.Trim()??"");Add(c,"overrideAuthoriser",request.OverrideAuthoriser?.Trim()??"");Add(c,"prn",request.PrnIndication?.Trim()??"");Add(c,"dose",outcome=="Administered"?request.DoseQuantity:null);Add(c,"before",before);Add(c,"after",after);Add(c,"witness",request.WitnessUserId);Add(c,"witnessName",witness.Name);Add(c,"occurred",occurred);},token);if(outcome=="Administered"){await Exec("update medication_safety_profiles set stock_on_hand=@after,updated_at=now() where medication_id=@medication and organization_id=@organization;insert into medication_stock_transactions(id,medication_id,organization_id,branch_id,transaction_type,quantity,balance_before,balance_after,reference,reason,witness_user_id,witness_name,mar_ledger_id,created_by_user_id,created_by) values(@stockId,@medication,@organization,@branch,'Administration',@quantity,@before,@after,@reference,'Dose administered',@witness,@witnessName,@ledger,@actorId,@actor)",c=>{Add(c,"stockId",Guid.NewGuid());Add(c,"medication",mar.Value.Medication);Add(c,"quantity",-request.DoseQuantity);Add(c,"before",before);Add(c,"after",after);Add(c,"reference",marId.ToString());Add(c,"witness",request.WitnessUserId);Add(c,"witnessName",witness.Name);Add(c,"ledger",id);},token);}var finalized=await Exec("update \"MedicationAdministrationRecords\" set \"AdministeredAt\"=@occurred,\"Outcome\"=@outcome,\"Notes\"=@notes where \"Id\"=@mar and \"Outcome\"='Scheduled'",c=>{Add(c,"occurred",occurred);Add(c,"outcome",outcome);Add(c,"notes",request.ReasonDetail?.Trim()??request.PrnIndication?.Trim()??"");Add(c,"mar",marId);},token);if(finalized!=1)throw new DBConcurrencyException("A terminal MAR outcome already exists.");if(outcome is "Omitted" or "Refused" or "Held" || outcome=="Administered"&&minutes>profile.Value.Window)await CreateEscalation(marId,id,outcome=="Administered"?"LateDose":outcome=="Held"?"HeldDose":"MissedDose",outcome is "Refused" or "Held"?"High":"Medium",outcome!="Administered"?$"{outcome}: {request.ReasonCode} - {request.ReasonDetail}":$"Dose recorded {minutes:0} minutes outside its window.",token);if(overrideRequired&&!(outcome=="Administered"&&minutes>profile.Value.Window))await CreateEscalation(marId,id,"HistoricalOverride","High",$"Historical recording override: {request.OverrideReason}. Evidence: {request.OverrideEvidenceReference}.",token);if(overrideRequired)Audit("emar.manager_override_recorded",marId);if(mar.Value.IsPrn&&outcome=="Administered")await CreateEscalation(marId,id,"PRNEffectReview","Medium",$"PRN effect review due in {profile.Value.EffectReview} minutes.",token,occurred.AddMinutes(profile.Value.EffectReview!.Value));Audit("emar.governed_outcome_recorded",marId);await db.SaveChangesAsync(token);
  await StoreIdempotentLedger("POST /api/phase1/emar-safety/mar/record",idempotencyKey,id,token);
  return CreatedAtAction(nameof(History),new{marId},new{id,outcome,stockAfter=after,serverRecordedAt=serverNow});
 }

 private bool SyntheticUatEnabled()=>EmarPilotGate.IsSyntheticUatEnabled(configuration,environment.EnvironmentName,tenant.OrganizationId,tenant.BranchId??(tenant.IsOrganizationWide?TenantDefaults.BranchId:Guid.Empty));
 private bool ClinicalSafetyRulesEnabled()=>configuration.GetValue<bool>("MedicationSafety:ClinicalSafetyApproved")||SyntheticUatEnabled();
 private bool ControlledDrugWorkflowRulesEnabled()=>configuration.GetValue<bool>("MedicationSafety:ControlledDrugWorkflowValidated")||
  SyntheticUatEnabled()&&configuration.GetValue<bool>("MedicationSafety:UatControlledDrugSimulationEnabled");
 private bool EmarProductionEnabled()=>EmarPilotGate.IsEnabledForScope(configuration,environment.EnvironmentName,tenant.OrganizationId,tenant.BranchId??(tenant.IsOrganizationWide?TenantDefaults.BranchId:Guid.Empty));
 private async Task<IActionResult> ConflictBlock(Guid id,string action,string message,CancellationToken token)=>await Block(id,action,message,StatusCodes.Status409Conflict,token);
 private async Task<IActionResult> Block(Guid id,string action,string message,int status,CancellationToken token){await AuditNow(action,id,token);return StatusCode(status,new{message});}
 private async Task AuditNow(string action,Guid id,CancellationToken token){Audit(action,id);await db.SaveChangesAsync(token);}
 private async Task CreateEscalation(Guid mar,Guid ledger,string type,string severity,string message,CancellationToken token,DateTimeOffset? dueAt=null)=>await Exec("insert into emar_escalations(id,mar_record_id,ledger_id,organization_id,branch_id,escalation_type,severity,message,owner,due_at) values(@id,@mar,@ledger,@organization,@branch,@type,@severity,@message,'Medication lead',@due)",c=>{Add(c,"id",Guid.NewGuid());Add(c,"mar",mar);Add(c,"ledger",ledger);Add(c,"type",type);Add(c,"severity",severity);Add(c,"message",message);Add(c,"due",dueAt);},token);
 private bool CanRecord(Guid worker)=>user.IsAdministrator||user.IsCareManager||user.IsCareCoordinator||(user.IsCareWorker&&user.CareWorkerId==worker);
 private async Task<bool> CurrentVisitAssignment(Guid marId,Guid person,Guid worker,CancellationToken token)
 {
  await using var command=await Command("""
   select exists(
    select 1 from "MedicationAdministrationRecords" mar
    join "Visits" visit on visit."Id"=mar."VisitId"
    where mar."Id"=@mar and mar."OrganizationId"=@organization and mar."BranchId"=@branch
      and visit."OrganizationId"=@organization and visit."BranchId"=@branch
      and visit."ServiceUserId"=@person and visit."CareWorkerId"=@worker
      and visit."Status"<>'Cancelled')
   """,token);
  Add(command,"mar",marId);Add(command,"person",person);Add(command,"worker",worker);
  return Convert.ToBoolean(await command.ExecuteScalarAsync(token));
 }
 private async Task<string?> MedicationAuthorization(Guid worker,string route,CancellationToken t){await using var c=await Command("select status,expires_at from worker_medication_authorizations where care_worker_id=@worker and organization_id=@organization and branch_id=@branch order by created_at desc limit 1",t);Add(c,"worker",worker);await using var r=await c.ExecuteReaderAsync(t);if(await r.ReadAsync(t)){var status=r.GetString(0);var expires=Date(r,1);if(status!="Authorized"||expires is not null&&expires<=DateTimeOffset.UtcNow)return "The assigned worker does not have current medication authorization.";}await r.DisposeAsync();await using var restriction=await Command("select exists(select 1 from worker_assignment_restrictions where care_worker_id=@worker and organization_id=@organization and status='Active' and restriction_type='Medication' and starts_at<=now() and (ends_at is null or ends_at>now()))",t);Add(restriction,"worker",worker);if(Convert.ToBoolean(await restriction.ExecuteScalarAsync(t)))return "The assigned worker has an active medication restriction.";await using var competency=await Command("select exists(select 1 from worker_competency_records where care_worker_id=@worker and organization_id=@organization and branch_id=@branch and status='Valid' and (expires_at is null or expires_at>now()) and (lower(competency)=lower('Medication administration') or lower(competency)=lower(@routeSkill) or lower(competency)=lower(@routeSkillAlt)))",t);Add(competency,"worker",worker);Add(competency,"routeSkill",$"Medication administration - {route}");Add(competency,"routeSkillAlt",$"{route} medication administration");return Convert.ToBoolean(await competency.ExecuteScalarAsync(t))?null:$"Current route-specific medication competency is required for {route} administration.";}
 private async Task<(Guid Medication,Guid Person,Guid Worker,DateTimeOffset Scheduled,string Outcome,bool IsPrn,string Route,int? ProfileVersion)?> Mar(Guid id,CancellationToken t){await using var c=await Command("select r.\"MedicationId\",m.\"ServiceUserId\",r.\"CareWorkerId\",r.\"ScheduledAt\",r.\"Outcome\",m.\"IsPrn\",m.\"Route\",r.\"MedicationProfileVersion\" from \"MedicationAdministrationRecords\" r join \"Medications\" m on m.\"Id\"=r.\"MedicationId\" where r.\"Id\"=@id and r.\"OrganizationId\"=@organization and r.\"BranchId\"=@branch",t);Add(c,"id",id);await using var r=await c.ExecuteReaderAsync(t);return await r.ReadAsync(t)?(r.GetGuid(0),r.GetGuid(1),r.GetGuid(2),r.GetFieldValue<DateTimeOffset>(3),r.GetString(4),r.GetBoolean(5),r.GetString(6),Int(r,7)):null;}
 private async Task<(string Indication,string Prescriber,DateTimeOffset? Start,DateTimeOffset? End,int Window,int? MaxPrn,int? MinInterval,int? EffectReview,decimal? Stock,bool Witness,DateTimeOffset? ReconciledAt,string ReconciledBy,string ReconciliationStatus,int Version)?> Profile(Guid id,CancellationToken t){await using var c=await Command("select indication,prescriber,start_date,end_date,dose_window_minutes,max_prn_doses_24h,min_prn_interval_minutes,prn_effect_review_minutes,stock_on_hand,requires_witness,last_reconciled_at,reconciled_by,reconciliation_status,profile_version from medication_safety_profiles where medication_id=@id and organization_id=@organization and branch_id=@branch for update",t);Add(c,"id",id);await using var r=await c.ExecuteReaderAsync(t);return await r.ReadAsync(t)?(r.GetString(0),r.GetString(1),Date(r,2),Date(r,3),r.GetInt32(4),Int(r,5),Int(r,6),Int(r,7),Decimal(r,8),r.GetBoolean(9),Date(r,10),r.GetString(11),r.GetString(12),r.GetInt32(13)):null;}
 private async Task<bool> DueMedicationChange(Guid medication,DateTimeOffset at,CancellationToken token){await using var c=await Command("select exists(select 1 from medication_change_requests where medication_id=@medication and organization_id=@organization and branch_id=@branch and status in ('Pending','Approved') and effective_at<=@at)",token);Add(c,"medication",medication);Add(c,"at",at);return Convert.ToBoolean(await c.ExecuteScalarAsync(token));}
 private async Task<bool> HasAppliedMedicationChange(Guid medication,CancellationToken token){await using var c=await Command("select exists(select 1 from medication_change_requests where medication_id=@medication and organization_id=@organization and branch_id=@branch and status='Applied')",token);Add(c,"medication",medication);return Convert.ToBoolean(await c.ExecuteScalarAsync(token));}
 private async Task<(int Count,DateTimeOffset? Last)> RecentPrn(Guid medication,DateTimeOffset at,CancellationToken t){await using var c=await Command("select count(*),max(occurred_at) from emar_ledger where medication_id=@medication and organization_id=@organization and event_type='Administration' and occurred_at>@from and occurred_at<=@at",t);Add(c,"medication",medication);Add(c,"from",at.AddHours(-24));Add(c,"at",at);await using var r=await c.ExecuteReaderAsync(t);await r.ReadAsync(t);return(r.GetInt32(0),r.IsDBNull(1)?null:r.GetFieldValue<DateTimeOffset>(1));}
 private async Task<(string? AllergyConflict,string? DuplicateConflict)> MedicationSafety(Guid medication,Guid person,CancellationToken t)
 {
  await using var c=await Command("select \"Name\",\"DmdCode\" from \"Medications\" where \"Id\"=@id and \"OrganizationId\"=@organization and \"BranchId\"=@branch",t);
  Add(c,"id",medication);
  await using var r=await c.ExecuteReaderAsync(t);
  if(!await r.ReadAsync(t))return("Medication is not accessible.",null);
  var name=r.GetString(0);var dmdCode=r.IsDBNull(1)?"":r.GetString(1);
  await r.DisposeAsync();
  await using var statusCommand=await Command("select status from service_user_allergy_status where service_user_id=@person and organization_id=@organization and branch_id=@branch",t);
  Add(statusCommand,"person",person);
  var status=await statusCommand.ExecuteScalarAsync(t) as string;
  if(status is null or "Unknown")return("Recorded allergy status is unknown or has not been clinically reviewed.",null);
  await using var allergyCommand=await Command("""
   select allergen from service_user_allergies
   where service_user_id=@person and organization_id=@organization and branch_id=@branch
     and clinical_status='Active' and verification_status='Verified'
     and allergen_type in ('Medicine','Ingredient')
     and (lower(allergen)=lower(@name) or (terminology_code<>'' and terminology_code=@dmdCode))
   limit 1
   """,t);
  Add(allergyCommand,"person",person);Add(allergyCommand,"name",name);Add(allergyCommand,"dmdCode",dmdCode);
  var conflict=await allergyCommand.ExecuteScalarAsync(t) as string;
  if(conflict is not null)return($"Medication conflicts with a verified active allergy or adverse reaction: {conflict}.",null);
  await using var pendingCommand=await Command("select count(*) from service_user_allergies where service_user_id=@person and organization_id=@organization and branch_id=@branch and clinical_status='Active' and verification_status='Unverified'",t);
  Add(pendingCommand,"person",person);
  if(Convert.ToInt64(await pendingCommand.ExecuteScalarAsync(t))>0)return("Active allergy records require clinical verification before administration.",null);
  await using var d=await Command("select count(*)::int from \"Medications\" m join medication_safety_profiles p on p.medication_id=m.\"Id\" where m.\"ServiceUserId\"=@person and m.\"OrganizationId\"=@organization and m.\"BranchId\"=@branch and m.\"Id\"<>@id and lower(m.\"Name\")=lower(@name) and p.reconciliation_status='Verified' and (p.end_date is null or p.end_date>now())",t);
  Add(d,"person",person);Add(d,"id",medication);Add(d,"name",name);
  var duplicates=Convert.ToInt32(await d.ExecuteScalarAsync(t));
  return(null,duplicates>0?$"Duplicate active medication requires reconciliation before administration: {name}.":null);
 }
 private static string SubmissionFingerprint(EmarRecordRequest request)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(request)));
 private async Task<object?> TryGetIdempotentLedger(string endpoint,string key,Guid marId,EmarRecordRequest request,CancellationToken t)
 {
  await using var c=await Command("select resource_id from api_idempotency_keys where organization_id=@organization and actor_user_id=@actorId and endpoint=@endpoint and idempotency_key=@key",t);Add(c,"endpoint",endpoint);Add(c,"key",key.Trim());
  var value=await c.ExecuteScalarAsync(t);if(value is not Guid id)return null;
  await using var ledger=await Command("select outcome,stock_after,mar_record_id,submission_fingerprint from emar_ledger where id=@id and organization_id=@organization and branch_id=@branch",t);Add(ledger,"id",id);
  await using var r=await ledger.ExecuteReaderAsync(t);if(!await r.ReadAsync(t))throw new DBConcurrencyException("The previous submission requires manager review before retrying.");
  if(r.GetGuid(2)!=marId||r.GetString(3)!=SubmissionFingerprint(request))throw new DBConcurrencyException("This retry key belongs to a different dose or submission. Review the recorded history; do not record the dose again.");
  return new{id,outcome=r.GetString(0),stockAfter=Decimal(r,1),replayed=true};
 }
 private async Task StoreIdempotentLedger(string endpoint,string key,Guid resource,CancellationToken t){await Exec("insert into api_idempotency_keys(id,organization_id,branch_id,actor_user_id,endpoint,idempotency_key,resource_type,resource_id) values(@id,@organization,@branch,@actorId,@endpoint,@key,'EmarLedger',@resource) on conflict(organization_id,actor_user_id,endpoint,idempotency_key) do nothing",c=>{Add(c,"id",Guid.NewGuid());Add(c,"endpoint",endpoint);Add(c,"key",key.Trim());Add(c,"resource",resource);},t);}
 private async Task<(string Name,string? Error)> Witness(Guid? id,bool required,string route,CancellationToken t)
 {
  if(id is null)return required?("","A verified witness is required."):("",null);
  if(id==user.UserId)return("","A user cannot witness their own administration.");
  var witness=await db.AppUsers.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id&&x.OrganizationId==tenant.OrganizationId&&x.IsActive,t);
  if(witness is null)return("","Witness must be an active user in the same organization.");
  if(user.CareWorkerId is not null&&witness.CareWorkerId==user.CareWorkerId)return("","A worker cannot witness their own administration using another account.");
  if(witness.BranchId is not null&&witness.BranchId!=(tenant.BranchId??TenantDefaults.BranchId))return("","Witness must be authorised for this branch.");
  if(witness.Role is not(UserRole.Administrator or UserRole.CareManager or UserRole.CareCoordinator or UserRole.CareWorker))return("","Witness must have an authorised medication staff role.");
  if(required)
  {
   if(witness.CareWorkerId is null)return("","Witness must have a linked care-worker profile and current medication competency.");
   await using var competency=await Command("select exists(select 1 from worker_competency_records where care_worker_id=@worker and organization_id=@organization and branch_id=@branch and status='Valid' and (expires_at is null or expires_at>now()) and (lower(competency)=lower('Medication administration') or lower(competency)=lower(@routeSkill) or lower(competency)=lower(@routeSkillAlt)))",t);
   Add(competency,"worker",witness.CareWorkerId.Value);Add(competency,"routeSkill",$"Medication administration - {route}");Add(competency,"routeSkillAlt",$"{route} medication administration");
   if(!Convert.ToBoolean(await competency.ExecuteScalarAsync(t)))return("","Witness does not have current competency for this medication route.");
  }
  return(witness.UserName,null);
 }
 private Task<List<object>> Ledger(Guid mar,CancellationToken t)=>Query("select id,event_type,outcome,reason_code,reason_detail,prn_indication,prn_effect,dose_quantity,stock_before,stock_after,witness_name,corrects_ledger_id,occurred_at,created_by,created_at,override_reason,override_evidence_reference,override_authoriser,read_back_evidence::text from emar_ledger where mar_record_id=@mar and organization_id=@organization order by created_at",c=>Add(c,"mar",mar),r=>(object)new{id=r.GetGuid(0),eventType=r.GetString(1),outcome=r.GetString(2),reasonCode=r.GetString(3),reasonDetail=r.GetString(4),prnIndication=r.GetString(5),prnEffect=r.GetString(6),doseQuantity=Decimal(r,7),stockBefore=Decimal(r,8),stockAfter=Decimal(r,9),witnessName=r.GetString(10),correctsLedgerId=r.IsDBNull(11)?null:(Guid?)r.GetGuid(11),occurredAt=r.GetFieldValue<DateTimeOffset>(12),createdBy=r.GetString(13),createdAt=r.GetFieldValue<DateTimeOffset>(14),overrideReason=r.GetString(15),overrideEvidenceReference=r.GetString(16),overrideAuthoriser=r.GetString(17),readBack=r.IsDBNull(18)?(System.Text.Json.JsonElement?)null:System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(r.GetString(18))},t);
 private Task<List<object>> Escalations(Guid mar,CancellationToken t)=>Query("select id,escalation_type,severity,status,message,owner,acknowledged_at,acknowledged_by,resolved_at,resolution,created_at,due_at from emar_escalations where mar_record_id=@mar and organization_id=@organization order by created_at",c=>Add(c,"mar",mar),r=>(object)new{id=r.GetGuid(0),escalationType=r.GetString(1),severity=r.GetString(2),status=r.GetString(3),message=r.GetString(4),owner=r.GetString(5),acknowledgedAt=Date(r,6),acknowledgedBy=r.GetString(7),resolvedAt=Date(r,8),resolution=r.GetString(9),createdAt=r.GetFieldValue<DateTimeOffset>(10),dueAt=Date(r,11)},t);
 private void Audit(string action,Guid id)=>db.AuditEvents.Add(new AuditEvent(Guid.NewGuid(),action,user.UserName,"MedicationAdministrationRecord",id,DateTimeOffset.UtcNow,tenant.OrganizationId,tenant.BranchId??TenantDefaults.BranchId));private static bool Missing(params string?[] v)=>v.Any(string.IsNullOrWhiteSpace);private static string Join(string? a,string? b)=>string.Join(" | ",new[]{a,b}.Where(x=>!string.IsNullOrWhiteSpace(x)).Select(x=>x!.Trim()));
 private async Task<int> Exec(string sql,Action<DbCommand> bind,CancellationToken t){await using var c=await Command(sql,t);bind(c);return await c.ExecuteNonQueryAsync(t);}private async Task<DbCommand> Command(string sql,CancellationToken t){var connection=db.Database.GetDbConnection();if(connection.State!=ConnectionState.Open)await connection.OpenAsync(t);var c=connection.CreateCommand();c.CommandText=sql;c.Transaction=db.Database.CurrentTransaction?.GetDbTransaction();Add(c,"organization",tenant.OrganizationId);Add(c,"branch",tenant.BranchId??TenantDefaults.BranchId);Add(c,"actor",user.UserName);Add(c,"actorId",user.UserId);return c;}private async Task<List<T>> Query<T>(string sql,Action<DbCommand> bind,Func<DbDataReader,T> map,CancellationToken t){await using var c=await Command(sql,t);bind(c);await using var r=await c.ExecuteReaderAsync(t);var list=new List<T>();while(await r.ReadAsync(t))list.Add(map(r));return list;}private static void Add(DbCommand c,string n,object? v){var p=c.CreateParameter();p.ParameterName=n;p.Value=v??DBNull.Value;c.Parameters.Add(p);}private static DateTimeOffset? Date(DbDataReader r,int i)=>r.IsDBNull(i)?null:r.GetFieldValue<DateTimeOffset>(i);private static int? Int(DbDataReader r,int i)=>r.IsDBNull(i)?null:r.GetInt32(i);private static decimal? Decimal(DbDataReader r,int i)=>r.IsDBNull(i)?null:r.GetDecimal(i);
}

public sealed record EmarRecordRequest(string Outcome,DateTimeOffset? OccurredAt,decimal DoseQuantity,string? ReasonCode,string? ReasonDetail,string? PrnIndication,Guid? WitnessUserId,string? OverrideReason,string? OverrideEvidenceReference=null,string? OverrideAuthoriser=null,EmarReadBackEvidence? ReadBack=null,EmarAdministrationObservations? Observations=null);
