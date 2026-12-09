using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DbxMySqlDebugger.Logging;

namespace DbxMySqlDebugger.Connections;

/// <summary>
/// Persists quick-connect passwords securely across all platforms:
/// <list type="bullet">
///   <item><description>Windows: DPAPI (<c>CurrentUser</c> scope)</description></item>
///   <item><description>macOS: Keychain via <c>/usr/bin/security</c> with AES-256-GCM (<c>0600</c>) fallback</description></item>
///   <item><description>Linux: libsecret (<c>secret-tool</c>) with AES-256-GCM (<c>0600</c>) fallback</description></item>
/// </list>
/// Passwords are never stored in plaintext and are never sent back to the frontend.
/// </summary>
public sealed class QuickSecretStore
{
    private const int CryptProtectUiForbidden = 0x1;
    private const string KeychainService = "dbx-mysql-debugger";
    private const string PrefixDpapi = "dpapi:";
    private const string PrefixAesGcm = "aesgcm:";
    private const string MarkerMacKeychain = "keychain:v1";
    private const string MarkerLibSecret = "libsecret:v1";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("dbx-mysql-debugger.quick-secrets.v1");

    private readonly object _gate = new();
    private readonly string _filePath;
    private readonly Dictionary<string, string> _entries = new(StringComparer.Ordinal);
    private readonly bool _preferFileFallback;

    public QuickSecretStore(string? filePath = null, bool preferFileFallback = false)
    {
        _filePath = filePath ?? ResolveDefaultPath();
        _preferFileFallback = preferFileFallback;
        Load();
    }

    public bool HasSecret(string id)
    {
        if (string.IsNullOrEmpty(id)) return false;
        lock (_gate) return _entries.ContainsKey(id);
    }

    public IReadOnlyList<string> SavedIds()
    {
        lock (_gate) return _entries.Keys.ToArray();
    }

