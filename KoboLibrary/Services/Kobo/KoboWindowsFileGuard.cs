using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace KoboLibrary.Services.Kobo;

/// <summary>Snapshot d'un fichier cible pour le diagnostic de « base fermée » :
/// taille, SHA-256, identité de fichier (volume + index), date de modification
/// UTC et présence de sidecars -wal/-shm/-journal. Obtenu sans ouvrir SQLite
/// (donc sans effet de bord).</summary>
internal sealed record KoboReplacementSnapshot(
    bool Exists,
    long Size,
    string Sha256,
    string Identity,
    DateTime LastWriteUtc,
    bool SidecarsPresent);

/// <summary>Sondes fichiers Windows du writer de remplacement : identité,
/// SHA-256 en partage complet, Restart Manager, ouverture exclusive, même
/// volume. LIMITE : ces sondes ne voient que les handles Windows ; Nickel
/// (firmware Linux de la liseuse) ne leur est pas visible — le diagnostic de
/// « base fermée » reste heuristique et conservateur.</summary>
internal static class KoboWindowsFileGuard
{
    public static bool SidecarsPresent(string path) =>
        File.Exists(path + "-wal") || File.Exists(path + "-shm") || File.Exists(path + "-journal");

    public static bool TryGetIdentity(string path, out string identity, out string error)
    {
        identity = "";
        error = "";
        if (!File.Exists(path))
        {
            error = "fichier absent";
            return false;
        }
        using var handle = Native.CreateFileW(
            path, 0, 7, IntPtr.Zero, Native.OPEN_EXISTING,
            Native.FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            error = $"CreateFileW accès 0 : erreur {Marshal.GetLastWin32Error()}";
            return false;
        }
        if (!Native.GetFileInformationByHandle(handle, out var info))
        {
            error = $"GetFileInformationByHandle : erreur {Marshal.GetLastWin32Error()}";
            return false;
        }
        identity = $"{info.VolumeSerialNumber:X8}:{info.FileIndexHigh:X8}{info.FileIndexLow:X8}";
        return true;
    }

    public static bool TryGetSha256(string path, out string sha256, out string error)
    {
        sha256 = "";
        error = "";
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            sha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool CanOpenExclusive(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open,
                FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool SameVolume(string pathA, string pathB)
    {
        try
        {
            var rootA = Path.GetPathRoot(Path.GetFullPath(pathA)) ?? "";
            var rootB = Path.GetPathRoot(Path.GetFullPath(pathB)) ?? "";
            return rootA.Length > 0 && rootA.Equals(rootB, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public static KoboReplacementSnapshot CaptureSnapshot(string path)
    {
        if (!File.Exists(path))
            return new KoboReplacementSnapshot(false, 0, "", "", default, false);

        var sidecars = SidecarsPresent(path);
        long size;
        DateTime mtime;
        try
        {
            size = new FileInfo(path).Length;
            mtime = File.GetLastWriteTimeUtc(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new KoboReplacementSnapshot(false, 0, "", "", default, sidecars);
        }

        if (!TryGetSha256(path, out var sha, out _))
            sha = "";
        if (!TryGetIdentity(path, out var identity, out _))
            identity = "";

        return new KoboReplacementSnapshot(true, size, sha, identity, mtime, sidecars);
    }

    public static bool SnapshotsEqual(KoboReplacementSnapshot a, KoboReplacementSnapshot b) =>
        a.Exists == b.Exists &&
        a.Size == b.Size &&
        a.Sha256 == b.Sha256 &&
        a.Identity == b.Identity &&
        a.LastWriteUtc == b.LastWriteUtc &&
        a.SidecarsPresent == b.SidecarsPresent;

    /// <summary>Processus Windows utilisant le chemin (Restart Manager).
    /// Retourne <c>Ok=false</c> si l'API échoue : le writer refuse alors par
    /// prudence (diagnostic impossible).</summary>
    public static (bool Ok, string Error, IReadOnlyList<uint> Pids) FindProcessesUsing(string path)
    {
        if (!File.Exists(path))
            return (false, "chemin inexistant", []);
        try
        {
            var key = new System.Text.StringBuilder(64);
            var r0 = Native.RmStartSession(out uint session, 0, key);
            if (r0 != 0) return (false, $"RmStartSession {r0}", []);
            try
            {
                var r1 = Native.RmRegisterResources(session, 1, [path], 0, null, 0, null);
                if (r1 != 0) return (false, $"RmRegisterResources {r1}", []);
                uint needed = 0, count = 0, reasons = 0;
                var r2 = Native.RmGetList(session, out needed, ref count, null, out reasons);
                if (r2 == 234) // ERROR_MORE_DATA
                {
                    var infos = new Native.RM_PROCESS_INFO[needed];
                    count = needed;
                    r2 = Native.RmGetList(session, out needed, ref count, infos, out reasons);
                    if (r2 != 0) return (false, $"RmGetList {r2}", []);
                    var pids = new List<uint>();
                    for (var i = 0; i < count && i < infos.Length; i++)
                        pids.Add(infos[i].Process.dwProcessId);
                    return (true, "", pids);
                }
                return r2 == 0 ? (true, "", []) : (false, $"RmGetList {r2}", []);
            }
            finally
            {
                Native.RmEndSession(session);
            }
        }
        catch (Exception ex)
        {
            return (false, ex.Message, []);
        }
    }

    private static class Native
    {
        public const uint OPEN_EXISTING = 3;
        public const uint FILE_ATTRIBUTE_NORMAL = 0x80;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
            IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION info);

        [StructLayout(LayoutKind.Sequential)]
        public struct BY_HANDLE_FILE_INFORMATION
        {
            public uint FileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RM_UNIQUE_PROCESS
        {
            public uint dwProcessId;
            public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct RM_PROCESS_INFO
        {
            public RM_UNIQUE_PROCESS Process;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strAppName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string strServiceShortName;
            public int ApplicationType;
            public uint AppStatus;
            public uint TSSessionId;
            [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
        }

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, System.Text.StringBuilder strSessionKey);

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[] rgsFilenames,
            uint nApplications, RM_UNIQUE_PROCESS[]? rgApplications, uint nServices, string[]? rgsServiceNames);

        [DllImport("rstrtmgr.dll", SetLastError = true)]
        public static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo,
            [Out] RM_PROCESS_INFO[]? rgAffectedApps, out uint lpdwRebootReasons);

        [DllImport("rstrtmgr.dll", SetLastError = true)]
        public static extern int RmEndSession(uint pSessionHandle);
    }
}
