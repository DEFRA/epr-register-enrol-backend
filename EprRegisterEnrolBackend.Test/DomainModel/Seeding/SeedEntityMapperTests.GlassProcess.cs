using EprRegisterEnrolBackend.AccreditationApplication.Models;
using EprRegisterEnrolBackend.DomainModel.Entities;
using EprRegisterEnrolBackend.DomainModel.Seeding;

namespace EprRegisterEnrolBackend.Test.DomainModel.Seeding;

// RA-765: ReEx's process is taken whenever it gives one, and a glass registration keeps the one it holds when not.
public partial class SeedEntityMapperTests
{
    [Theory]
    [InlineData(MaterialType.Glass, GlassRecyclingProcess.Remelt, null, GlassRecyclingProcess.Remelt)]
    [InlineData(
        MaterialType.Glass,
        GlassRecyclingProcess.Remelt,
        GlassRecyclingProcess.Other,
        GlassRecyclingProcess.Other
    )]
    [InlineData(MaterialType.Glass, null, GlassRecyclingProcess.Remelt, GlassRecyclingProcess.Remelt)]
    [InlineData(MaterialType.Glass, null, null, null)]
    [InlineData(MaterialType.Plastic, GlassRecyclingProcess.Remelt, null, null)]
    public void ApplyToRegistration_GlassProcess(
        MaterialType material,
        GlassRecyclingProcess? held,
        GlassRecyclingProcess? fromReEx,
        GlassRecyclingProcess? expected
    )
    {
        var target = new RegistrationEntity { Material = MaterialType.Glass, GlassRecyclingProcess = held };
        var dto = Dto();
        dto.GlassRecyclingProcess = fromReEx;

        SeedEntityMapper.ApplyTo(target, dto, "reg-1", material);

        Assert.Equal(expected, target.GlassRecyclingProcess);
    }
}
