using AiCare.Application;
using AiCare.Application.FamilyPortal;
using AiCare.Domain;
using AiCare.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AiCare.Api;

[ApiController]
[Authorize(Policy = "Phase1User")]
[Route("api/family/service-users/{serviceUserId:guid}/documents")]
public sealed class FamilyDocumentDownloadController(
    IFamilyPortalService familyPortal,
    IFamilyPortalQueryService familyQueries,
    CareDbContext db,
    ITenantContext tenant,
    ICurrentUserContext currentUser,
    IConfiguration configuration,
    IHttpClientFactory httpClientFactory) : ControllerBase
{
    [HttpGet("{documentId:guid}/download-url")]
    public async Task<IActionResult> GetDownloadUrl(Guid serviceUserId, Guid documentId, CancellationToken cancellationToken)
    {
        if (!currentUser.IsFamilyMember || currentUser.FamilyMemberId is null) return Forbid();

        try
        {
            await familyPortal.EnsurePermissionAsync(
                tenant.OrganizationId,
                currentUser.FamilyMemberId.Value,
                serviceUserId,
                FamilyPermissions.ViewDocuments,
                cancellationToken);

            var shared = await familyQueries.GetDocumentsAsync(
                tenant.OrganizationId,
                currentUser.FamilyMemberId.Value,
                serviceUserId,
                cancellationToken);
            if (!shared.Any(item => item.Id == documentId)) return NotFound();

            var document = await db.Documents.AsNoTracking().FirstOrDefaultAsync(item =>
                item.Id == documentId &&
                item.ServiceUserId == serviceUserId &&
                item.OrganizationId == tenant.OrganizationId &&
                item.Category != "Withdrawn" &&
                !db.DocumentLifecycleEvents.Any(lifecycle => lifecycle.DocumentId == item.Id),
                cancellationToken);
            if (document is null) return NotFound();

            if (!document.StoragePath.StartsWith("supabase://", StringComparison.OrdinalIgnoreCase))
                return Conflict(new { message = "This document is not stored in cloud storage and cannot be opened through the Family Portal." });

            var signedUrl = await PrivateDocumentSigning.CreateAsync(document.StoragePath, configuration, httpClientFactory, cancellationToken);
            db.AuditEvents.Add(new AuditEvent(Guid.NewGuid(), "family.document_download_url_issued",
                currentUser.UserName, "Document", documentId, DateTimeOffset.UtcNow,
                document.OrganizationId, document.BranchId));
            await db.SaveChangesAsync(cancellationToken);
            Response.Headers.CacheControl = "no-store";
            return Ok(new { provider = "Supabase", url = signedUrl, expiresInSeconds = 900 });
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }
    }

}
