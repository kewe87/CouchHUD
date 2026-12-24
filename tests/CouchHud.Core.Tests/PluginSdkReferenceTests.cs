using System.IO.Compression;
using System.Security.Cryptography;
using CouchHud.Core.Plugins;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace CouchHud.Core.Tests;

/// <summary>A package whose code references a newer CouchHud.Sdk than the running one is refused before anything is unpacked.</summary>
[Collection("Language")]
public class PluginSdkReferenceTests : IDisposable
{
    private const string Folder = "CouchHud.Plugin.Ref";
    private static readonly Version Running = typeof(CouchHud.Sdk.SdkVersion).Assembly.GetName().Version!;
    private static readonly Version Newer = new(Running.Major, Running.Minor, Running.Build + 1, 0);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "couchhud-sdkref-" + Guid.NewGuid().ToString("N"));

    public PluginSdkReferenceTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static byte[] Compile(string assembly, string code, params MetadataReference[] references)
    {
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var compilation = CSharpCompilation.Create(assembly, [CSharpSyntaxTree.ParseText(code)], [core, .. references],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        var result = compilation.Emit(image);
        Assert.True(result.Success, string.Join("; ", result.Diagnostics));
        return image.ToArray();
    }

    /// <summary>A plugin DLL built against a stand-in CouchHud.Sdk of the given version.</summary>
    private static byte[] Plugin(Version sdk)
    {
        var stub = Compile("CouchHud.Sdk", $"[assembly: System.Reflection.AssemblyVersion(\"{sdk}\")] namespace CouchHud.Sdk {{ public class Stub {{ }} }}");
        return Compile(Folder, "public class P : CouchHud.Sdk.Stub { }", MetadataReference.CreateFromImage(stub));
    }

    private string Package(Version sdk)
    {
        var path = Path.Combine(_dir, $"{sdk}.zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using var entry = zip.CreateEntry($"{Folder}/{Folder}.dll").Open();
        entry.Write(Plugin(sdk));
        return path;
    }

    private static string Sha(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static CatalogEntry Entry(string sha) =>
        new("ref", "Ref", "", null, CatalogKind.Plugin, "2.0.0", null, "https://example.com/r.zip", sha, null, null, Folder, "https://example.com/i.json", null);

    private CatalogService Service() => new(new HttpClient(), _dir, () => [], () => false);

    private void AssertRefusal(CatalogException ex)
    {
        Assert.Contains(Newer.ToString(3), ex.Message);
        Assert.Contains(CatalogRules.AppVersion.ToString(), ex.Message);
    }

    [Fact]
    public void A_newer_sdk_reference_is_refused_and_nothing_is_unpacked()
    {
        var zip = Package(Newer);
        AssertRefusal(Assert.Throws<CatalogException>(() => Service().Install(Entry(Sha(zip)), zip, null, Sha(zip))));
        Assert.False(Directory.Exists(Path.Combine(_dir, "plugins", Folder)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_check_applies_with_and_without_a_statement(bool legacy)
    {
        AssertRefusal(Assert.Throws<CatalogException>(() => PluginLint.CheckZip(Package(Newer), PluginOrigin.ThirdParty, [], legacy: legacy)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void The_same_or_an_older_reference_is_installed(int offset)
    {
        var sdk = new Version(Running.Major, Running.Minor + offset, Running.Build, 0);
        var zip = Package(sdk);
        PluginLint.CheckZip(zip, PluginOrigin.ThirdParty, []);
        Service().Install(Entry(Sha(zip)), zip, null, Sha(zip));
        Assert.True(File.Exists(Path.Combine(_dir, "plugins", Folder, Folder + ".dll")));
    }

    [Fact]
    public void An_update_with_a_newer_reference_leaves_the_installed_version_alone()
    {
        var installed = Path.Combine(_dir, "plugins", Folder);
        Directory.CreateDirectory(installed);
        var dll = Path.Combine(installed, Folder + ".dll");
        File.WriteAllText(dll, "installed");
        var zip = Package(Newer);
        AssertRefusal(Assert.Throws<CatalogException>(() => Service().Install(Entry(Sha(zip)), zip, null, Sha(zip), updateOnly: true)));
        Assert.Equal("installed", File.ReadAllText(dll));
        Assert.Single(Directory.GetFiles(installed));
        Assert.Null(new PluginTrust(_dir).PendingFor(Folder));
        Assert.Empty(new CatalogRegistry(_dir).Read());
    }
}
