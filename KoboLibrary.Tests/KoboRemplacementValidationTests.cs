using System.Text;
using System.Text.Json;
using KoboLibrary.Services.Kobo;
using Microsoft.Data.Sqlite;
using Xunit;

namespace KoboLibrary.Tests;

/// <summary>
/// Portage des tests synthétiques A–H de docs/kobo-validation-remplacement.md
/// dans KoboLibrary.Tests : connexions SQLite concurrentes, transactions, WAL,
/// checkpoints, ordres de fermeture, handles Windows, Restart Manager,
/// renommage/remplacement, snapshot (SHA-256, taille, identité, mtime),
/// sauvegarde indépendante, consolidation et pipeline de remplacement de TEST
/// (test-only, jamais utilisé par l'application ; DeviceWritesAllowed reste
/// false). Bases synthétiques dans des dossiers temporaires sur C: uniquement ;
/// aucune Kobo réelle n'est accédée.
/// </summary>
public class KoboRemplacementValidationTests : IDisposable
{
    private readonly KoboValidationSandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    private string Dossier(string nom)
    {
        var chemin = Path.Combine(_sandbox.Root, nom);
        Directory.CreateDirectory(chemin);
        return chemin;
    }

    private static Exception? CapturerEchec(Action action)
    {
        try { action(); return null; }
        catch (Exception ex) { return ex; }
    }

