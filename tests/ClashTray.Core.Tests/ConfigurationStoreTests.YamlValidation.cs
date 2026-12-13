using System.Text;

namespace ClashTray.Core.Tests;

public sealed partial class ConfigurationStoreTests
{
    [TestMethod]
    public void ValidateYamlAcceptsMihomoConfiguration()
    {
        ConfigurationStore.ValidateYaml("mixed-port: 7890\nmode: rule\n"u8);
    }

    [TestMethod]
    [DataRow("https://example.invalid/profile")]
    [DataRow("# mixed-port: 7890\n")]
    [DataRow("error:\n  rules: []\n")]
    [DataRow("rules: []\n- MATCH,DIRECT\n")]
    public void ImportRejectsTextWithoutAMihomoRootOrWithAnInvalidSequence(string text)
    {
        Assert.ThrowsExactly<InvalidDataException>(() => ConfigurationStore.ValidateYaml(Encoding.UTF8.GetBytes(text)));
    }

    [TestMethod]
    public void ValidateYamlRejectsEmptyContent()
    {
        Assert.ThrowsExactly<InvalidDataException>(() => ConfigurationStore.ValidateYaml(ReadOnlySpan<byte>.Empty));
    }

    [TestMethod]
    public void ValidateYamlRejectsInvalidUtf8()
    {
        Assert.ThrowsExactly<InvalidDataException>(() =>
            ConfigurationStore.ValidateYaml(new byte[]
            {
                (byte)'m', (byte)'i', (byte)'x', (byte)'e', (byte)'d',
                (byte)'-', (byte)'p', (byte)'o', (byte)'r', (byte)'t', (byte)':', 0xFF
            }));
    }
}
