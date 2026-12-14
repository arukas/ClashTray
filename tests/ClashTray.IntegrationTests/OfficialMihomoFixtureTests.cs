namespace ClashTray.IntegrationTests;

[TestClass]
public sealed class OfficialMihomoFixtureTests
{
    [TestMethod]
    public void LocalPayloadCannotBeSelectedWithoutThePinnedArchive()
    {
        Assert.IsNull(OfficialMihomoTestSupport.SelectPackagedExecutable(null, null, null));
        Assert.ThrowsExactly<InvalidDataException>(() =>
            OfficialMihomoTestSupport.SelectPackagedExecutable(null, null, "stale.exe"));
        Assert.ThrowsExactly<InvalidDataException>(() =>
            OfficialMihomoTestSupport.SelectPackagedExecutable(null, "staged.exe", null));
    }
}
