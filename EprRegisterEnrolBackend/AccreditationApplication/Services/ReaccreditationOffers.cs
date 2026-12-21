using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.Config;

namespace EprRegisterEnrolBackend.AccreditationApplication.Services;

/// <summary>
/// RA-928: the one accreditation year the manage page offers an operator to apply for, if any,
/// ported from the frontend's <c>applicationOffer</c> (RA-765) so the offer and the seed share
/// <see cref="ReaccreditationRule"/>. This year (<see cref="CurrentYear"/>, override included),
/// then next year; a year is offered only as a re-accreditation (never a first application, and
/// never when the latest earlier approval has no number to renew). Continue when its live
/// application is Saved or Started, Start when it has none, otherwise the year is not offered.
/// </summary>
/// <remarks>
/// The live application is the seed's (<see
/// cref="IAccreditationApplicationPersistence.GetLiveByRegistrationAsync"/>: the newest that is
/// not Withdrawn or Rejected), so Continue is offered exactly when the seed would return a draft.
/// Like the seed and the rule, the glass recycling process is not matched.
/// </remarks>
public sealed class ReaccreditationOffers(
    IAccreditationApplicationPersistence persistence,
    ReaccreditationRule rule,
    TimeProvider clock,
    IConfiguration configuration
)
{
    public async Task<ReaccreditationOffer?> FindAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType
    )
    {
        var thisYear = CurrentYear.Now(clock, configuration);
        foreach (var year in new[] { thisYear, thisYear + 1 })
        {
            var offer = await OfferForAsync(organisationId, registrationId, materialType, year);
            if (offer is not null)
                return offer;
        }
        return null;
    }

    private async Task<ReaccreditationOffer?> OfferForAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        int year
    )
    {
        var decision = await rule.DecideAsync(organisationId, registrationId, materialType, year);
        var offered = decision.Kind switch
        {
            ReaccreditationKind.Reaccreditation => true,
            ReaccreditationKind.FirstApplication or ReaccreditationKind.NotAllowed => false,
            _ => throw new InvalidOperationException(
                $"Unknown re-accreditation kind {decision.Kind}."
            ),
        };
        if (!offered)
            return null;

        var live = await persistence.GetLiveByRegistrationAsync(
            organisationId,
            registrationId,
            materialType,
            year
        );
        return live?.ApplicationStatus switch
        {
            null => new ReaccreditationOffer(year, ReaccreditationOfferAction.Start),
            ApplicationStatus.Saved or ApplicationStatus.Started => new ReaccreditationOffer(
                year,
                ReaccreditationOfferAction.Continue
            ),
            _ => null,
        };
    }
}

public enum ReaccreditationOfferAction
{
    Start,
    Continue,
}

public sealed record ReaccreditationOffer(int Year, ReaccreditationOfferAction Action);

/// <summary>The offer endpoint's body: <c>{ "offer": null }</c> when no year is offered.</summary>
public sealed record ReaccreditationOfferResponse(ReaccreditationOffer? Offer);
