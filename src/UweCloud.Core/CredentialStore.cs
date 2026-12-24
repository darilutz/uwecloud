using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace UweCloud.Core;

/// <summary>
/// Speichert das App-Passwort. Windows: Anmeldeinformationsspeicher. Linux: Schlüsselbund über secret-tool,
/// ersatzweise eine nur für den Benutzer lesbare Datei.
/// </summary>
public static class CredentialStore
{
    static string Key(string server, string user) => $"UweCloud:{user}@{server}";

    public static void Save(string server, string user, string secret)
    {
        if (OperatingSystem.IsWindows()) { Win.Write(Key(server, user), user, secret); return; }
        if (SecretTool.Store(Key(server, user), secret)) return;
        var path = FallbackPath(server, user);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, secret);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    public static string? Load(string server, string user)
    {
        if (OperatingSystem.IsWindows()) return Win.Read(Key(server, user));
        var s = SecretTool.Lookup(Key(server, user));
        if (!string.IsNullOrEmpty(s)) return s;
        var path = FallbackPath(server, user);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    public static void Delete(string server, string user)
    {
        if (OperatingSystem.IsWindows()) { Win.Delete(Key(server, user)); return; }
        SecretTool.Clear(Key(server, user));
        var path = FallbackPath(server, user);
        if (File.Exists(path)) File.Delete(path);
    }

    static string FallbackPath(string server, string user)
    {
        var name = Convert.ToHexString(Encoding.UTF8.GetBytes(Key(server, user)));
        return Path.Combine(AppPaths.DataDir, "secrets", name);
    }

    static class SecretTool
    {
        static (int Code, string Out) Run(string args, string? stdin)
        {
            try
            {
                var psi = new ProcessStartInfo("secret-tool", args)
                {
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    UseShellExecute = false, CreateNoWindow = true,
                };
                using var p = Process.Start(psi);
                if (p == null) return (-1, "");
                if (stdin != null) p.StandardInput.Write(stdin);
                p.StandardInput.Close();
                var output = p.StandardOutput.ReadToEnd();
                return p.WaitForExit(10000) ? (p.ExitCode, output) : (-1, "");
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
            {
                return (-1, "");
            }
        }

        static string Attr(string key) => $"service uwecloud account \"{key.Replace("\"", "")}\"";
        public static bool Store(string key, string secret) => Run($"store --label=UweCloud {Attr(key)}", secret).Code == 0;
        public static string? Lookup(string key) { var r = Run($"lookup {Attr(key)}", null); return r.Code == 0 ? r.Out : null; }
        public static void Clear(string key) => Run($"clear {Attr(key)}", null);
    }

    [SupportedOSPlatform("windows")]
    static class Win
    {
        const uint CRED_TYPE_GENERIC = 1;
        const uint CRED_PERSIST_LOCAL_MACHINE = 2;
        const int ERROR_NOT_FOUND = 1168;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct CREDENTIAL
        {
            public uint Flags;
            public uint Type;
            public IntPtr TargetName;
            public IntPtr Comment;
            public long LastWritten;
            public uint CredentialBlobSize;
            public IntPtr CredentialBlob;
            public uint Persist;
            public uint AttributeCount;
            public IntPtr Attributes;
            public IntPtr TargetAlias;
            public IntPtr UserName;
        }

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CredWriteW(ref CREDENTIAL credential, uint flags);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CredReadW(string target, uint type, uint flags, out IntPtr credential);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CredDeleteW(string target, uint type, uint flags);

        [DllImport("advapi32.dll")]
        static extern void CredFree(IntPtr buffer);

        public static void Write(string target, string user, string secret)
        {
            var blob = Encoding.Unicode.GetBytes(secret);
            var cred = new CREDENTIAL
            {
                Type = CRED_TYPE_GENERIC,
                Persist = CRED_PERSIST_LOCAL_MACHINE,
                TargetName = Marshal.StringToCoTaskMemUni(target),
                UserName = Marshal.StringToCoTaskMemUni(user),
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = Marshal.AllocCoTaskMem(blob.Length),
            };
            try
            {
                Marshal.Copy(blob, 0, cred.CredentialBlob, blob.Length);
                if (!CredWriteW(ref cred, 0))
                    throw new IOException("Das App-Passwort konnte nicht gespeichert werden (Fehler " + Marshal.GetLastWin32Error() + ").");
            }
            finally
            {
                Marshal.FreeCoTaskMem(cred.TargetName);
                Marshal.FreeCoTaskMem(cred.UserName);
                Marshal.FreeCoTaskMem(cred.CredentialBlob);
            }
        }

        public static string? Read(string target)
        {
            if (!CredReadW(target, CRED_TYPE_GENERIC, 0, out var ptr)) return null;
            try
            {
                var cred = Marshal.PtrToStructure<CREDENTIAL>(ptr);
                if (cred.CredentialBlob == IntPtr.Zero || cred.CredentialBlobSize == 0) return "";
                return Marshal.PtrToStringUni(cred.CredentialBlob, (int)cred.CredentialBlobSize / 2);
            }
            finally { CredFree(ptr); }
        }

        public static void Delete(string target)
        {
            if (!CredDeleteW(target, CRED_TYPE_GENERIC, 0) && Marshal.GetLastWin32Error() != ERROR_NOT_FOUND)
                throw new IOException("Das App-Passwort konnte nicht gelöscht werden.");
        }
    }
}
