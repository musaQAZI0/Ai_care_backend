-- Synthetic Reports UAT resolution fixture only. Run the entire transaction.
-- Represents a previously corrected DOB issue; does not claim the scan found it.
-- Preserves source records and all existing issue/audit history.
begin;
do $uat$
declare
  org constant uuid := 'c01ae5f9-1a67-464d-a700-d480f12a6401';
  branch constant uuid := 'f505ffb6-dc8f-43b7-998f-c83035e7458d';
  person uuid;
  issue uuid := gen_random_uuid();
begin
  perform pg_advisory_xact_lock(hashtextextended('reports-quality-uat:' || org,0));
  select "Id" into strict person from "ServiceUsers"
    where "OrganizationId"=org and "BranchId"=branch
      and "FullName" like 'UAT-TT-Client-A%' and "DateOfBirth" is not null
    order by "Id" limit 1;
  if not exists(select 1 from data_quality_issues where organization_id=org
      and branch_id=branch and entity_id=person and rule_key='missing-person-dob'
      and status in ('Open','Investigating')) then
    insert into data_quality_issues(id,organization_id,branch_id,rule_key,entity_type,
      entity_id,severity,status,description,owner,due_at)
    values(issue,org,branch,'missing-person-dob','ServiceUser',person,
      'High','Open','Synthetic Reports UAT fixture '||issue||': DOB was previously corrected; verify source before resolving.',
      'UAT Data steward',now()+interval '7 days');
  end if;
end
$uat$;
commit;
