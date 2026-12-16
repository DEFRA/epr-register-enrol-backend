using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Migration;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.DomainModel.ReadModel;

/// <summary>
/// RA-497: a granted accreditation application's Accreditation in the domain model, read outside any transaction. Only
/// with <see cref="DomainModelConfig.DualWrite"/> on, when the write paths keep the model in step with legacy (the
/// model's stores exist only then); with it off nothing is read and <see cref="Enabled"/> is false.
/// </summary>
public sealed class ModelAccreditations(IOptions<DomainModelConfig> config, IServiceProvider services)
{
    /// <summary>Whether the model is read at all: DomainModel:DualWrite is on.</summary>
    public bool Enabled => config.Value.DualWrite;

    /// <summary>
    /// The current version of the application's Accreditation, as a grant loads it (<see cref="FindAsync"/>); null
    /// when the model holds neither, or when <see cref="Enabled"/> is false.
    /// </summary>
    public async Task<AccreditationEntity?> FindCurrentAsync(
        ObjectId applicationId,
        CancellationToken cancellationToken = default
    ) => Enabled ? (await FindAsync(Stores, applicationId, null, cancellationToken)).Accreditation : null;

    /// <summary>
    /// Every version of the application's Accreditation, oldest first; null when the model doesn't hold it, or when
    /// <see cref="Enabled"/> is false.
    /// </summary>
    public async Task<IReadOnlyList<AccreditationEntity>?> FindVersionsAsync(
        ObjectId applicationId,
        CancellationToken cancellationToken = default
    ) =>
        await FindCurrentAsync(applicationId, cancellationToken) is { } current
            ? await Stores.Accreditations.Versions.GetVersionsAsync(current.EntityId, null, cancellationToken)
            : null;

    /// <summary>
    /// Whether the model holds the application (its group is migrated) but no Accreditation for it, as after a
    /// recorded migration conflict: a write that needs the Accreditation would fail. False when the application is not
    /// in the model yet, as the unit of work migrates its group first, which builds an approved application's
    /// Accreditation; and false when <see cref="Enabled"/> is false.
    /// </summary>
    public async Task<bool> LacksAccreditationAsync(
        ObjectId applicationId,
        CancellationToken cancellationToken = default
    ) =>
        Enabled
        && await FindAsync(Stores, applicationId, null, cancellationToken) is
        {
            Application: not null,
            Accreditation: null,
        };

    private ApplicationGroupStores Stores => services.GetRequiredService<ApplicationGroupStores>();

    /// <summary>
    /// The application's current version in the model and its Accreditation: the one the application points at, else
    /// the one it approved (unique on applicationId). Either is null when the model doesn't hold it.
    /// </summary>
    internal static async Task<(ApplicationEntity? Application, AccreditationEntity? Accreditation)> FindAsync(
        ApplicationGroupStores stores,
        ObjectId applicationId,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    )
    {
        var application = await stores.Applications.Versions.FindCurrentAsync(
            Builders<ApplicationEntity>.Filter.Eq(a => a.EntityId, applicationId),
            session,
            cancellationToken
        );
        return (
            application,
            application is null ? null : await FindAsync(stores, application, session, cancellationToken)
        );
    }

    /// <summary>The Accreditation the application points at, else the one it approved (unique on applicationId).</summary>
    /// <exception cref="InvalidOperationException">The application is not an accreditation application.</exception>
    internal static async Task<AccreditationEntity?> FindAsync(
        ApplicationGroupStores stores,
        ApplicationEntity application,
        IClientSessionHandle? session,
        CancellationToken cancellationToken
    ) =>
        (
            application.AsAccreditation().AccreditationId is { } accreditationId
                ? await stores.Accreditations.Versions.GetCurrentAsync(accreditationId, session, cancellationToken)
                : null
        )
        ?? await stores.Accreditations.Versions.FindCurrentAsync(
            Builders<AccreditationEntity>.Filter.Eq(a => a.ApplicationId, application.EntityId),
            session,
            cancellationToken
        );
}
