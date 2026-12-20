using KoboLibrary.Services.Kobo;
using Xunit;

namespace KoboLibrary.Tests;

/// <summary>Tests purs et locaux de l'identification du périphérique Kobo
/// (fichier .kobo\version, dossier synthétique) — aucune Kobo réelle.</summary>
public class KoboDeviceIdentityTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "kobolibrary-device-identity-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public void ParseurLitSerieFirmwareEtBuild()
    {
        var identity = KoboDeviceIdentityParser.ParseVersionFile(
            "P365692007761,4.9.77,4.46.23852,00000000-0000-0000-0000-000000000000\n");

        Assert.Equal("P365692007761", identity.SerialNumber);
        Assert.Equal("4.9.77", identity.FirmwareVersion);
        Assert.Equal("4.46.23852", identity.FirmwareBuild);
    }

    [Fact]
    public void ParseurTolereContenuAbsentOuInattendu()
    {
        Assert.Equal(new KoboDeviceIdentityInfo("", "", ""), KoboDeviceIdentityParser.ParseVersionFile(null));
        Assert.Equal(new KoboDeviceIdentityInfo("", "", ""), KoboDeviceIdentityParser.ParseVersionFile("   \n"));
        Assert.Equal(new KoboDeviceIdentityInfo("", "", ""), KoboDeviceIdentityParser.ParseVersionFile("sans-version-ni-serie?"));
    }

    [Fact]
    public void InspectionDunDossierSynthetiqueLitIdentiteEtBase()
    {
        var kobo = Path.Combine(_root, ".kobo");
        Directory.CreateDirectory(kobo);
        File.WriteAllText(Path.Combine(kobo, "KoboReader.sqlite"), "");
        File.WriteAllText(Path.Combine(kobo, "version"), "P365692007761,4.9.77,4.46.23852,00000000");

        var info = KoboDeviceDetector.TryInspectRoot(_root, "KOBOeReader", "FAT32");

        Assert.NotNull(info);
        Assert.Equal("KOBOeReader", info!.VolumeLabel);
        Assert.Equal("FAT32", info.FileSystem);
        Assert.Equal("P365692007761", info.SerialNumber);
        Assert.Equal("4.9.77", info.FirmwareVersion);
        Assert.Equal("4.46.23852", info.FirmwareBuild);
        Assert.Equal("4.9.77 (build 4.46.23852)", info.FirmwareLabel);
        Assert.EndsWith(Path.Combine(".kobo", "KoboReader.sqlite"), info.DatabasePath);
        Assert.Contains("P365692007761", info.IdentitySummary);
        Assert.Contains("4.9.77", info.IdentitySummary);
    }

    [Fact]
    public void DossierSansBaseKoboNestPasDetecte()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".kobo"));

        Assert.Null(KoboDeviceDetector.TryInspectRoot(_root, "KOBOeReader", "FAT32"));
        Assert.Null(KoboDeviceDetector.TryInspectRoot("", "KOBOeReader", "FAT32"));
    }

    [Fact]
    public void VersionAbsenteLaisseChampsVidesSansInvention()
    {
        var kobo = Path.Combine(_root, ".kobo");
        Directory.CreateDirectory(kobo);
        File.WriteAllText(Path.Combine(kobo, "KoboReader.sqlite"), "");

        var info = KoboDeviceDetector.TryInspectRoot(_root, "KOBOeReader", "FAT32");

        Assert.NotNull(info);
        Assert.Equal("", info!.SerialNumber);
        Assert.Equal("", info.FirmwareVersion);
        Assert.Equal("", info.FirmwareLabel);
        Assert.Contains("inconnu", info.IdentitySummary);
    }
}
