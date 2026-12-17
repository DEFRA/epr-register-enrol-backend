using System.Text.Json.Serialization;

namespace EprRegisterEnrolBackend.AccreditationApplication.Models;

// The business-plan content fields shared by the live section and its snapshots.
internal interface IBusinessPlanFields
{
    int? NewInfrastructurePercent { get; set; }
    int? PriceSupportPercent { get; set; }
    int? BusinessCollectionsPercent { get; set; }
    int? CommunicationsPercent { get; set; }
    int? NewMarketsPercent { get; set; }
    int? NewUsesPercent { get; set; }
    int? OtherPercent { get; set; }

    string? NewInfrastructureDetail { get; set; }
    string? PriceSupportDetail { get; set; }
    string? BusinessCollectionsDetail { get; set; }
    string? CommunicationsDetail { get; set; }
    string? NewMarketsDetail { get; set; }
    string? NewUsesDetail { get; set; }
    string? OtherDetail { get; set; }
}

public class AccreditationApplicationBusinessPlan : IBusinessPlanFields
{
    public int? NewInfrastructurePercent { get; set; }
    public int? PriceSupportPercent { get; set; }
    public int? BusinessCollectionsPercent { get; set; }
    public int? CommunicationsPercent { get; set; }
    public int? NewMarketsPercent { get; set; }
    public int? NewUsesPercent { get; set; }
    public int? OtherPercent { get; set; }

    public string? NewInfrastructureDetail { get; set; }
    public string? PriceSupportDetail { get; set; }
    public string? BusinessCollectionsDetail { get; set; }
    public string? CommunicationsDetail { get; set; }
    public string? NewMarketsDetail { get; set; }
    public string? NewUsesDetail { get; set; }
    public string? OtherDetail { get; set; }

    public SectionStatus SectionStatus { get; set; } = SectionStatus.NotStarted;

    // Snapshotted on Submit and on each resubmit-after-query — never sent to the FE (RA-311 §6).
    [JsonIgnore]
    public List<BusinessPlanSnapshot> Versions { get; set; } = [];
}

public class BusinessPlanSnapshot : IBusinessPlanFields
{
    public int? NewInfrastructurePercent { get; set; }
    public int? PriceSupportPercent { get; set; }
    public int? BusinessCollectionsPercent { get; set; }
    public int? CommunicationsPercent { get; set; }
    public int? NewMarketsPercent { get; set; }
    public int? NewUsesPercent { get; set; }
    public int? OtherPercent { get; set; }

    public string? NewInfrastructureDetail { get; set; }
    public string? PriceSupportDetail { get; set; }
    public string? BusinessCollectionsDetail { get; set; }
    public string? CommunicationsDetail { get; set; }
    public string? NewMarketsDetail { get; set; }
    public string? NewUsesDetail { get; set; }
    public string? OtherDetail { get; set; }

    public DateTime VersionedAt { get; set; }

    // The one business-plan field list, used both to take a snapshot and to restore one, so a
    // field added to one direction cannot be missed by the other.
    public static BusinessPlanSnapshot From(
        AccreditationApplicationBusinessPlan bp,
        DateTime versionedAt
    )
    {
        var snapshot = new BusinessPlanSnapshot { VersionedAt = versionedAt };
        Copy(bp, snapshot);
        return snapshot;
    }

    public void ApplyTo(AccreditationApplicationBusinessPlan bp) => Copy(this, bp);

    private static void Copy(IBusinessPlanFields from, IBusinessPlanFields to)
    {
        to.NewInfrastructurePercent = from.NewInfrastructurePercent;
        to.PriceSupportPercent = from.PriceSupportPercent;
        to.BusinessCollectionsPercent = from.BusinessCollectionsPercent;
        to.CommunicationsPercent = from.CommunicationsPercent;
        to.NewMarketsPercent = from.NewMarketsPercent;
        to.NewUsesPercent = from.NewUsesPercent;
        to.OtherPercent = from.OtherPercent;
        to.NewInfrastructureDetail = from.NewInfrastructureDetail;
        to.PriceSupportDetail = from.PriceSupportDetail;
        to.BusinessCollectionsDetail = from.BusinessCollectionsDetail;
        to.CommunicationsDetail = from.CommunicationsDetail;
        to.NewMarketsDetail = from.NewMarketsDetail;
        to.NewUsesDetail = from.NewUsesDetail;
        to.OtherDetail = from.OtherDetail;
    }
}
