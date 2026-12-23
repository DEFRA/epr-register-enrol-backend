using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.AccreditationChanges;
using FluentAssertions;

namespace EprRegisterEnrolBackend.Test.AccreditationChanges;

/// <summary>
/// RA-856: the queried-item rules for an ORS update: its answers sit beside what it proposes, are worked out over it,
/// and are folded into it when it is granted.
/// </summary>
public class QueriedUpdateItemRulesTests
{
    private static OverseasSiteModel Site() =>
        new()
        {
            SiteId = 1,
            OrsId = "001",
            SiteName = "Site",
            AddressLine1 = "1 Rue",
            TownOrCity = "Paris",
            Country = "France",
            ContactName = "Contact",
            ContactEmail = "c@example.com",
            ContactPhone = "0100",
            RepatriatedLoads = "Returned.",
            InterimSites =
            [
                new InterimSiteModel
                {
                    SiteId = 11,
                    SiteNumber = "011",
                    Country = "France",
                    SiteName = "Interim",
                    AddressLine1 = "2 Rue",
                    TownOrCity = "Lyon",
                    ContactName = "Interim Contact",
                    ContactEmail = "i@example.com",
                    ContactPhone = "0200",
                },
            ],
        };

    private static ChangeRequestSite Update(bool registered = false, List<InterimSiteChange>? interimChanges = null)
    {
        var proposed = new OverseasSiteDetails
        {
            SiteName = "Renamed",
            AddressLine1 = "1 Rue",
            TownOrCity = "Paris",
            ContactName = "New Contact",
            ContactEmail = "c@example.com",
            ContactPhone = "0100",
            RepatriatedLoads = "Returned.",
        };
        return new ChangeRequestSite
        {
            ChangeType = AccreditationChangeRequest.UpdateOverseasSiteChangeType,
            SiteId = 1,
            OrsId = "001",
            SiteName = "Site",
            Selected = registered ? false : null,
            Previous = proposed with { SiteName = "Site", ContactName = "Contact" },
            Proposed = proposed,
            InterimSiteChanges = interimChanges ?? [],
        };
    }

    private static InterimSiteDetails Interim(string name) =>
        new()
        {
            Country = "France",
            SiteName = name,
            AddressLine1 = "2 Rue",
            TownOrCity = "Lyon",
            ContactName = "Interim Contact",
            ContactEmail = "i@example.com",
            ContactPhone = "0200",
        };

    [Fact]
    public void BaseSite_OfAnUpdate_IsTheOrsWithItsProposedDetailsOverIt_AndLeavesTheOrsAlone()
    {
        var site = Site();

        var baseSite = QueriedItemRules.BaseSite(Update(), site)!;

        baseSite.SiteName.Should().Be("Renamed");
        baseSite.ContactName.Should().Be("New Contact");
        baseSite.Country.Should().Be("France");
        site.SiteName.Should().Be("Site");
        site.ContactName.Should().Be("Contact");
    }

    [Fact]
    public void BaseSite_OfAnyOtherItem_IsTheOrsItself()
    {
        var site = Site();
        var add = new ChangeRequestSite { SiteId = 1, SiteName = "Site" };

        QueriedItemRules.BaseSite(add, site).Should().BeSameAs(site);
        QueriedItemRules.BaseSite(Update(), null).Should().BeNull();
    }

    [Fact]
    public void Apply_OverAnUpdatesBase_DropsAnAnswerThatIsWhatTheUpdateProposes()
    {
        var item = Update();

        QueriedItemRules.Apply(
            item.Answers,
            new PatchQueriedSiteRequest { SiteName = "Renamed", ContactName = "Corrected Contact" },
            QueriedItemRules.BaseSite(item, Site())!
        );

        item.Answers.SiteName.Should().BeNull();
        item.Answers.ContactName.Should().Be("Corrected Contact");
        item.Proposed!.ContactName.Should().Be("New Contact");
    }

    [Fact]
    public void ARegisteredUpdate_HasNoRejectedLoadsOrBesToAnswer()
    {
        QueriedItemRules.HasNoAccreditationAnswers(Update(registered: true)).Should().BeTrue();
        QueriedItemRules.HasNoAccreditationAnswers(Update()).Should().BeFalse();
        QueriedItemRules
            .EditableOrsFieldsOf(Update(registered: true), [])
            .Should()
            .NotContain([QueriedItemRules.RejectedLoadsArrangements, ChangeRequestRules.BesEvidence]);
        QueriedItemRules
            .EditableOrsFieldsOf(Update(), [])
            .Should()
            .Contain([QueriedItemRules.RejectedLoadsArrangements, ChangeRequestRules.BesEvidence]);
    }

