namespace EprRegisterEnrolBackend.AccreditationApplication.Adapters;

/// <summary>
/// RA-928: what an exporter accreditation lookup does when ReEx answers 404 for the
/// accreditation's overseas sites (ORS-A). Any other ORS-A failure fails the lookup either way.
/// </summary>
public enum OverseasSitesNotFound
{
    /// <summary>
    /// ReEx holds no overseas sites for the accreditation: the lookup succeeds with none and
    /// logs a warning. What a seed wants, so the operator adds the sites on the application.
    /// </summary>
    NoSites,

    /// <summary>
    /// The lookup fails NotFound. The RA-794 IsNewSite scanner wants this, so a site it can't
    /// check against ReEx is refused rather than taken as new.
    /// </summary>
    Fail,
}
