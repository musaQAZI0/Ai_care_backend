# Azido calendar retention implementation

Local implementation branch: `storage/azido-retention-enforcement`, based on deployed storage fix `7a137c6`.

## Behavior

- Calendar policies use `CalendarYears`, `StartEvent=CareClosure` and an approval reference; the existing integer-day fields remain for compatibility. Calendar policies currently support `CareRecords` and `DispositionAction=Review` only.
- `GET /api/phase1/data-governance/service-users/{id}/retention` is restricted to governance staff and the accessible person's tenant/branch.
- Calendar eligibility uses the UTC anniversary of the recorded discharge date. Leap-day anniversaries follow .NET calendar arithmetic (February 28 in non-leap years). Eight years is not represented as 2,920 elapsed days.
- Active/unknown care status, missing/future closure, resumed admission, recorded visits/notes/observations/incidents after closure, open incidents, unavailable or overdue policy, legal holds, and unavailable hold infrastructure block review eligibility. A person under 18 at closure requires a separate schedule.
- Reaching the anniversary permits review only. It does not authorize anonymisation, deletion, object purge or removal of audit history. The anonymisation endpoint now requires retention permission and rejects review-only policies. No automatic disposal worker is introduced.
- This does not detect every possible form of later operational use or implement a complete review/approval case-management workflow. Operators must establish the true end of use and record exceptions before any future disposal workflow is authorized.

## Migration and release

Migration `20261222140000_AddCalendarCareRetention` adds nullable structured calendar fields and a PostgreSQL shape constraint, preserving legacy rows. It rejects destructive down migration. Apply only through an approved release with a database backup, schema review and populated synthetic rehearsal. Normal startup must not apply pending migrations automatically.

There is no deployed activation in this increment. Deployment without the migration would break retention-policy reads. Keep this candidate separate from main until the hosting/migration procedure and rollback are ready. An application rollback can retain the added nullable fields; do not drop approval metadata.

The Azido synthetic account's normal login still returns `mfaEnrollmentRequired=true`; no token from that incomplete sign-in was used for tenant mutation. Do not disable MFA or apply Azido's policy to UAT Timetable Lab as a substitute.

## Backup activation prerequisites

The approved policy calls for database **and** document backup coverage. Supabase database backups do not contain Storage object bytes: https://supabase.com/docs/guides/platform/backups .

No approved encrypted off-site archive destination or its credentials are configured locally, and Render deployment controls are not connected. Local `restic`/Docker commands were not available during inspection. Existing local recovery drills prove synthetic recovery behavior, not a scheduled archive service.

Before enabling daily runs, supply an approved destination, retained-key recovery arrangement, permitted storage region, host/scheduler access and scoped database/object read credentials through the secret manager. Decide exact archive lifecycle semantics: 14 days readily accessible plus five calendar months of archive storage is not the same as keeping five monthly snapshots. Configure coverage/failure alerts and validate a real scheduled run and coordinated recovery before declaring the service active.

No new paid resources, recurring external jobs, deletion schedules or secret values are created by this candidate.

## Verified candidate evidence

Candidate commit: `d3be174` (implementation and initial release notes). The combined focused run passed 28/28 checks; the subsequently expanded PostgreSQL retention regression passed 1/1. These are overlapping runs, not 29 distinct tests. Evidence is in `tmp/integration-verification-20261222/calendar-retention-combined.log` and `calendar-retention-expanded.log` in the parent workspace. All records were synthetic.

## Remaining activation checklist

- Hosting operator: identify the authorized schema-migration procedure and capture a recoverable database backup before applying `20261222140000_AddCalendarCareRetention`. Rehearse against a synthetic database, then release compatible application code. Preserve the added columns during any application rollback.
- Azido administrator: complete normal MFA enrollment at the application sign-in page. Recheck `/api/auth/me` against the intended synthetic Azido organization before saving any policy. Do not use an enrollment-pending token.
- Policy owner: supply the actual approval reference, review date, named owner and applicable tenant/branch. Do not copy synthetic approval text into a real policy.
- Backup owner: identify the approved archive provider/repository, region and scheduler host. Configure scoped credentials in the hosting secret manager, with an independently recoverable encryption key. Do not send credentials in chat.
- Operations: demonstrate one scheduled database-plus-object backup, failure alert delivery, exact archive lifecycle, and a coordinated synthetic restore with access/audit checks. Record measured recovery time and data-loss window for owner acceptance.

No hosting access, archive destination or MFA completion was inferred from local test success. Automated backup activation and live retention sign-off remain open.