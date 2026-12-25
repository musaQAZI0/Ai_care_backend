using AiCare.Application;
using AiCare.Application.CarePlans;
using AiCare.Application.FamilyPortal;
using AiCare.Application.Accounting;
using AiCare.Infrastructure.Accounting;
using AiCare.Application.Email;
using AiCare.Infrastructure.Email;
using AiCare.Application.Accounts;
using AiCare.Infrastructure.Accounts;
using AiCare.Application.Sms;
using AiCare.Infrastructure.Sms;
using Amazon;
using Amazon.SQS;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AiCare.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, string connectionString)
    {
        services.AddScoped<DocumentStorageCleanupInterceptor>();
        services.AddDbContext<CareDbContext>((serviceProvider, options) =>
            options
                .UseNpgsql(connectionString, postgres => postgres.EnableRetryOnFailure(
                    maxRetryCount: 3,
                    maxRetryDelay: TimeSpan.FromSeconds(2),
                    errorCodesToAdd: null))
                .AddInterceptors(serviceProvider.GetRequiredService<DocumentStorageCleanupInterceptor>()));
        services.AddHostedService<ProductionConfigurationValidationService>();
        services.AddHostedService<RenderTestPatientSeeder>();
        services.AddScoped<IIntegrationAdapter, SandboxIntegrationAdapter>();
        services.AddHostedService<IntegrationJobWorker>();
        services.AddHostedService<InvoiceOverdueWorker>();
        services.AddHostedService<AccountingOutboxWorker>();
        services.AddHostedService<EmailQueueWorker>();
        services.AddSingleton<IAmazonSQS>(serviceProvider =>
        {
            var configuration = serviceProvider.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
            var region = configuration["EmailQueue:Region"] ?? configuration["AWS_REGION"] ?? "eu-west-2";
            return new AmazonSQSClient(RegionEndpoint.GetBySystemName(region));
        });
        services.AddHttpClient<IResendEmailClient, ResendEmailClient>(client =>
            client.Timeout = TimeSpan.FromSeconds(30)).RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect=false });
        services.AddHttpClient<ITwilioSmsTestSender, TwilioSmsTestSender>(client =>
            client.Timeout = TimeSpan.FromSeconds(20));
        services.AddHttpClient<AiCare.Application.Maps.IPostcodeLookupProvider, AiCare.Infrastructure.Maps.PostcodesIoLookupProvider>(client => client.Timeout=TimeSpan.FromSeconds(9));
        services.AddHttpClient("ReadinessStorage", client => client.Timeout=TimeSpan.FromSeconds(4))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect=false });
        services.AddHttpClient("PrivateDocumentStorage", client => client.Timeout=TimeSpan.FromSeconds(30)).RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect=false });
        services.AddScoped<IEmailProvider>(sp => sp.GetRequiredService<IResendEmailClient>());
        services.AddScoped<IEmailDeliveryStore, EmailDeliveryStore>();
        services.AddScoped<TrackedEmailDelivery>();
        services.AddScoped<EmailRecoveryStore>();
        services.AddHostedService<EmailRecoveryWorker>();
        services.AddScoped<IResendWebhookProcessor, ResendWebhookProcessor>();
        services.AddScoped<IAccountingProvider, SageAccountingProvider>();
        services.AddSingleton<IDocumentMalwareScanner, BasicDocumentMalwareScanner>();
        services.AddScoped<IProductionAlertStore, ProductionAlertStore>();
        services.AddSingleton<IProductionAlertSink, DurableProductionAlertSink>();
        services.AddHostedService<ProductionAlertDeliveryWorker>();
        services.AddScoped<BrowserPushStore>();
        services.AddSingleton<IBrowserPushTransport, FirebaseBrowserPushTransport>();
        services.AddHostedService<BrowserPushDeliveryWorker>();
        services.AddHttpClient("ProductionAlerts",client=>client.Timeout=TimeSpan.FromSeconds(10)).RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(()=>new HttpClientHandler { AllowAutoRedirect=false });
        services.AddSingleton<IStartupFilter, ApiSecurityHardeningStartupFilter>();
        services.AddSingleton<IStartupFilter, ProductionMonitoringStartupFilter>();
        services.AddSingleton<IStartupFilter, DocumentUploadSecurityStartupFilter>();

        services.AddScoped<ICareRepository, EfCoreCareRepository>();
        services.AddScoped<IContextualAuthorization, ContextualAuthorizationService>();
        services.AddScoped<ICarePlanLifecycleStore, CarePlanLifecycleStore>();
        services.AddScoped<ICarePlanLifecycleService, CarePlanLifecycleService>();
        services.AddScoped<IFamilyPortalStore, FamilyPortalStore>();
        services.AddScoped<IFamilyPortalService, FamilyPortalService>();
        services.AddScoped<IFamilyPortalQueryStore, FamilyPortalQueryStore>();
        services.AddScoped<IFamilyPortalQueryService, FamilyPortalQueryService>();
        services.AddScoped<IFamilyInvitationEmailSender, SqsFamilyInvitationEmailSender>();
        services.AddScoped<IAccountInvitationStore, AccountInvitationStore>();
        services.AddScoped<IAccountInvitationService, AccountInvitationService>();
        services.AddScoped<AccountInvitationReissueService>();
        services.AddScoped<IAccountInvitationEmailSender, SqsAccountInvitationEmailSender>();
        return services;
    }
}