    public string? TryGet(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        string? stored;
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out stored)) return null;
        }
        return UnprotectEntry(id, stored);
    }

    public void Save(string id, string password)
    {
        if (string.IsNullOrEmpty(id)) return;
        var encoded = ProtectEntry(id, password);
        if (encoded is null) return;
        lock (_gate)
        {
            _entries[id] = encoded;
            PersistLocked();
        }
    }

    public void Delete(string id)
    {
        if (string.IsNullOrEmpty(id)) return;
        string? existing;
        lock (_gate)
        {
            if (!_entries.Remove(id, out existing)) return;
            PersistLocked();
        }
        if (existing == MarkerMacKeychain && OperatingSystem.IsMacOS())
            DeleteMacKeychain(id);
        else if (existing == MarkerLibSecret && OperatingSystem.IsLinux())
            DeleteLibSecret(id);
    }

    private string? ProtectEntry(string id, string plaintext)
    {
        if (!_preferFileFallback)
        {
            if (OperatingSystem.IsWindows())
            {
                var dpapi = ProtectDpapi(plaintext);
                if (dpapi is not null) return PrefixDpapi + dpapi;
            }
            else if (OperatingSystem.IsMacOS())
            {
                if (SaveMacKeychain(id, plaintext)) return MarkerMacKeychain;
            }
            else if (OperatingSystem.IsLinux())
            {
                if (SaveLibSecret(id, plaintext)) return MarkerLibSecret;
            }
        }
        return ProtectAesGcm(plaintext);
    }

    private string? UnprotectEntry(string id, string stored)
    {
        if (stored == MarkerMacKeychain)
            return OperatingSystem.IsMacOS() ? ReadMacKeychain(id) : null;
        if (stored == MarkerLibSecret)
            return OperatingSystem.IsLinux() ? ReadLibSecret(id) : null;
        if (stored.StartsWith(PrefixAesGcm, StringComparison.Ordinal))
            return UnprotectAesGcm(stored[PrefixAesGcm.Length..]);
        if (stored.StartsWith(PrefixDpapi, StringComparison.Ordinal))
            return UnprotectDpapi(stored[PrefixDpapi.Length..]);
        // Legacy v0.7.x bare base64 DPAPI format on Windows.
        return UnprotectDpapi(stored);
    }

    private static string ResolveDefaultPath()
    {
        var dir = Log.DataDir is { Length: > 0 } dataDir
            ? dataDir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "dbx-mysql-debugger");
        return Path.Combine(dir, "quick-secrets.json");
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return;
            var raw = File.ReadAllText(_filePath, Encoding.UTF8);
            if (JsonNode.Parse(raw) is not JsonObject obj) return;
            foreach (var (key, node) in obj)
            {
                if (node is JsonValue val && val.TryGetValue(out string? text) && !string.IsNullOrEmpty(text))
                    _entries[key] = text;
            }
        }
        catch
        {
            // Ignore corrupted secret store; user can re-enter passwords.
        }
    }

    private void PersistLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var obj = new JsonObject();
            foreach (var (key, value) in _entries) obj[key] = value;
            var tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, obj.ToJsonString(), new UTF8Encoding(false));
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
            }
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch
        {
            // Secret persistence must never break a live connection.
        }
    }

    // ------------------------------------------------------------ Cross-platform AES-256-GCM fallback

    private byte[] DeriveMachineUserKey()
    {
        var material = new StringBuilder(256);
        material.Append("dbx-mysql-debugger:aesgcm:v1|");
        material.Append(Environment.UserName).Append('|');
        material.Append(Environment.MachineName).Append('|');
        material.Append(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)).Append('|');
        material.Append(Path.GetFullPath(_filePath));
        return SHA256.HashData(Encoding.UTF8.GetBytes(material.ToString()));
    }

    private string? ProtectAesGcm(string plaintext)
    {
        try
        {
            var key = DeriveMachineUserKey();
            var plainBytes = Encoding.UTF8.GetBytes(plaintext);
            var nonce = RandomNumberGenerator.GetBytes(12);
            var tag = new byte[16];
            var cipher = new byte[plainBytes.Length];
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plainBytes, cipher, tag, Entropy);

            var payload = new byte[12 + 16 + cipher.Length];
            Buffer.BlockCopy(nonce, 0, payload, 0, 12);
            Buffer.BlockCopy(tag, 0, payload, 12, 16);
            Buffer.BlockCopy(cipher, 0, payload, 28, cipher.Length);
            return PrefixAesGcm + Convert.ToBase64String(payload);
        }
        catch
        {
            return null;
        }
    }

    private string? UnprotectAesGcm(string encoded)
    {
        try
        {
            var payload = Convert.FromBase64String(encoded);
            if (payload.Length < 28) return null;
            var key = DeriveMachineUserKey();
            var nonce = payload.AsSpan(0, 12);
            var tag = payload.AsSpan(12, 16);
            var cipher = payload.AsSpan(28);
            var plain = new byte[cipher.Length];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, cipher, tag, plain, Entropy);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return null;
        }
    }

    // ------------------------------------------------------------ macOS Keychain (/usr/bin/security)

    private static bool SaveMacKeychain(string account, string password) =>
        RunHelper("/usr/bin/security", ["add-generic-password", "-U", "-s", KeychainService, "-a", account, "-w", password], stdin: null).ExitCode == 0;

    private static string? ReadMacKeychain(string account)
    {
        var res = RunHelper("/usr/bin/security", ["find-generic-password", "-s", KeychainService, "-a", account, "-w"], stdin: null);
        return res.ExitCode == 0 ? res.Stdout.TrimEnd('\r', '\n') : null;
    }

    private static void DeleteMacKeychain(string account) =>
        _ = RunHelper("/usr/bin/security", ["delete-generic-password", "-s", KeychainService, "-a", account], stdin: null);

    // ------------------------------------------------------------ Linux libsecret (secret-tool)

    private static bool SaveLibSecret(string account, string password) =>
        RunHelper("secret-tool", ["store", "--label=DBX MySQL Debugger", "service", KeychainService, "account", account], stdin: password).ExitCode == 0;

    private static string? ReadLibSecret(string account)
    {
        var res = RunHelper("secret-tool", ["lookup", "service", KeychainService, "account", account], stdin: null);
        return res.ExitCode == 0 ? res.Stdout.TrimEnd('\r', '\n') : null;
    }

    private static void DeleteLibSecret(string account) =>
        _ = RunHelper("secret-tool", ["clear", "service", KeychainService, "account", account], stdin: null);

    private static (int ExitCode, string Stdout) RunHelper(string fileName, string[] args, string? stdin)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardInput = stdin is not null,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            using var proc = Process.Start(psi);
            if (proc is null) return (-1, string.Empty);
            if (stdin is not null)
            {
                proc.StandardInput.Write(stdin);
                proc.StandardInput.Close();
            }
            var stdout = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(3000))
            {
                try { proc.Kill(); } catch { }
                return (-1, string.Empty);
            }
            return (proc.ExitCode, stdout);
        }
        catch
        {
            return (-1, string.Empty);
        }
    }

    // ------------------------------------------------------------ Windows DPAPI

    private static string? ProtectDpapi(string plaintext)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var inBlob = AllocBlob(plainBytes);
        var entropyBlob = AllocBlob(Entropy);
        var outBlob = default(DataBlob);
        try
        {
            if (!CryptProtectData(ref inBlob, null, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
                return null;
            var cipher = new byte[outBlob.cbData];
            if (outBlob.cbData > 0) Marshal.Copy(outBlob.pbData, cipher, 0, outBlob.cbData);
            return Convert.ToBase64String(cipher);
        }
        finally
        {
            FreeBlob(ref inBlob);
            FreeBlob(ref entropyBlob);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    private static string? UnprotectDpapi(string encoded)
    {
        if (!OperatingSystem.IsWindows()) return null;
        byte[] cipherBytes;
        try
        {
            cipherBytes = Convert.FromBase64String(encoded);
        }
        catch (FormatException)
        {
            return null;
        }
        var inBlob = AllocBlob(cipherBytes);
        var entropyBlob = AllocBlob(Entropy);
        var outBlob = default(DataBlob);
        try
        {
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
                return null;
            if (outBlob.cbData == 0) return string.Empty;
            var plain = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, plain, 0, outBlob.cbData);
            return Encoding.UTF8.GetString(plain);
        }
        finally
        {
            FreeBlob(ref inBlob);
            FreeBlob(ref entropyBlob);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    private static DataBlob AllocBlob(byte[] bytes)
    {
        if (bytes.Length == 0)
            return new DataBlob { cbData = 0, pbData = IntPtr.Zero };
        var ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return new DataBlob { cbData = bytes.Length, pbData = ptr };
    }

    private static void FreeBlob(ref DataBlob blob)
    {
        if (blob.pbData != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(blob.pbData);
            blob.pbData = IntPtr.Zero;
            blob.cbData = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
