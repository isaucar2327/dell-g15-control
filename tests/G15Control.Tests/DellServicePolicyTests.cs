using G15Control.Core.Constants;
using Xunit;

namespace G15Control.Tests;

public sealed class DellServicePolicyTests
{
    [Theory]
    [InlineData("DellTechHub")]
    [InlineData("AWCCService")]
    [InlineData("DellClientManagementService")]
    [InlineData("delltechhub")]
    public void ManagedDellServices_AreAllowed(string serviceName)
    {
        Assert.True(DellServicePolicy.IsAllowedToManage(serviceName));
        Assert.False(DellServicePolicy.IsProtectedIntelService(serviceName));
    }

    [Theory]
    [InlineData("ipfsvc")]
    [InlineData("IPFSVC")]
    [InlineData("ipf_uf")]
    [InlineData("ipf_helper")]
    [InlineData("dptftcs")]
    [InlineData("DPTFTCS")]
    public void ProtectedIntelThermalServices_AreStrictlyForbidden(string serviceName)
    {
        Assert.True(DellServicePolicy.IsProtectedIntelService(serviceName));
        Assert.False(DellServicePolicy.IsAllowedToManage(serviceName));
    }

    [Theory]
    [InlineData("WinDefend")]
    [InlineData("vgc")]
    [InlineData("Power")]
    [InlineData("")]
    public void UnrelatedSystemServices_AreNotAllowed(string serviceName)
    {
        Assert.False(DellServicePolicy.IsAllowedToManage(serviceName));
    }
}
