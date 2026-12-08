using ClashTray.App;
using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class EndpointCapabilityPolicyTests
{
    [TestMethod]
    public void EverySingleAndPairedCapabilityHonorsReadOnlyAndMissingPermissions()
    {
        EndpointCapability[] flags = Enum.GetValues<EndpointCapability>().Where(flag => flag != EndpointCapability.None).ToArray();
        foreach (EndpointCapability first in flags)
        {
            foreach (EndpointCapability second in flags)
            {
                EndpointCapability required = first | second;
                Assert.IsTrue(EndpointCapabilityPolicy.Allows(true, required, required));
                Assert.IsFalse(EndpointCapabilityPolicy.Allows(false, required, required));
                Assert.IsFalse(EndpointCapabilityPolicy.Allows(true, required & ~first, required));
                Assert.IsFalse(EndpointCapabilityPolicy.Allows(true, required & ~second, required));
            }
        }
    }

    [TestMethod]
    public void ReadOnlyControllerDisallowsActionsEvenWhenCapabilityIsPresent()
    {
        Assert.IsFalse(EndpointCapabilityPolicy.Allows(
            false,
            EndpointCapability.RefreshProvider,
            EndpointCapability.RefreshProvider));
    }

    [TestMethod]
    public void MissingCapabilityDisallowsActionsAfterAnOperationCompletes()
    {
        Assert.IsFalse(EndpointCapabilityPolicy.Allows(
            true,
            EndpointCapability.SwitchProxy,
            EndpointCapability.RefreshProvider));
    }

    [TestMethod]
    public void WritableControllerRequiresAllRequestedFlags()
    {
        EndpointCapability required = EndpointCapability.ObserveRules | EndpointCapability.ObserveProviders;

        Assert.IsFalse(EndpointCapabilityPolicy.Allows(true, EndpointCapability.ObserveRules, required));
        Assert.IsTrue(EndpointCapabilityPolicy.Allows(true, required, required));
    }
}