    [Fact]
    public void FoldUpdateAnswers_WritesTheAnswersOverTheProposal_AndIsIdempotent()
    {
        var item = Update();
        item.Answers.SiteName = "Corrected";
        item.Answers.ContactPhone = "";
        item.Answers.RejectedLoadsArrangements = "By sea.";

        QueriedItemRules.FoldUpdateAnswers(item, Site());
        QueriedItemRules.FoldUpdateAnswers(item, Site());

        item.Proposed!.SiteName.Should().Be("Corrected");
        item.Proposed.ContactPhone.Should().BeNull("a blank optional answer clears it");
        item.Proposed.RepatriatedLoads.Should().Be("By sea.");
        item.Proposed.ContactName.Should().Be("New Contact", "an unanswered detail keeps the proposal");
        item.Answers.SiteName.Should().Be("Corrected", "the answers stay as the operator gave them");
    }

    // RA-935: the accreditation answers a response adds (the ORS holding none) are not folded into the proposal: they stay
    // in the answers, where the update's grant takes them from.
    [Fact]
    public void FoldUpdateAnswers_LeavesAddedAccreditationAnswersInTheAnswers_ForTheGrant()
    {
        var item = Update();
        item.Answers.BaselCodes = ["B3011", "A1181"];
        item.Answers.OperationCodes = ["R3"];
        item.Answers.ConditionsOfExport = false;
        var site = Site();

        QueriedItemRules.FoldUpdateAnswers(item, site);
        var granted = UpdateOverseasSiteRules.AnswersToGrant(site, item.Answers);

        granted.BaselCodes.Should().Equal("B3011", "A1181");
        granted.OperationCodes.Should().Equal("R3");
        granted.ConditionsOfExport.Should().BeFalse();
    }

    // RA-856 AC02B: an interim site's answered country and recycling operations are folded into the update's change to it.
    [Fact]
    public void FoldUpdateAnswers_WritesAnAnsweredCountryAndOperationsIntoTheChangeToAnInterimSite()
    {
        var item = Update(
            interimChanges:
            [
                new InterimSiteChange
                {
                    Action = InterimSiteChangeAction.Change,
                    InterimSiteId = 11,
                    Previous = Interim("Interim"),
                    Proposed = Interim("Interim Renamed"),
                },
            ]
        );
        item.Answers.InterimSites.Add(
            new ChangeRequestInterimSiteAnswers { SiteId = 11, Country = "Belgium", OperationCodes = ["R12", "R4"] }
        );

        QueriedItemRules.FoldUpdateAnswers(item, Site());

        var proposed = item.InterimSiteChanges.Single().Proposed!;
        proposed.Country.Should().Be("Belgium");
        proposed.OperationCodes.Should().Equal("R12", "R4");
        proposed.SiteName.Should().Be("Interim Renamed");
    }

    [Fact]
    public void RemoveInterimSite_ReplacesTheUpdatesChange_AndUndoingItBringsTheChangeBack()
    {
        var item = Update(
            interimChanges:
            [
                new InterimSiteChange
                {
                    Action = InterimSiteChangeAction.Change,
                    InterimSiteId = 11,
                    Previous = Interim("Interim"),
                    Proposed = Interim("Interim Renamed"),
                },
            ]
        );
        item.Query = new ItemQuery { QueryNote = "Query" };

        QueriedItemRules.RemoveInterimSite(item, Site().InterimSites[0]);

        var removal = item.InterimSiteChanges.Single();
        removal.Action.Should().Be(InterimSiteChangeAction.Remove);
        removal.InQueryResponse.Should().BeTrue();
        QueriedItemRules.InterimStructureChanges(item).Should().Equal("interimSiteRemoved[11]");

        QueriedItemRules.RemoveOrUndo(item, removal.ChangeId).Should().BeTrue();

        item.InterimSiteChanges.Single().Action.Should().Be(InterimSiteChangeAction.Change);
        item.InterimSiteChanges.Single().Proposed!.SiteName.Should().Be("Interim Renamed");
        QueriedItemRules.InterimStructureChanges(item).Should().BeEmpty();
    }

