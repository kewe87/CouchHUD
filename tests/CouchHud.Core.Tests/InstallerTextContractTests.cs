namespace CouchHud.Core.Tests;

/// <summary>
/// The texts the installer shows before it starts (InfoBeforeFile in CouchHud.iss) keep their UTF-8 byte order mark: without it Inno Setup
/// reads a text file as ANSI, and umlauts and typographic characters come out broken.
/// </summary>
public sealed class InstallerTextContractTests
{
    private static string Root()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CouchHud.slnx"))) dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("repository root not found");
    }

    [Theory]
    [InlineData("info-de.txt")]
    [InlineData("info-en.txt")]
    public void The_installer_text_starts_with_the_utf8_byte_order_mark(string name)
    {
        var bytes = File.ReadAllBytes(Path.Combine(Root(), "installer", name));

        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3).ToArray());
    }
}
