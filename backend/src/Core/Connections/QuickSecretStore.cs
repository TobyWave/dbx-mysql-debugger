using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using DbxMySqlDebugger.Logging;

namespace DbxMySqlDebugger.Connections;

/// <summary>
/// Persists quick-connect passwords exclusively through OS-managed credential stores:
/// <list type="bullet">
///   <item><description>Windows: DPAPI (<c>CurrentUser</c> scope)</description></item>
///   <item><description>macOS: Keychain via <c>/usr/bin/security -i</c> over stdin (never passing secrets in argv)</description></item>
///   <item><description>Linux: libsecret (<c>secret-tool store</c>) over stdin</description></item>
/// </list>
/// Never silently degrades to file-derived obfuscation when no OS credential store is available,
/// never stores plaintext passwords, and never returns secrets to the frontend.
/// </summary>
public sealed class QuickSecretStore
{
    private const int CryptProtectUiForbidden = 0x1;
    private const string KeychainService = "dbx-mysql-debugger";
    private const string PrefixDpapi = "dpapi:";
    private const string PrefixMacB64 = "b64:";
    private const string MarkerMacKeychain = "keychain:v1";
    private const string MarkerLibSecret = "libsecret:v1";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("dbx-mysql-debugger.quick-secrets.v1");

    private readonly object _gate = new();
    private readonly string _filePath;
    private readonly Dictionary<string, string> _entries = new(StringComparer.Ordinal);
    private readonly bool _disableOsKeychain;

    public QuickSecretStore(string? filePath = null, bool disableOsKeychain = false)
    {
        _filePath = filePath ?? ResolveDefaultPath();
        _disableOsKeychain = disableOsKeychain;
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

    /// <summary>
    /// Saves <paramref name="password"/> using the OS credential store.
    /// Returns <c>false</c> without writing anything to disk if no OS credential store is available.
    /// </summary>
    public bool Save(string id, string password)
    {
        if (string.IsNullOrEmpty(id)) return false;
        var encoded = ProtectEntry(id, password);
        if (encoded is null)
        {
            Delete(id);
            return false;
        }
        lock (_gate)
        {
            _entries[id] = encoded;
            PersistLocked();
        }
        return true;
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
        if (_disableOsKeychain) return null;

        if (OperatingSystem.IsWindows())
        {
            var dpapi = ProtectDpapi(plaintext);
            return dpapi is not null ? PrefixDpapi + dpapi : null;
        }
        if (OperatingSystem.IsMacOS())
        {
            return SaveMacKeychain(id, plaintext) ? MarkerMacKeychain : null;
        }
        if (OperatingSystem.IsLinux())
        {
            return SaveLibSecret(id, plaintext) ? MarkerLibSecret : null;
        }
        return null;
    }

    private string? UnprotectEntry(string id, string stored)
    {
        if (_disableOsKeychain) return null;

        if (stored == MarkerMacKeychain)
            return OperatingSystem.IsMacOS() ? ReadMacKeychain(id) : null;
        if (stored == MarkerLibSecret)
            return OperatingSystem.IsLinux() ? ReadLibSecret(id) : null;
        if (stored.StartsWith(PrefixDpapi, StringComparison.Ordinal))
            return UnprotectDpapi(stored[PrefixDpapi.Length..]);
        // Legacy v0.7.x bare base64 DPAPI format on Windows only; refuse unsupported/legacy weak schemes.
        if (OperatingSystem.IsWindows() && !stored.Contains(':'))
            return UnprotectDpapi(stored);
        return null;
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

    // ------------------------------------------------------------ macOS Keychain (/usr/bin/security -i over stdin)

    public static string? BuildMacKeychainAddCommand(string account, string password)
    {
        // Reject characters that could break interactive `security -i` token parsing.
        if (string.IsNullOrWhiteSpace(account)) return null;
        foreach (var ch in account)
        {
            if (ch is '"' or '\'' or '\\' or '\r' or '\n' or '\0' || char.IsControl(ch))
                return null;
        }
        var encoded = PrefixMacB64 + Convert.ToBase64String(Encoding.UTF8.GetBytes(password));
        return $"add-generic-password -U -s \"{KeychainService}\" -a \"{account}\" -w \"{encoded}\"\n";
    }

    public static string DecodeMacKeychainValue(string raw)
    {
        var trimmed = raw.TrimEnd('\r', '\n');
        if (trimmed.StartsWith(PrefixMacB64, StringComparison.Ordinal))
        {
            try
            {
                return Encoding.UTF8.GetString(Convert.FromBase64String(trimmed[PrefixMacB64.Length..]));
            }
            catch (FormatException)
            {
                return trimmed;
            }
        }
        return trimmed;
    }

    private static bool SaveMacKeychain(string account, string password)
    {
        var command = BuildMacKeychainAddCommand(account, password);
        if (command is null) return false;
        // Pass the secret over `security -i` stdin so the password never appears in process argv / `ps`.
        return RunHelper("/usr/bin/security", ["-i"], stdin: command).ExitCode == 0;
    }

    private static string? ReadMacKeychain(string account)
    {
        var res = RunHelper("/usr/bin/security", ["find-generic-password", "-s", KeychainService, "-a", account, "-w"], stdin: null);
        return res.ExitCode == 0 ? DecodeMacKeychainValue(res.Stdout) : null;
    }

    private static void DeleteMacKeychain(string account) =>
        _ = RunHelper("/usr/bin/security", ["delete-generic-password", "-s", KeychainService, "-a", account], stdin: null);

    // ------------------------------------------------------------ Linux libsecret (secret-tool over stdin)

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
