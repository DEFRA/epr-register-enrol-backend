using System.Text.Json;
using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;
using MongoDB.Driver;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

// In-memory IChangeRequestPersistence with the same contract as the Mongo one: one InProgress request per
// organisation, registration, material and kind (RA-659, RA-497; a request without a registration id is outside the rule) and
// optimistic concurrency on Version. Stores deep copies so a test can't pass by mutating the object an endpoint handed
// back.
public class FakeChangeRequestPersistence : IChangeRequestPersistence
{
    private readonly Lock _lock = new();
    private readonly List<AccreditationChangeRequest> _requests = [];

    public IReadOnlyList<AccreditationChangeRequest> All
    {
        get
        {
            lock (_lock)
                return _requests.Select(Copy).ToList();
        }
    }

    public void Seed(AccreditationChangeRequest request)
    {
        lock (_lock)
            _requests.Add(Copy(request));
    }

    public void Clear()
    {
        lock (_lock)
            _requests.Clear();
    }

    public Task<AccreditationChangeRequest?> GetDraftAsync(
        string organisationId,
        string applicationId,
        CancellationToken ct = default
    )
    {
        lock (_lock)
        {
            var draft = _requests.Find(r =>
                r.OrganisationId == organisationId
                && r.ApplicationId == applicationId
                && r.Status == ChangeRequestStatus.InProgress
            );
            return Task.FromResult(draft is null ? null : Copy(draft));
        }
    }

    public Task<List<AccreditationChangeRequest>> ListAsync(
        string organisationId,
        string applicationId,
        CancellationToken ct = default
    )
    {
        lock (_lock)
            return Task.FromResult(
                _requests
                    .Where(r => r.OrganisationId == organisationId && r.ApplicationId == applicationId)
                    .OrderByDescending(r => r.CreatedAt)
                    .Select(Copy)
                    .ToList()
            );
    }

    public Task<List<AccreditationChangeRequest>> ListForRegistrationAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        CancellationToken ct = default
    )
    {
        lock (_lock)
            return Task.FromResult(
                _requests
                    .Where(r =>
                        r.OrganisationId == organisationId
                        && r.RegistrationId == registrationId
                        && r.MaterialType == materialType
                    )
                    .OrderByDescending(r => r.CreatedAt)
                    .Select(Copy)
                    .ToList()
            );
    }

    public Task<AccreditationChangeRequest?> GetDraftForRegistrationAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        CancellationToken ct = default
    )
    {
        lock (_lock)
        {
            var draft = _requests.Find(r =>
                r.OrganisationId == organisationId
                && r.RegistrationId == registrationId
                && r.MaterialType == materialType
                && r.Status == ChangeRequestStatus.InProgress
                && !r.IsTonnageBandUpgrade
            );
            return Task.FromResult(draft is null ? null : Copy(draft));
        }
    }

    // The one-draft index: another InProgress request for the same organisation, registration and material, of the same
    // kind (RA-497: ORS changes or a tonnage band upgrade).
    private bool AnotherDraftFor(AccreditationChangeRequest request) =>
        request.Status == ChangeRequestStatus.InProgress
        && request.RegistrationId is not null
        && _requests.Exists(r =>
            r.RequestId != request.RequestId
            && r.OrganisationId == request.OrganisationId
            && r.RegistrationId == request.RegistrationId
            && r.MaterialType == request.MaterialType
            && r.Status == ChangeRequestStatus.InProgress
            && r.IsTonnageBandUpgrade == request.IsTonnageBandUpgrade
        );

    public Task<AccreditationChangeRequest?> GetByCaseManagementWorkItemIdAsync(
        Guid workItemId,
        CancellationToken ct = default,
        IClientSessionHandle? session = null
    )
    {
        lock (_lock)
        {
            var request = _requests.Find(r =>
                r.Sites.Exists(s => s.CaseManagementWorkItemId == workItemId)
            );
            return Task.FromResult(request is null ? null : Copy(request));
        }
    }

    public Task<bool> InsertAsync(AccreditationChangeRequest request, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (AnotherDraftFor(request))
                return Task.FromResult(false);
            _requests.Add(Copy(request));
            return Task.FromResult(true);
        }
    }

    /// <summary>
    /// Makes an update fail as a lost race (another writer moved the version) when it returns true
    /// for the request being saved.
    /// </summary>
    public Func<AccreditationChangeRequest, bool>? LoseUpdateWhen { get; set; }

    public int UpdateCount { get; private set; }

    public Task<bool> UpdateAsync(
        AccreditationChangeRequest request,
        CancellationToken ct = default,
        IClientSessionHandle? session = null
    )
    {
        // As the Mongo driver does, a cancelled token fails the write before it is made.
        ct.ThrowIfCancellationRequested();
        lock (_lock)
        {
            UpdateCount++;
            if (LoseUpdateWhen?.Invoke(request) == true)
                return Task.FromResult(false);
            var index = _requests.FindIndex(r =>
                r.RequestId == request.RequestId && r.Version == request.Version
            );
            if (index < 0)
                return Task.FromResult(false);
            if (AnotherDraftFor(request))
                return Task.FromResult(false);
            request.Version++;
            request.UpdatedAt = DateTime.UtcNow;
            _requests[index] = Copy(request);
            return Task.FromResult(true);
        }
    }

    public Task<bool> DeleteDraftAsync(
        AccreditationChangeRequest request,
        CancellationToken ct = default
    )
    {
        lock (_lock)
            return Task.FromResult(
                _requests.RemoveAll(r =>
                    r.RequestId == request.RequestId
                    && r.Version == request.Version
                    && r.Status == ChangeRequestStatus.InProgress
                ) == 1
            );
    }

    private static AccreditationChangeRequest Copy(AccreditationChangeRequest request) =>
        JsonSerializer.Deserialize<AccreditationChangeRequest>(JsonSerializer.Serialize(request))!;
}
