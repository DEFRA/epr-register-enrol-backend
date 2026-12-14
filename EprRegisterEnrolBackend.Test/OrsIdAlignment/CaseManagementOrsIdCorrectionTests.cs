using EprRegisterEnrolBackend.OrsIdAlignment;
using FluentAssertions;

namespace EprRegisterEnrolBackend.Test.OrsIdAlignment;

// RA-867 review: the id of one call to Case Management, which takes at most 100 characters.
public class CaseManagementOrsIdCorrectionTests
{
    private const string Standard = "0f8fad5b-d9cb-469f-a165-70867728950e";

    [Theory]
    [InlineData(Standard)]
    [InlineData("{0f8fad5b-d9cb-469f-a165-70867728950e}")]
    [InlineData("0F8FAD5BD9CB469FA16570867728950E")]
    [InlineData("{0x0f8fad5b,0xd9cb,0x469f,{0xa1,0x65,0x70,0x86,0x77,0x28,0x95,0x0e}}")]
    public void CallId_StartsWithTheAlignmentIdInStandardForm_AndFitsCaseManagementsLimit(string sentAs)
    {
        var callId = CaseManagementOrsIdCorrection.CallId(sentAs);

        callId.Should().StartWith(Standard + ".");
        callId.Should().HaveLength(69);
    }

    [Fact]
    public void CallId_IsNewForEveryCall() =>
        CaseManagementOrsIdCorrection.CallId(Standard).Should().NotBe(CaseManagementOrsIdCorrection.CallId(Standard));
}
