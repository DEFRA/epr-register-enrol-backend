using EprRegisterEnrolBackend.AccreditationApplication.Services;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Persistence;
using EprRegisterEnrolBackend.DomainModel.Versioning;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.DomainModel.Migration;

/// <summary>Results of the application created-at backfill process (RA-706).</summary>
public sealed record CreatedAtBackfillResult(int Filled, int LegacyMissing, int Conflicts);

/// <summary>
/// RA-706: Application versions written before the model held <c>createdAt</c> get it from the legacy
/// accreditation application, as a new version, so the model stands alone once legacy is no longer written.
/// </summary>
public sealed class ApplicationCreatedAtBackfill(
    IVersionedPersistence<ApplicationEntity> applications,
    IAccreditationApplicationPersistence legacy,
    ILogger<ApplicationCreatedAtBackfill> logger
)
{
    private const int MaxAttempts = 3;

    public async Task<CreatedAtBackfillResult> RunAsync(CancellationToken cancellationToken)
    {
        var candidates = await applications.Versions.FindAllCurrentAsync(
            Builders<ApplicationEntity>.Filter.Eq(a => a.CreatedAt, null)
                & ApplicationFields.Accreditations,
            cancellationToken: cancellationToken
        );

        var filled = 0;
        var missing = 0;
        var conflicts = 0;

        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var source = await legacy.GetByIdAsync(
                candidate.ReExOrganisationId,
                candidate.EntityId.ToString()
            );

            if (source is null)
            {
                logger.LogWarning(
                    "ApplicationCreatedAtBackfill: legacy document missing for {EntityId}",
                    candidate.EntityId
                );
                missing++;
                continue;
            }

            try
            {
                if (await FillAsync(candidate, source.CreatedAt, cancellationToken))
                {
                    filled++;
                }
            }
            catch (VersionConflictException)
            {
                conflicts++;
            }
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "ApplicationCreatedAtBackfill complete. "
                    + "Filled: {Filled}, LegacyMissing: {Missing}, Conflicts: {Conflicts}",
                filled,
                missing,
                conflicts
            );
        }

        return new CreatedAtBackfillResult(filled, missing, conflicts);
    }

    // Whoever wrote the version meanwhile need not have set createdAt (the status history backfill does not), so it is
    // read again. False when it turns out to be set already.
    private async Task<bool> FillAsync(
        ApplicationEntity application,
        DateTime createdAt,
        CancellationToken cancellationToken
    )
    {
        for (var attempt = 1; attempt < MaxAttempts; attempt++)
        {
            try
            {
                await WriteAsync(application, createdAt, cancellationToken);
                return true;
            }
            catch (VersionConflictException)
            {
                var current = await applications.Versions.GetCurrentAsync(
                    application.EntityId,
                    cancellationToken: cancellationToken
                );
                if (current is null || current.CreatedAt is not null)
                {
                    return false;
                }

                application = current;
            }
        }

        // The last attempt: a conflict now is the caller's to count.
        await WriteAsync(application, createdAt, cancellationToken);
        return true;
    }

    private Task WriteAsync(ApplicationEntity application, DateTime createdAt, CancellationToken cancellationToken)
    {
        application.CreatedAt = createdAt;
        return applications.UpdateAsync<AccreditationDetails>(
            application,
            application.Version,
            new ChangeInfo { Reason = ChangeReason.CreatedAtBackfilled },
            cancellationToken: cancellationToken
        );
    }
}

/// <summary>
/// RA-706: Background service that triggers the application created-at backfill.
/// Failure to run does not crash the backend as it is idempotent and will retry on next restart.
/// </summary>
public sealed class ApplicationCreatedAtBackfillService(
    IServiceProvider services,
    ILogger<ApplicationCreatedAtBackfillService> logger
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var backfill = services.GetRequiredService<ApplicationCreatedAtBackfill>();
            await backfill.RunAsync(stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogError(ex, "ApplicationCreatedAtBackfillService: backfill failed");
        }
    }
}