    private static void MajTitre(SqliteConnection connection, SqliteTransaction? transaction, string titre)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE content SET Title=$t WHERE ContentID='x';";
        command.Parameters.AddWithValue("$t", titre);
        command.ExecuteNonQuery();
    }

    // =========================================================================
    // A — Écriture directe pendant qu'une connexion tient la base (WAL)
    // =========================================================================

    [Fact]
    public void TestA_EcritureDirecteAvecConnexionTenanteActive_PuisFermetureDerniereConnexion()
    {
        var dossier = Dossier("a");
        var db = KoboValidationSupport.CreerBase(dossier);
        var s0 = KoboValidationSupport.CapturerSnapshot(db);
        Assert.True(s0.Existe);
        Assert.Equal("ok", s0.Integrite);
        Assert.False(s0.SidecarsPresents);

        using (var tenant = KoboValidationSupport.Ouvrir(db, SqliteOpenMode.ReadWrite))
        {
            Assert.Equal("La psy", KoboValidationSupport.LireTitre(tenant));
            Assert.True(File.Exists(db + "-wal"));
            Assert.True(File.Exists(db + "-shm"));

            using (var ecrivain = KoboValidationSupport.Ouvrir(db, SqliteOpenMode.ReadWrite))
            using (var tx = ecrivain.BeginTransaction())
            {
                MajTitre(ecrivain, tx, "La psy [TEST]");
                tx.Commit();
            }

            // Écrivain fermé, tenant actif : la transaction reste dans le WAL,
            // le principal est inchangé.
            Assert.True(KoboValidationSupport.Taille(db + "-wal") > 0);
            Assert.Equal(s0.Sha256, KoboValidationSupport.Sha256(db));
            Assert.Equal("La psy [TEST]", KoboValidationSupport.LireTitre(tenant));
            Assert.Equal("La psy [TEST]", KoboValidationSupport.LireTitreRw(db));
            Assert.Equal("ok", KoboValidationSupport.IntegriteRw(db));

            // A2 : copie du principal seul (sans WAL) → transaction perdue.
            var copieSansWal = Path.Combine(dossier, "copie-sans-wal.sqlite");
            KoboValidationSupport.CopierPartage(db, copieSansWal);
            using (var verif = KoboValidationSupport.Ouvrir(copieSansWal, SqliteOpenMode.ReadWrite))
            {
                Assert.Equal("La psy", KoboValidationSupport.LireTitre(verif));
                var (ok, message) = KoboConnectionManager.CheckIntegrity(verif);
                Assert.True(ok, message);
            }
        }

        // Fermeture de la dernière connexion : checkpoint + suppression sidecars.
        Assert.False(File.Exists(db + "-wal"));
        Assert.False(File.Exists(db + "-shm"));
        var sApres = KoboValidationSupport.CapturerSnapshot(db);
        Assert.Equal("ok", sApres.Integrite);
        Assert.NotEqual(s0.Sha256, sApres.Sha256);
        Assert.Equal("La psy [TEST]", KoboValidationSupport.LireTitreRw(db));
        Assert.Equal("ok", KoboValidationSupport.IntegriteRw(db));
    }

    // =========================================================================
    // B — Remplacement/renommage/suppression refusés sur connexion SQLite
    // =========================================================================

    [Fact]
    public void TestB_RemplacementRenommageSuppressionRefusesQuandConnexionSqliteTientLaBase()
    {
        var dossier = Dossier("b");
        var db = KoboValidationSupport.CreerBase(dossier);
        var s0 = KoboValidationSupport.CapturerSnapshot(db);
        var source = Path.Combine(dossier, "source.bin");
        File.WriteAllText(source, "NOUVEAU");

        using (var tenant = KoboValidationSupport.Ouvrir(db, SqliteOpenMode.ReadWrite))
        {
            Assert.Equal("La psy", KoboValidationSupport.LireTitre(tenant));

            var exRename = CapturerEchec(() => File.Move(db, db + ".ancien"));
            Assert.NotNull(exRename);
            Assert.True(exRename is IOException or UnauthorizedAccessException, exRename!.ToString());

            var exReplace = CapturerEchec(() => File.Replace(source, db, db + ".bak"));
            Assert.NotNull(exReplace);
            Assert.True(exReplace is IOException or UnauthorizedAccessException, exReplace!.ToString());

            var exMoveOverwrite = CapturerEchec(() => File.Move(source, db, overwrite: true));
            Assert.NotNull(exMoveOverwrite);
            Assert.True(exMoveOverwrite is IOException or UnauthorizedAccessException, exMoveOverwrite!.ToString());

            var exDelete = CapturerEchec(() => File.Delete(db));
            Assert.NotNull(exDelete);
            Assert.True(exDelete is IOException or UnauthorizedAccessException, exDelete!.ToString());

            var exDirectory = CapturerEchec(() => Directory.Move(dossier, dossier + "-deplace"));
            Assert.NotNull(exDirectory);
            Assert.True(exDirectory is IOException or UnauthorizedAccessException, exDirectory!.ToString());
            if (Directory.Exists(dossier + "-deplace"))
                Directory.Move(dossier + "-deplace", dossier);

            Assert.Equal(s0.Identite, KoboValidationSupport.Identite(db));
            Assert.Equal(s0.Sha256, KoboValidationSupport.Sha256(db));
            Assert.Equal("La psy", KoboValidationSupport.LireTitre(tenant));
            Assert.Equal("ok", KoboValidationSupport.IntegriteRw(db));

            var rm = KoboValidationNative.ProcessusUtilisant(db);
            Assert.True(rm.Ok, rm.Error);
            Assert.Contains((uint)Environment.ProcessId, rm.Pids);
        }

        var rmApres = KoboValidationNative.ProcessusUtilisant(db);
        Assert.True(rmApres.Ok, rmApres.Error);
        Assert.DoesNotContain((uint)Environment.ProcessId, rmApres.Pids);
        Assert.True(KoboValidationSupport.OuvertureExclusiveReussit(db));
        Assert.Equal("ok", KoboValidationSupport.IntegriteRw(db));
    }

    // =========================================================================
    // C — Descripteur qui survit au renommage ; identité ancienne
    // =========================================================================

    [Fact]
    public void TestC_DescripteurSurvitAuRenommage_EtEcrituresDivergentes()
    {
        var dossier = Dossier("c1");
        var cible = Path.Combine(dossier, "cible.bin");
        File.WriteAllText(cible, "CONTENU-ORIGINAL");
        var id0 = KoboValidationSupport.Identite(cible);

        using (var descripteur = new FileStream(cible, FileMode.Open, FileAccess.ReadWrite,
                   FileShare.ReadWrite | FileShare.Delete))
        {
            Assert.Equal(id0, KoboValidationSupport.IdentiteHandle(descripteur.SafeFileHandle));

            File.Move(cible, cible + ".ancien");
            File.WriteAllText(cible, "NOUVEAU-FICHIER-PC");
            Assert.Equal(id0, KoboValidationSupport.Identite(cible + ".ancien"));
            Assert.NotEqual(id0, KoboValidationSupport.Identite(cible));

            var octets = Encoding.UTF8.GetBytes("|MARQUE-ANCIEN-DESCRIPTEUR");
            descripteur.Seek(0, SeekOrigin.End);
            descripteur.Write(octets);
            descripteur.Flush();

            Assert.Contains("MARQUE-ANCIEN-DESCRIPTEUR", KoboValidationSupport.LireTextePartage(cible + ".ancien"));
            Assert.DoesNotContain("MARQUE-ANCIEN-DESCRIPTEUR", KoboValidationSupport.LireTextePartage(cible));
            Assert.Equal("NOUVEAU-FICHIER-PC", File.ReadAllText(cible));

            var rmAncien = KoboValidationNative.ProcessusUtilisant(cible + ".ancien");
            Assert.True(rmAncien.Ok, rmAncien.Error);
            Assert.Contains((uint)Environment.ProcessId, rmAncien.Pids);
            var rmNouveau = KoboValidationNative.ProcessusUtilisant(cible);
            Assert.True(rmNouveau.Ok, rmNouveau.Error);
            Assert.DoesNotContain((uint)Environment.ProcessId, rmNouveau.Pids);

            // Suppression différée : le chemin disparaît, l'ancien objet reste
            // accessible par le descripteur.
            File.Delete(cible + ".ancien");
            Assert.False(File.Exists(cible + ".ancien"));
            descripteur.Seek(0, SeekOrigin.Begin);
            using (var lecteur = new StreamReader(descripteur, Encoding.UTF8,
                       detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true))
                Assert.Contains("MARQUE-ANCIEN-DESCRIPTEUR", lecteur.ReadToEnd());
            Assert.Equal(id0, KoboValidationSupport.IdentiteHandle(descripteur.SafeFileHandle));
        }

        Assert.False(File.Exists(cible + ".ancien"));
        Assert.Equal("NOUVEAU-FICHIER-PC", File.ReadAllText(cible));
    }

    [Fact]
    public void TestC_BaseRemplaceeMaisTenueSousAncienneIdentite()
    {
        var dossier = Dossier("c2");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "source"));
        var id0 = KoboValidationSupport.Identite(db);

        using (var descripteur = new FileStream(db, FileMode.Open, FileAccess.ReadWrite,
                   FileShare.ReadWrite | FileShare.Delete))
        {
            File.Move(db, db + ".ancien");

            var nouvelle = KoboValidationSupport.CreerBase(Path.Combine(dossier, "nouvelle"));
            using (var c = KoboValidationSupport.Ouvrir(nouvelle, SqliteOpenMode.ReadWrite))
                MajTitre(c, null, "version-PC");
            File.Move(nouvelle, db);

            Assert.Equal(id0, KoboValidationSupport.Identite(db + ".ancien"));
            Assert.NotEqual(id0, KoboValidationSupport.Identite(db));
            Assert.Equal("version-PC", KoboValidationSupport.LireTitreRw(db));
            Assert.Equal("ok", KoboValidationSupport.IntegriteRw(db));

            var octets = Encoding.UTF8.GetBytes("ECRITURE-ANCIEN-NICKEL");
            descripteur.Seek(0, SeekOrigin.End);
            descripteur.Write(octets);
            descripteur.Flush();

            Assert.Contains("ECRITURE-ANCIEN-NICKEL", KoboValidationSupport.LireTextePartage(db + ".ancien"));
            Assert.DoesNotContain("ECRITURE-ANCIEN-NICKEL", KoboValidationSupport.LireTextePartage(db));

            var rmAncien = KoboValidationNative.ProcessusUtilisant(db + ".ancien");
            Assert.True(rmAncien.Ok, rmAncien.Error);
            Assert.Contains((uint)Environment.ProcessId, rmAncien.Pids);
            var rmNouveau = KoboValidationNative.ProcessusUtilisant(db);
            Assert.True(rmNouveau.Ok, rmNouveau.Error);
            Assert.DoesNotContain((uint)Environment.ProcessId, rmNouveau.Pids);

            File.Delete(db + ".ancien");
            Assert.False(File.Exists(db + ".ancien"));
            Assert.Equal("version-PC", KoboValidationSupport.LireTitreRw(db));
            Assert.Equal("ok", KoboValidationSupport.IntegriteRw(db));
        }

        Assert.False(File.Exists(db + ".ancien"));
        Assert.Equal("version-PC", KoboValidationSupport.LireTitreRw(db));
    }

    // =========================================================================
    // D — API Backup : transaction non committée et backup sur l'écrivain
    // =========================================================================

    [Fact]
    public void TestD_BackupApiExclutTransactionNonCommitee()
    {
        var dossier = Dossier("d");
        var db = KoboValidationSupport.CreerBase(dossier);

        using var ecrivain = KoboValidationSupport.Ouvrir(db, SqliteOpenMode.ReadWrite);
        using var tx = ecrivain.BeginTransaction();
        MajTitre(ecrivain, tx, "non-commite");

        var copie1 = Path.Combine(dossier, "backup-pendant-tx.sqlite");
        KoboValidationSupport.SauvegarderDepuisRw(db, copie1);
        Assert.Equal("La psy", KoboValidationSupport.LireTitreRw(copie1));
        Assert.Equal("ok", KoboValidationSupport.IntegriteRw(copie1));

        tx.Commit();

        var copie2 = Path.Combine(dossier, "backup-apres-commit.sqlite");
        KoboValidationSupport.SauvegarderDepuisRw(db, copie2);
        Assert.Equal("non-commite", KoboValidationSupport.LireTitreRw(copie2));
        Assert.Equal("ok", KoboValidationSupport.IntegriteRw(copie2));
    }

    [Fact]
    public void TestD_BackupSurLaConnexionEcrivainEchoueCode5()
    {
        var dossier = Dossier("d-self");
        var db = KoboValidationSupport.CreerBase(dossier);
        var destination = Path.Combine(dossier, "backup-self.sqlite");

        using var a = KoboValidationSupport.Ouvrir(db, SqliteOpenMode.ReadWrite);
        using var tx = a.BeginTransaction();
        MajTitre(a, tx, "non-commite");
        using var dst = new SqliteConnection($"Data Source={destination};Pooling=False");
        dst.Open();

        var ex = Assert.Throws<SqliteException>(() => a.BackupDatabase(dst));
        Assert.Equal(5, ex.SqliteErrorCode);
        tx.Rollback();
    }

    // =========================================================================
    // E — WAL laissé par un processus tué (état de crash simulé) ; réouverture
    // =========================================================================

    [Fact]
    public void TestE_WalNonCheckpointeRecupereApresArretSimule()
    {
        var dossier = Dossier("e");
        var basePropre = KoboValidationSupport.CreerBase(Path.Combine(dossier, "base"));
        var s0 = KoboValidationSupport.CapturerSnapshot(basePropre);

        // État de crash construit par copie principal + WAL pendant qu'une
        // connexion tenante empêche le checkpoint (pas de kill de processus).
        var db = KoboValidationSupport.CreerEtatWalNonCheckpointe(
            basePropre, Path.Combine(dossier, "crash"), "ecrit-puis-tue");

        Assert.True(File.Exists(db + "-wal"));
        Assert.True(KoboValidationSupport.Taille(db + "-wal") > 0);
        Assert.False(File.Exists(db + "-shm"));
        Assert.Equal(s0.Sha256, KoboValidationSupport.Sha256(db));

        using (var ro = KoboValidationSupport.Ouvrir(db, SqliteOpenMode.ReadOnly))
        {
            Assert.Equal("ecrit-puis-tue", KoboValidationSupport.LireTitre(ro));
            var (ok, message) = KoboConnectionManager.CheckIntegrity(ro);
            Assert.True(ok, message);
        }
        Assert.Equal(s0.Sha256, KoboValidationSupport.Sha256(db));
        Assert.True(File.Exists(db + "-wal"));

        // Réouverture ReadWrite sans écriture : récupération + intégration.
        Assert.Equal("ecrit-puis-tue", KoboValidationSupport.LireTitreRw(db));
        var apres = KoboValidationSupport.CapturerSnapshot(db);
        Assert.Equal("ok", apres.Integrite);
        Assert.False(apres.SidecarsPresents);
        Assert.NotEqual(s0.Sha256, apres.Sha256);
        Assert.Equal("ecrit-puis-tue", KoboValidationSupport.LireTitreRw(db));
    }

    // =========================================================================
    // F — Copie indépendante avec/sans WAL et consolidation
    // =========================================================================

    [Fact]
    public void TestF_CopieAvecOuSansWal_EtConsolidation()
    {
        var dossier = Dossier("f");
        var basePropre = KoboValidationSupport.CreerBase(Path.Combine(dossier, "base"));
        var source = KoboValidationSupport.CreerEtatWalNonCheckpointe(
            basePropre, Path.Combine(dossier, "source"), "dans-le-wal");
        Assert.True(File.Exists(source + "-wal"));
        Assert.False(File.Exists(source + "-shm"));

        var sansWal = Path.Combine(dossier, "sans-wal", "KoboReader.sqlite");
        KoboValidationSupport.CopierPartage(source, sansWal);
        var avecWal = Path.Combine(dossier, "avec-wal", "KoboReader.sqlite");
        KoboValidationSupport.CopierPartage(source, avecWal);
        KoboValidationSupport.CopierPartage(source + "-wal", avecWal + "-wal");

        Assert.Equal("La psy", KoboValidationSupport.LireTitreRw(sansWal));
        Assert.Equal("ok", KoboValidationSupport.IntegriteRw(sansWal));

        var shaAvant = KoboValidationSupport.Sha256(avecWal);
        using (var ro = KoboValidationSupport.Ouvrir(avecWal, SqliteOpenMode.ReadOnly))
        {
            Assert.Equal("dans-le-wal", KoboValidationSupport.LireTitre(ro));
            var (ok, message) = KoboConnectionManager.CheckIntegrity(ro);
            Assert.True(ok, message);
        }
        Assert.True(File.Exists(avecWal + "-wal"));
        Assert.Equal(shaAvant, KoboValidationSupport.Sha256(avecWal));

        using (var c = KoboValidationSupport.Ouvrir(avecWal, SqliteOpenMode.ReadWrite))
        {
            KoboValidationSupport.Executer(c, "PRAGMA wal_checkpoint(TRUNCATE);");
            var (ok, message) = KoboConnectionManager.CheckIntegrity(c);
            Assert.True(ok, message);
        }

        Assert.False(File.Exists(avecWal + "-wal"));
        Assert.False(File.Exists(avecWal + "-shm"));
        Assert.Equal("dans-le-wal", KoboValidationSupport.LireTitreRw(avecWal));
        Assert.Equal("ok", KoboValidationSupport.IntegriteRw(avecWal));
        Assert.NotEqual(shaAvant, KoboValidationSupport.Sha256(avecWal));
    }

    // =========================================================================
    // G — WAL d'une lignée réappliqué sur un principal divergent
    // =========================================================================

    [Fact]
    public void TestG_WalDuneLigneeReappliqueSurPrincipalDivergent()
    {
        var dossier = Dossier("g");
        var basePropre = KoboValidationSupport.CreerBase(Path.Combine(dossier, "initial"));
        var sha0 = KoboValidationSupport.Sha256(basePropre);

        var lignee1 = KoboValidationSupport.CreerEtatWalNonCheckpointe(
            basePropre, Path.Combine(dossier, "lignee1"), "lignee-1");
        Assert.True(File.Exists(lignee1 + "-wal"));
        Assert.Equal(sha0, KoboValidationSupport.Sha256(lignee1));

        var bDir = Path.Combine(dossier, "lignee2");
        Directory.CreateDirectory(bDir);
        var b = Path.Combine(bDir, "KoboReader.sqlite");
        File.Copy(basePropre, b);
        using (var cb = KoboValidationSupport.Ouvrir(b, SqliteOpenMode.ReadWrite))
        using (var tx = cb.BeginTransaction())
        {
            MajTitre(cb, tx, "lignee-2");
            tx.Commit();
            KoboValidationSupport.Executer(cb, "VACUUM;");
        }
        var shaB = KoboValidationSupport.Sha256(b);
        Assert.NotEqual(sha0, shaB);
        Assert.Equal("lignee-2", KoboValidationSupport.LireTitreRw(b));
        Assert.Equal("ok", KoboValidationSupport.IntegriteRw(b));

        KoboValidationSupport.CopierPartage(lignee1 + "-wal", b + "-wal");
        using (var ro = KoboValidationSupport.Ouvrir(b, SqliteOpenMode.ReadOnly))
        {
            Assert.Equal("lignee-1", KoboValidationSupport.LireTitre(ro));
            var (ok, message) = KoboConnectionManager.CheckIntegrity(ro);
            Assert.True(ok, message);
        }
        Assert.Equal(shaB, KoboValidationSupport.Sha256(b));
        Assert.True(File.Exists(b + "-wal"));

        Assert.Equal("lignee-1", KoboValidationSupport.LireTitreRw(b));
        Assert.Equal("ok", KoboValidationSupport.IntegriteRw(b));
        Assert.False(File.Exists(b + "-wal"));
        Assert.False(File.Exists(b + "-shm"));
        Assert.NotEqual(shaB, KoboValidationSupport.Sha256(b));
        Assert.Equal("lignee-1", KoboValidationSupport.LireTitreRw(b));
        Assert.NotEqual("lignee-2", KoboValidationSupport.LireTitreRw(b));
    }

    // =========================================================================
    // O — Ordres de fermeture et réouverture
    // =========================================================================

    [Fact]
    public void TestO1_EcrivainFermeEnPremier_TenantPuisDerniereFermeture()
    {
        var dossier = Dossier("o1");
        var db = KoboValidationSupport.CreerBase(dossier);
        var s0 = KoboValidationSupport.CapturerSnapshot(db);

        using (var tenant = KoboValidationSupport.Ouvrir(db, SqliteOpenMode.ReadWrite))
        {
            Assert.Equal("La psy", KoboValidationSupport.LireTitre(tenant));
            using (var ecrivain = KoboValidationSupport.Ouvrir(db, SqliteOpenMode.ReadWrite))
            using (var tx = ecrivain.BeginTransaction())
            {
                MajTitre(ecrivain, tx, "O1");
                tx.Commit();
            }
            Assert.True(File.Exists(db + "-wal"));
            Assert.Equal(s0.Sha256, KoboValidationSupport.Sha256(db));
            Assert.Equal("O1", KoboValidationSupport.LireTitre(tenant));
        }

        Assert.False(File.Exists(db + "-wal"));
        Assert.False(File.Exists(db + "-shm"));
        var apres = KoboValidationSupport.CapturerSnapshot(db);
        Assert.Equal("ok", apres.Integrite);
        Assert.NotEqual(s0.Sha256, apres.Sha256);
        Assert.Equal("O1", KoboValidationSupport.LireTitreRw(db));
    }

    [Fact]
    public void TestO2_TenantFermeEnPremier_EcrivainEncoreOuvertPuisFermeture()
    {
        var dossier = Dossier("o2");
        var db = KoboValidationSupport.CreerBase(dossier);
        var s0 = KoboValidationSupport.CapturerSnapshot(db);

        var tenant = KoboValidationSupport.Ouvrir(db, SqliteOpenMode.ReadWrite);
        var ecrivain = KoboValidationSupport.Ouvrir(db, SqliteOpenMode.ReadWrite);
        try
        {
            Assert.Equal("La psy", KoboValidationSupport.LireTitre(tenant));
            Assert.Equal("La psy", KoboValidationSupport.LireTitre(ecrivain));
            using (var tx = ecrivain.BeginTransaction())
            {
                MajTitre(ecrivain, tx, "O2");
                tx.Commit();
            }
            Assert.True(File.Exists(db + "-wal"));
            Assert.Equal(s0.Sha256, KoboValidationSupport.Sha256(db));

            tenant.Dispose();
            Assert.True(File.Exists(db + "-wal"));
            Assert.Equal(s0.Sha256, KoboValidationSupport.Sha256(db));

            ecrivain.Dispose();
        }
        finally
        {
            tenant.Dispose();
            ecrivain.Dispose();
        }

        Assert.False(File.Exists(db + "-wal"));
        Assert.False(File.Exists(db + "-shm"));
        var apres = KoboValidationSupport.CapturerSnapshot(db);
        Assert.Equal("ok", apres.Integrite);
        Assert.NotEqual(s0.Sha256, apres.Sha256);
        Assert.Equal("O2", KoboValidationSupport.LireTitreRw(db));
    }

    [Fact]
    public void TestO3_ArretSimuleDesDeuxConnexions_PuisReouverture()
    {
        var dossier = Dossier("o3");
        var basePropre = KoboValidationSupport.CreerBase(Path.Combine(dossier, "base"));
        var crash = KoboValidationSupport.CreerEtatWalNonCheckpointe(
            basePropre, Path.Combine(dossier, "o3"), "O3");

        Assert.True(File.Exists(crash + "-wal"));
        Assert.False(File.Exists(crash + "-shm"));
        using (var c = KoboValidationSupport.Ouvrir(crash, SqliteOpenMode.ReadOnly))
        {
            Assert.Equal("O3", KoboValidationSupport.LireTitre(c));
            var (ok, message) = KoboConnectionManager.CheckIntegrity(c);
            Assert.True(ok, message);
        }
        Assert.Equal("O3", KoboValidationSupport.LireTitreRw(crash));
        Assert.Equal("ok", KoboValidationSupport.IntegriteRw(crash));
    }

    // =========================================================================
    // P — Diagnostics, sidecars, sauvegarde indépendante (corrections)
    // =========================================================================

    [Fact]
    public void TestP_DiagnosticReadOnlyLaisseSidecars_ReadWriteSansEcritureNenLaissePas()
    {
        var dossier = Dossier("p-clean");
        var dbRo = KoboValidationSupport.CreerBase(Path.Combine(dossier, "ro"));
        var sRo = KoboValidationSupport.CapturerSnapshot(dbRo);
        Assert.False(sRo.SidecarsPresents);

        using (var c = KoboValidationSupport.Ouvrir(dbRo, SqliteOpenMode.ReadOnly))
        {
            Assert.Equal("La psy", KoboValidationSupport.LireTitre(c));
            var (ok, message) = KoboConnectionManager.CheckIntegrity(c);
            Assert.True(ok, message);
        }
        Assert.True(File.Exists(dbRo + "-wal"));
        Assert.Equal(0, KoboValidationSupport.Taille(dbRo + "-wal"));
        Assert.True(File.Exists(dbRo + "-shm"));
        Assert.True(KoboValidationSupport.Taille(dbRo + "-shm") > 0);
        Assert.Equal(sRo.Sha256, KoboValidationSupport.Sha256(dbRo));

        var dbRw = KoboValidationSupport.CreerBase(Path.Combine(dossier, "rw"));
        var sRw = KoboValidationSupport.CapturerSnapshot(dbRw);
        Assert.Equal("La psy", KoboValidationSupport.LireTitreRw(dbRw));
        Assert.Equal("ok", KoboValidationSupport.IntegriteRw(dbRw));
        Assert.False(File.Exists(dbRw + "-wal"));
        Assert.False(File.Exists(dbRw + "-shm"));
        Assert.Equal(sRw.Sha256, KoboValidationSupport.Sha256(dbRw));
        Assert.Equal(sRw.Identite, KoboValidationSupport.Identite(dbRw));
        var apres = KoboValidationSupport.CapturerSnapshot(dbRw);
        Assert.True(KoboValidationSupport.SnapshotsEgaux(sRw, apres));
    }

    [Fact]
    public void TestP_BackupIndependant_ShaDifferentDeLaSource_EtSidecarsSelonLeModeSource()
    {
        var dossier = Dossier("p-backup");
        var dbRw = KoboValidationSupport.CreerBase(Path.Combine(dossier, "rw"));
        var sRw = KoboValidationSupport.CapturerSnapshot(dbRw);
        var copieRw = Path.Combine(dossier, "copie-rw.sqlite");
        KoboValidationSupport.SauvegarderDepuisRw(dbRw, copieRw);

        var sRwApres = KoboValidationSupport.CapturerSnapshot(dbRw);
        Assert.True(KoboValidationSupport.SnapshotsEgaux(sRw, sRwApres));
        Assert.False(File.Exists(dbRw + "-wal"));
        Assert.False(File.Exists(dbRw + "-shm"));
        Assert.Equal("La psy", KoboValidationSupport.LireTitreRw(copieRw));
        Assert.Equal("ok", KoboValidationSupport.IntegriteRw(copieRw));
        Assert.NotEqual(sRw.Identite, KoboValidationSupport.Identite(copieRw));
        // À ne jamais exiger égal : le backup diffère de la source.
        Assert.NotEqual(sRw.Sha256, KoboValidationSupport.Sha256(copieRw));

        var dbRo = KoboValidationSupport.CreerBase(Path.Combine(dossier, "ro"));
        var sRo = KoboValidationSupport.CapturerSnapshot(dbRo);
        var copieRo = Path.Combine(dossier, "copie-ro.sqlite");
        using (var src = KoboValidationSupport.Ouvrir(dbRo, SqliteOpenMode.ReadOnly))
        using (var dst = new SqliteConnection($"Data Source={copieRo};Pooling=False"))
        {
            dst.Open();
            src.BackupDatabase(dst);
        }
        Assert.True(File.Exists(dbRo + "-wal"));
        Assert.True(File.Exists(dbRo + "-shm"));
        Assert.Equal(sRo.Sha256, KoboValidationSupport.Sha256(dbRo));
        Assert.Equal(sRo.Identite, KoboValidationSupport.Identite(dbRo));
        Assert.Equal("La psy", KoboValidationSupport.LireTitreRw(copieRo));
        Assert.Equal("ok", KoboValidationSupport.IntegriteRw(copieRo));
        Assert.NotEqual(sRo.Sha256, KoboValidationSupport.Sha256(copieRo));
    }

    [Fact]
    public void TestP_DetectionWindows_HandlesRestartManagerEtRenommage()
    {
        var dossier = Dossier("p-windows");
        var libre = Path.Combine(dossier, "libre.bin");
        File.WriteAllText(libre, "libre");
        var rmLibre = KoboValidationNative.ProcessusUtilisant(libre);
        Assert.True(rmLibre.Ok, rmLibre.Error);
        Assert.DoesNotContain((uint)Environment.ProcessId, rmLibre.Pids);
        Assert.True(KoboValidationSupport.OuvertureExclusiveReussit(libre));

        // Détenteur Windows (FileShare.ReadWrite sans Delete).
        var f1 = Path.Combine(dossier, "tenu-rw.bin");
        File.WriteAllText(f1, "CONTENU");
        using (var flux = new FileStream(f1, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            var rm = KoboValidationNative.ProcessusUtilisant(f1);
            Assert.True(rm.Ok, rm.Error);
            Assert.Contains((uint)Environment.ProcessId, rm.Pids);
            Assert.False(KoboValidationSupport.OuvertureExclusiveReussit(f1));
            Assert.ThrowsAny<IOException>(() => File.OpenRead(f1));
            using (var ok = File.Open(f1, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)) { }
            Assert.NotNull(CapturerEchec(() => File.Move(f1, f1 + ".ren")));
            Assert.NotNull(CapturerEchec(() => File.Delete(f1)));
        }
        Assert.DoesNotContain((uint)Environment.ProcessId,
            KoboValidationNative.ProcessusUtilisant(f1).Pids);
        Assert.True(KoboValidationSupport.OuvertureExclusiveReussit(f1));

        // Détenteur avec FileShare.Delete : renommage/suppression différée
        // réussissent, mais le handle conserve l'ancienne identité.
        var f2 = Path.Combine(dossier, "tenu-rwd.bin");
        File.WriteAllText(f2, "BASE");
        var id2 = KoboValidationSupport.Identite(f2);
        using (var flux = new FileStream(f2, FileMode.Open, FileAccess.ReadWrite,
                   FileShare.ReadWrite | FileShare.Delete))
        {
            File.Move(f2, f2 + ".ancien");
            Assert.False(File.Exists(f2));
            var rmAncien = KoboValidationNative.ProcessusUtilisant(f2 + ".ancien");
            Assert.True(rmAncien.Ok, rmAncien.Error);
            Assert.Contains((uint)Environment.ProcessId, rmAncien.Pids);
            File.WriteAllText(f2, "NOUVEAU");
            var rmNouveau = KoboValidationNative.ProcessusUtilisant(f2);
            Assert.True(rmNouveau.Ok, rmNouveau.Error);
            Assert.DoesNotContain((uint)Environment.ProcessId, rmNouveau.Pids);
            Assert.Equal(id2, KoboValidationSupport.Identite(f2 + ".ancien"));
            Assert.NotEqual(id2, KoboValidationSupport.Identite(f2));
            flux.Seek(0, SeekOrigin.End);
            var marque = Encoding.UTF8.GetBytes("|MARQUE");
            flux.Write(marque);
            flux.Flush();
            Assert.Contains("MARQUE", KoboValidationSupport.LireTextePartage(f2 + ".ancien"));
            Assert.DoesNotContain("MARQUE", KoboValidationSupport.LireTextePartage(f2));
            // Même avec FileShare.Delete, l'écrasement (Move overwrite) de
            // l'objet détenu échoue : un seul File.Move ne remplace pas un fichier tenu.
            var remplacement = Path.Combine(dossier, "remplacement.bin");
            File.WriteAllText(remplacement, "REMPLACEMENT");
            Assert.NotNull(CapturerEchec(() => File.Move(remplacement, f2 + ".ancien", overwrite: true)));
            Assert.True(File.Exists(remplacement));
            Assert.Contains("MARQUE", KoboValidationSupport.LireTextePartage(f2 + ".ancien"));
            File.Delete(f2 + ".ancien");
            Assert.False(File.Exists(f2 + ".ancien"));
        }
        Assert.False(File.Exists(f2 + ".ancien"));
        Assert.Equal("NOUVEAU", File.ReadAllText(f2));

        // Connexion SQLite engagée : détectée Windows-side, OpenRead refusé,
        // ouverture exclusive refusée ; après fermeture plus aucun détenteur.
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "sqlite"));
        using (var c = KoboValidationSupport.Ouvrir(db, SqliteOpenMode.ReadWrite))
        {
            Assert.Equal("La psy", KoboValidationSupport.LireTitre(c));
            var rm = KoboValidationNative.ProcessusUtilisant(db);
            Assert.True(rm.Ok, rm.Error);
            Assert.Contains((uint)Environment.ProcessId, rm.Pids);
            Assert.False(KoboValidationSupport.OuvertureExclusiveReussit(db));
            Assert.ThrowsAny<IOException>(() => File.OpenRead(db));
        }
        Assert.DoesNotContain((uint)Environment.ProcessId,
            KoboValidationNative.ProcessusUtilisant(db).Pids);
        Assert.True(KoboValidationSupport.OuvertureExclusiveReussit(db));
    }

    // =========================================================================
    // Snapshots : deux stables, détection SHA/taille/mtime/identité/sidecars
    // =========================================================================

    [Fact]
    public void TestSnapshot_DeuxSnapshotsStables_PuisDetecteShaMtimeIdentiteSidecars()
    {
        var dossier = Dossier("snapshots");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var s1 = KoboValidationSupport.CapturerSnapshot(db);
        Thread.Sleep(20);
        var s2 = KoboValidationSupport.CapturerSnapshot(db);
        Assert.True(KoboValidationSupport.SnapshotsEgaux(s1, s2));
        Assert.Equal("ok", s1.Integrite);
        Assert.False(s1.SidecarsPresents);

        // Modification concurrente du contenu → SHA détecté.
        using (var c = KoboValidationSupport.Ouvrir(db, SqliteOpenMode.ReadWrite))
        using (var tx = c.BeginTransaction())
        {
            MajTitre(c, tx, "modifie");
            tx.Commit();
        }
        var s3 = KoboValidationSupport.CapturerSnapshot(db);
        Assert.NotEqual(s1.Sha256, s3.Sha256);
        Assert.Equal(s1.Identite, s3.Identite);
        Assert.Equal("ok", s3.Integrite);
        Assert.False(s3.SidecarsPresents);

        // mtime seul → détecté.
        File.SetLastWriteTimeUtc(db, s3.MtimeUtc.AddSeconds(5));
        var s4 = KoboValidationSupport.CapturerSnapshot(db);
        Assert.Equal(s3.Sha256, s4.Sha256);
        Assert.Equal(s3.Taille, s4.Taille);
        Assert.Equal(s3.Identite, s4.Identite);
        Assert.NotEqual(s3.MtimeUtc, s4.MtimeUtc);

        // Remplacement par un fichier neuf → identité différente détectée.
        var nouvelle = Path.Combine(dossier, "nouvelle.sqlite");
        File.Copy(db, nouvelle);
        File.Move(nouvelle, db, overwrite: true);
        var s5 = KoboValidationSupport.CapturerSnapshot(db);
        Assert.NotEqual(s4.Identite, s5.Identite);
        Assert.Equal("ok", s5.Integrite);

        // Sidecar présent → détecté (intégrité non évaluée).
        var basePropre = KoboValidationSupport.CreerBase(Path.Combine(dossier, "base-wal"));
        var crash = KoboValidationSupport.CreerEtatWalNonCheckpointe(
            basePropre, Path.Combine(dossier, "crash"), "en-attente");
        var s6 = KoboValidationSupport.CapturerSnapshot(crash);
        Assert.True(s6.WalPresent);
        Assert.True(s6.WalTaille > 0);
        Assert.True(s6.SidecarsPresents);
        Assert.NotEqual("ok", s6.Integrite);
    }

    // =========================================================================
    // H — Pipeline de TEST : nominal et variantes de refus
    // =========================================================================

    [Fact]
    public void TestH_PipelineNominal_ReussitEtVerifieIdentiteShaIntegriteColonnes()
    {
        var dossier = Dossier("h-nominal");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var avant = KoboValidationSupport.CapturerSnapshot(db);
        var colonnesAvant = KoboValidationSupport.LireLigneContentRw(db);
        var auxAvant = KoboValidationSupport.DumpTablesRw(db, "Bookmark", "WordList");

        var pipeline = new KoboValidationPipeline(
            db, Path.Combine(dossier, "sauvegardes"), Path.Combine(dossier, "travail"));
        var resultat = pipeline.Executer("nominal");

        Assert.True(resultat.Succes, resultat.Motif);
        Assert.False(resultat.Refus);
        Assert.NotNull(resultat.SauvegardePath);
        Assert.NotNull(resultat.ManifestePath);
        Assert.True(File.Exists(resultat.SauvegardePath!));
        Assert.True(File.Exists(resultat.ManifestePath!));

        using (var manifeste = JsonDocument.Parse(File.ReadAllText(resultat.ManifestePath!)))
        {
            Assert.Equal(resultat.SauvegardeSha,
                manifeste.RootElement.GetProperty("sha256").GetString());
            Assert.Equal(KoboValidationSupport.Taille(resultat.SauvegardePath!),
                manifeste.RootElement.GetProperty("taille").GetInt64());
        }
        // Le backup reste lisible avec l'ancien titre ; son SHA diffère de la
        // source (jamais comparé pour autoriser le remplacement).
        Assert.Equal("La psy", KoboValidationSupport.LireTitreRw(resultat.SauvegardePath!));
        Assert.Equal("ok", KoboValidationSupport.IntegriteRw(resultat.SauvegardePath!));
        Assert.NotEqual(avant.Sha256, resultat.SauvegardeSha);

        var apres = KoboValidationSupport.CapturerSnapshot(db);
        Assert.Equal("ok", apres.Integrite);
        Assert.False(apres.SidecarsPresents);
        Assert.Equal(resultat.EmpreinteTravail, apres.Sha256);
        Assert.Equal(resultat.IdentiteTravailAvant, apres.Identite);
        Assert.NotEqual(avant.Sha256, apres.Sha256);
        Assert.Equal("La psy [TEST]", KoboValidationSupport.LireTitreRw(db));

        var colonnesApres = KoboValidationSupport.LireLigneContentRw(db);
        Assert.Equal(colonnesAvant.Keys.OrderBy(k => k, StringComparer.Ordinal),
            colonnesApres.Keys.OrderBy(k => k, StringComparer.Ordinal));
        foreach (var cle in colonnesAvant.Keys)
        {
            if (cle == "Title")
                Assert.Equal("La psy [TEST]", colonnesApres[cle]);
            else
                Assert.Equal(colonnesAvant[cle], colonnesApres[cle]);
        }
        Assert.Equal(auxAvant, KoboValidationSupport.DumpTablesRw(db, "Bookmark", "WordList"));
        Assert.False(File.Exists(resultat.TravailPath!));
    }

    [Theory]
    [InlineData("detenu-sqlite")]
    [InlineData("detenu-raw-rw")]
    [InlineData("detenu-raw-rwd")]
    [InlineData("sidecar-wal")]
    [InlineData("sha-divergent")]
    [InlineData("backup-manifeste")]
    [InlineData("travail-modifie")]
    [InlineData("snapshot-instable")]
    public void TestH_VariantesDeRefus_PreserventLaCible(string variante)
    {
        var dossier = Dossier("h-" + variante);
        string db;
        string? dossierCible = Path.Combine(dossier, "cible");
        if (variante == "sidecar-wal")
        {
            var basePropre = KoboValidationSupport.CreerBase(Path.Combine(dossier, "base"));
            db = KoboValidationSupport.CreerEtatWalNonCheckpointe(
                basePropre, dossierCible, "en-attente");
        }
        else
        {
            db = KoboValidationSupport.CreerBase(dossierCible);
        }

        var shaAvant = KoboValidationSupport.Sha256(db);
        var idAvant = KoboValidationSupport.Identite(db);
        var pipeline = new KoboValidationPipeline(
            db, Path.Combine(dossier, "sauvegardes"), Path.Combine(dossier, "travail"));

        var resultat = pipeline.Executer(variante);

        Assert.True(resultat.Refus, $"La variante {variante} aurait dû refuser.");
        Assert.False(resultat.Succes);

        switch (variante)
        {
            case "sidecar-wal":
                Assert.Contains("sidecar", resultat.Motif, StringComparison.OrdinalIgnoreCase);
                Assert.Null(resultat.SauvegardePath);
                Assert.True(File.Exists(db + "-wal"));
                Assert.Equal(shaAvant, KoboValidationSupport.Sha256(db));
                Assert.Equal(idAvant, KoboValidationSupport.Identite(db));
                break;

            case "sha-divergent":
                Assert.Contains("snapshot", resultat.Motif, StringComparison.OrdinalIgnoreCase);
                Assert.Equal("evolution-nickel", KoboValidationSupport.LireTitreRw(db));
                Assert.Equal(idAvant, KoboValidationSupport.Identite(db));
                Assert.Equal("ok", KoboValidationSupport.IntegriteRw(db));
                Assert.NotNull(resultat.TravailPath);
                Assert.True(File.Exists(resultat.TravailPath!));
                break;

            case "snapshot-instable":
                Assert.Contains("snapshot", resultat.Motif, StringComparison.OrdinalIgnoreCase);
                Assert.Equal("snapshot-instable", KoboValidationSupport.LireTitreRw(db));
                Assert.Equal(idAvant, KoboValidationSupport.Identite(db));
                Assert.Equal("ok", KoboValidationSupport.IntegriteRw(db));
                Assert.Null(resultat.SauvegardePath);
                break;

            case "backup-manifeste":
                Assert.Contains("manifeste", resultat.Motif, StringComparison.OrdinalIgnoreCase);
                Assert.NotNull(resultat.SauvegardePath);
                Assert.True(File.Exists(resultat.SauvegardePath!));
                Assert.False(File.Exists(resultat.ManifestePath!));
                Assert.Equal(shaAvant, KoboValidationSupport.Sha256(db));
                Assert.Equal(idAvant, KoboValidationSupport.Identite(db));
                Assert.Equal("La psy", KoboValidationSupport.LireTitreRw(db));
                Assert.Equal("ok", KoboValidationSupport.IntegriteRw(db));
                break;

            case "travail-modifie":
                Assert.Contains("travail", resultat.Motif, StringComparison.OrdinalIgnoreCase);
                Assert.NotNull(resultat.TravailPath);
                Assert.True(File.Exists(resultat.TravailPath!));
                Assert.Equal(shaAvant, KoboValidationSupport.Sha256(db));
                Assert.Equal(idAvant, KoboValidationSupport.Identite(db));
                Assert.Equal("La psy", KoboValidationSupport.LireTitreRw(db));
                Assert.Equal("ok", KoboValidationSupport.IntegriteRw(db));
                break;

            default: // detenu-sqlite, detenu-raw-rw, detenu-raw-rwd
                Assert.Contains("détenteur", resultat.Motif, StringComparison.OrdinalIgnoreCase);
                Assert.NotNull(resultat.TravailPath);
                Assert.True(File.Exists(resultat.TravailPath!));
                Assert.Equal(shaAvant, KoboValidationSupport.Sha256(db));
                Assert.Equal(idAvant, KoboValidationSupport.Identite(db));
                Assert.Equal("La psy", KoboValidationSupport.LireTitreRw(db));
                Assert.Equal("ok", KoboValidationSupport.IntegriteRw(db));
                Assert.False(File.Exists(db + "-wal"));
                Assert.False(File.Exists(db + "-shm"));
                break;
        }
    }

    [Fact]
    public void TestH_Refus_DiagnosticImpossible_CibleAbsenteOuCorrompue()
    {
        var dossier = Dossier("h-diag");

        var cibleAbsente = Path.Combine(dossier, "absent", "KoboReader.sqlite");
        var pipelineAbsent = new KoboValidationPipeline(
            cibleAbsente, Path.Combine(dossier, "sauvegardes-absent"), Path.Combine(dossier, "travail-absent"));
        var rAbsent = pipelineAbsent.Executer("nominal");
        Assert.True(rAbsent.Refus);
        Assert.Contains("absent", rAbsent.Motif, StringComparison.OrdinalIgnoreCase);
        Assert.Null(rAbsent.SauvegardePath);
        Assert.False(File.Exists(cibleAbsente));

        var cibleCorrompue = KoboValidationSupport.CreerBase(Path.Combine(dossier, "corrompue"));
        var octets = new byte[1024];
        Random.Shared.NextBytes(octets);
        File.WriteAllBytes(cibleCorrompue, octets);
        var shaGarbage = KoboValidationSupport.Sha256(cibleCorrompue);
        var pipelineCorrompue = new KoboValidationPipeline(
            cibleCorrompue, Path.Combine(dossier, "sauvegardes-corrompue"), Path.Combine(dossier, "travail-corrompue"));
        var rCorrompue = pipelineCorrompue.Executer("nominal");
        Assert.True(rCorrompue.Refus);
        Assert.Contains("intégrité", rCorrompue.Motif, StringComparison.OrdinalIgnoreCase);
        Assert.Null(rCorrompue.SauvegardePath);
        Assert.Equal(shaGarbage, KoboValidationSupport.Sha256(cibleCorrompue));
    }

    [Fact]
    public void TestH_Refus_VolumeTravailDifferentDeLaCible()
    {
        var dossier = Dossier("h-volume");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var avant = KoboValidationSupport.CapturerSnapshot(db);

        Assert.True(KoboValidationSupport.DossierMemeVolume(
            Path.Combine(dossier, "a", "x.sqlite"), Path.Combine(dossier, "autre", "x.sqlite")));
        Assert.False(KoboValidationSupport.DossierMemeVolume(db, @"Z:\autre\x.sqlite"));

        var volumeForce = new KoboValidationPipeline(
            db, Path.Combine(dossier, "sauvegardes"), Path.Combine(dossier, "travail"),
            memeVolume: (_, _) => false);
        var resultat = volumeForce.Executer("nominal");

        Assert.True(resultat.Refus);
        Assert.Contains("volume", resultat.Motif, StringComparison.OrdinalIgnoreCase);
        Assert.Null(resultat.SauvegardePath);
        var apres = KoboValidationSupport.CapturerSnapshot(db);
        Assert.True(KoboValidationSupport.SnapshotsEgaux(avant, apres));
        Assert.Equal("La psy", KoboValidationSupport.LireTitreRw(db));
        Assert.Equal("ok", KoboValidationSupport.IntegriteRw(db));
        Assert.False(File.Exists(db + "-wal"));
        Assert.False(File.Exists(db + "-shm"));
    }
}
