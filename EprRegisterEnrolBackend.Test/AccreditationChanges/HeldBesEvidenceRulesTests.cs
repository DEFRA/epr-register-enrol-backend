using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;
using FluentAssertions;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

/// <summary>RA-676: evidence a withdrawn ORS holds counts for adding it again only while it is clean and unchanged.</summary>
public class HeldBesEvidenceRulesTests
{
    private static OverseasSiteModel Withdrawn(string scan = "Clean") =>
        new()
        {
            SiteId = 1,
            SiteName = "ORS",
            Country = "India",
            ConditionsOfExport = false,
            Selected = false,
            ValidTo = "2026-01-01",
            HeldBesCountry = "India",
            HeldBesConditionsOfExport = false,
            BesEvidence = new BesEvidenceModel
            {
                BesEvidenceUploads =
                [
                    new BesEvidenceFileModel { FileId = "f1", Filename = "a.pdf", ScanStatus = scan, S3Key = "k" },
                ],
            },
        };

    private static ChangeRequestSiteAnswers Same => new() { ConditionsOfExport = false };

    [Fact]
    public void CountsWhenCountryAndConditionsAreUnchanged() =>
        ChangeRequestRules.HeldBesEvidenceCounts(Withdrawn(), Same).Should().BeTrue();

    [Fact]
    public void DoesNotCountWhenCountryChanged() =>
        ChangeRequestRules
            .HeldBesEvidenceCounts(Withdrawn(), new ChangeRequestSiteAnswers { Country = "Brazil", ConditionsOfExport = false })
            .Should()
            .BeFalse();

    [Fact]
    public void DoesNotCountWhenConditionsOfExportChanged() =>
        ChangeRequestRules
            .HeldBesEvidenceCounts(Withdrawn(), new ChangeRequestSiteAnswers { ConditionsOfExport = true })
            .Should()
            .BeFalse();

    [Fact]
    public void DoesNotCountAnUnscannedFile() =>
        ChangeRequestRules.HeldBesEvidenceCounts(Withdrawn("Pending"), Same).Should().BeFalse();

    [Fact]
    public void DoesNotCountOnAnApprovedOrs()
    {
        var site = Withdrawn();
        site.Selected = true;
        site.ValidTo = null;
        ChangeRequestRules.HeldBesEvidenceCounts(site, Same).Should().BeFalse();
    }
}