    [Fact]
    public void RemoveOrUndo_OfAnUnknownChange_IsFalse_AndOfARemovalTheUpdateMade_IsFalse()
    {
        var removal = new InterimSiteChange
        {
            Action = InterimSiteChangeAction.Remove,
            InterimSiteId = 11,
            Previous = Interim("Interim"),
        };
        var item = Update(interimChanges: [removal]);
        item.Query = new ItemQuery { QueryNote = "Query" };

        QueriedItemRules.RemoveOrUndo(item, Guid.NewGuid()).Should().BeFalse();
        QueriedItemRules.RemoveOrUndo(item, removal.ChangeId).Should().BeFalse("the update's own removal is not the response's");
        item.InterimSiteChanges.Should().ContainSingle();
    }

    [Fact]
    public void StartNewRound_MakesTheLastResponsesChangesTheRegulators()
    {
        var item = Update(
            interimChanges:
            [
                new InterimSiteChange { Action = InterimSiteChangeAction.Add, Proposed = Interim("Added"), InQueryResponse = true },
            ]
        );
        item.Query = new ItemQuery { QueryNote = "Query" };

        QueriedItemRules.StartNewRound(item);

        item.InterimSiteChanges.Single().InQueryResponse.Should().BeFalse();
        QueriedItemRules.InterimStructureChanges(item).Should().BeEmpty();
    }

    [Fact]
    public void FoldUpdateAnswers_WithNoAnswers_ChangesNothing()
    {
        var item = Update();
        var before = item.Proposed;

        QueriedItemRules.FoldUpdateAnswers(item, Site());

        item.Proposed.Should().Be(before);
        item.InterimSiteChanges.Should().BeEmpty();
    }

    [Fact]
    public void FoldUpdateAnswers_WritesAnAnswerToAnInterimSiteTheUpdateChangesIntoItsProposal()
    {
        var change = new InterimSiteChange
        {
            Action = InterimSiteChangeAction.Change,
            InterimSiteId = 11,
            Previous = Interim("Interim"),
            Proposed = Interim("Interim, renamed"),
        };
        var item = Update(interimChanges: [change]);
        item.Answers.InterimSites.Add(new ChangeRequestInterimSiteAnswers { SiteId = 11, ContactName = "Answered" });

        QueriedItemRules.FoldUpdateAnswers(item, Site());

        item.InterimSiteChanges.Should().ContainSingle();
        change.Proposed!.SiteName.Should().Be("Interim, renamed");
        change.Proposed.ContactName.Should().Be("Answered");
    }

    [Fact]
    public void FoldUpdateAnswers_TurnsAnAnswerToAnUntouchedInterimSiteIntoAChangeToIt()
    {
        var item = Update();
        item.Answers.InterimSites.Add(new ChangeRequestInterimSiteAnswers { SiteId = 11, SiteName = "Answered" });

        QueriedItemRules.FoldUpdateAnswers(item, Site());
        QueriedItemRules.FoldUpdateAnswers(item, Site());

        var change = item.InterimSiteChanges.Should().ContainSingle().Subject;
        change.Action.Should().Be(InterimSiteChangeAction.Change);
        change.InterimSiteId.Should().Be(11);
        change.Previous!.SiteName.Should().Be("Interim");
        change.Proposed!.SiteName.Should().Be("Answered");
    }

    [Fact]
    public void FoldUpdateAnswers_IgnoresAnAnswerToAnInterimSiteTheUpdateRemoves()
    {
        var item = Update(
            interimChanges: [new InterimSiteChange { Action = InterimSiteChangeAction.Remove, InterimSiteId = 11 }]
        );
        item.Answers.InterimSites.Add(new ChangeRequestInterimSiteAnswers { SiteId = 11, SiteName = "Answered" });

        QueriedItemRules.FoldUpdateAnswers(item, Site());

        item.InterimSiteChanges.Should().ContainSingle().Which.Action.Should().Be(InterimSiteChangeAction.Remove);
    }

    [Fact]
    public void FoldUpdateAnswers_LeavesAnyOtherItemAlone()
    {
        var add = new ChangeRequestSite { SiteId = 1, SiteName = "Site" };
        add.Answers.SiteName = "Answered";

        QueriedItemRules.FoldUpdateAnswers(add, Site());

        add.Proposed.Should().BeNull();
        add.InterimSiteChanges.Should().BeEmpty();
    }
}
