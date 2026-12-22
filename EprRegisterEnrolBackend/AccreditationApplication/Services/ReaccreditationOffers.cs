using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.Config;

namespace EprRegisterEnrolBackend.AccreditationApplication.Services;

/// <summary>
/// RA-928: the one accreditation year the manage page offers an operator to apply for, if any,
/// ported from the frontend's <c>applicationOffer</c> (RA-765) so the offer and the seed share
/// <see cref="ReaccreditationRule"/>. This year (<see cref="CurrentYear"/>, override included),
/// then next year. For each year, as the seed: Continue when its live application is Saved or
/// Started; not offered when it is any other live status; with no live application, Start only
/// when the rule makes the year a re-accreditation (never a first application, and never when the
/// latest earlier approval has no number to renew).
/// </summary>
/// <remarks>
/// The live application is the seed's (<see
/// cref="IAccreditationApplicationPersistence.GetLiveByRegistrationAsync"/>: the newest that is
/// not Withdrawn or Rejected), looked up before the rule as the seed does, so Continue is offered
/// exactly when the seed would return a draft. Like the seed and the rule, the glass recycling
/// process is not matched.
/// </remarks>
public sealed class ReaccreditationOffers(
    IAccreditationApplicationPersistence persistence,
    ReaccreditationRule rule,
    TimeProvider clock,
    IConfiguration configuration
)
{
    public async Task<ReaccreditationOfferResponse> FindAsync(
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
                return new ReaccreditationOfferResponse(offer, thisYear);
        }
        return new ReaccreditationOfferResponse(null, thisYear);
    }

    private async Task<ReaccreditationOffer?> OfferForAsync(
        string organisationId,
        string registrationId,
        MaterialType materialType,
        int year
    )
    {
        var live = await persistence.GetLiveByRegistrationAsync(
            organisationId,
            registrationId,
            materialType,
            year
        );
        if (live is not null)
            return live.ApplicationStatus is ApplicationStatus.Saved or ApplicationStatus.Started
                ? new ReaccreditationOffer(year, ReaccreditationOfferAction.Continue)
                : null;

        var decision = await rule.DecideAsync(organisationId, registrationId, materialType, year);
        return decision.Kind switch
        {
            ReaccreditationKind.Reaccreditation => new ReaccreditationOffer(
                year,
                ReaccreditationOfferAction.Start
            ),
            ReaccreditationKind.FirstApplication or ReaccreditationKind.NotAllowed => null,
            _ => throw new InvalidOperationException(
                $"Unknown re-accreditation kind {decision.Kind}."
            ),
        };
    }
}

public enum ReaccreditationOfferAction
{
    Start,
    Continue,
}

public sealed record ReaccreditationOffer(int Year, ReaccreditationOfferAction Action);

/// <summary>
/// The offer endpoint's body: <c>{ "offer": null, "thisYear": 2027 }</c> when no year is offered.
/// <c>ThisYear</c> is the backend's current year (override included) the offer counts from, so the
/// frontend can warn when its own differs.
/// </summary>
public sealed record ReaccreditationOfferResponse(ReaccreditationOffer? Offer, int ThisYear);
