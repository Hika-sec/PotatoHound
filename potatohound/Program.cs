// ============================================================================
//  PotatoHound (C# port of SeImpersonateAuditor.ps1)
//  Red team recon scanner for the "Potato" LPE family on Windows —
//  C2 friendly (run / execute-assembly)
//
//  - Runs WITHOUT elevation (pure scanner, read-only checks)
//  - Token privilege analysis via direct P/Invoke (no whoami parsing)
//  - OS build/edition/architecture, security policies (UAC, LSA PPL, CredGuard,
//    AppLocker, Device Guard, NTLM)
//  - Full service analysis (status, account, image path, unquoted paths,
//    writable images)
//  - Evidence-based checks for 17+ escalation vectors built from the actual
//    exploit mechanisms (see potato-exploits/ sources):
//    PrintSpoofer, GodPotato, JuicyPotatoNG, RottenPotatoNG, RoguePotato,
//    LocalPotato, SharpEfsPotato/EfsPotato, SweetPotato, BadPotato,
//    DCOMPotato (PrinterNotify + McpManagement), CoercedPotato, SigmaPotato,
//    HotPotato, RemotePotato0, GenericPotato, RogueWinRM, Rasman, CertPotato
//  - Ranked verdict: which potato fits THIS machine + confidence 0-10
//  - Console report + optional JSON
//
//  Usage:
//    PotatoHound.exe                 full report to console
//    PotatoHound.exe --json          print JSON to stdout
//    PotatoHound.exe --out <path>    save report to path (not written by default)
//    PotatoHound.exe --quiet         no console output
//    PotatoHound.exe --no-color      plain console output
//    PotatoHound.exe --vectors A,B   show vector details (only for listed vectors)
//    PotatoHound.exe --verbose       show the full 19-vector matrix (default: shortlist only)
//
//  Exit code: 0 = no strong vectors, N = number of VULNERABLE/LIKELY findings,
//             2 = fatal error. Handy for C2 scripting.
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;

namespace PotatoHound
{
    // ============================ P/INVOKE =================================
    internal static class Native
    {
        // ---- kernel32 / advapi32 : tokens ----
        [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr hObject);
        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);
        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool GetTokenInformation(IntPtr TokenHandle, int TokenInformationClass,
            IntPtr TokenInformation, int TokenInformationLength, out int ReturnLength);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        public static extern bool LookupPrivilegeNameW(string lpSystemName, ref LUID lpLuid,
            StringBuilder lpBuffer, ref uint cchBuffer);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        public static extern bool ConvertSidToStringSidW(IntPtr pSid, out string sidString);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
            IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        // ---- process token scan (accounts with SeImpersonate) ----
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, int nSize, out IntPtr lpNumberOfBytesRead);
        [DllImport("ntdll.dll")]
        public static extern int NtQueryInformationProcess(IntPtr ProcessHandle, int ProcessInformationClass,
            IntPtr ProcessInformation, uint ProcessInformationLength, out int ReturnLength);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        public static extern bool LookupAccountSidW(string lpSystemName, IntPtr Sid, StringBuilder lpName, ref uint cchName,
            StringBuilder lpDomain, ref uint cchDomain, out int peUse);

        // ---- console VT mode (ANSI colors on net48) ----
        [DllImport("kernel32.dll")] public static extern IntPtr GetStdHandle(int nStdHandle);
        [DllImport("kernel32.dll")] public static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);
        [DllImport("kernel32.dll")] public static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);
        public const int STD_OUTPUT_HANDLE = -11;
        public const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x0004;

        // ---- iphlpapi : tcp table ----
        [DllImport("iphlpapi.dll")]
        public static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int dwOutBufLen, uint sortOrder,
            uint ipVersion, uint tblClass, uint reserved);

        // ---- structures ----
        [StructLayout(LayoutKind.Sequential)] public struct LUID { public int LowPart; public uint HighPart; }

        // ---- constants ----
        public const uint TOKEN_QUERY = 0x0008;
        public const int TokenUser = 1, TokenGroups = 2, TokenPrivileges = 3, TokenType = 8,
                          TokenImpersonationLevel = 9, TokenElevationType = 18,
                          TokenIntegrityLevel = 25, TokenIsAppContainer = 32;

        public const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
        public const uint FILE_SHARE_RW = 0x3, OPEN_EXISTING = 3;
    }

    // ============================ DATA =====================================
    internal class PrivEntry { public string Name; public bool Enabled; public bool Removed; }
    internal class ServiceInfo
    {
        public string Name, DisplayName, State, Account, ImagePath;
        public bool Writable; public bool UnquotedPath; public string WriteReason;
    }
    internal class ProcPriv
    {
        public int Pid;
        public string ProcName, Account, Command = "";
        public bool Impersonate, AssignPrimary;
    }
    internal class AccountRow
    {
        public string Name;
        public bool Impersonate, AssignPrimary, Verified, PolicyDefault;
        public List<string> Contexts = new List<string>();
    }
    internal class Finding
    {
        public string Name;
        public string Requirement = "";
        public string Status;          // VULNERABLE | LIKELY | POSSIBLE | NOT_VULNERABLE | INFO
        public int Confidence;         // 0..10
        public string Mechanism;
        public string Tool;
        public string Mitigation;
        public string ExampleCommand;
        public List<string> Evidence = new List<string>();
    }

    internal class SystemInfo
    {
        public string Edition, Build, Version, Arch, CurrentUser, Domain, InstallDate;
        public int BuildNumber; public bool IsDomainMember; public bool IsDC;
    }
    internal class TokenInfo
    {
        public List<PrivEntry> Privileges = new List<PrivEntry>();
        public List<string> Groups = new List<string>();
        public string User; public int IntegrityLevel; public string IntegrityName;
        public bool IsElevatedFull; public bool IsAppContainer; public int ImpersonationLevel;
        public int TokenType;
        public bool SeImpersonate, SeAssignPrimaryToken, SeDebug, SeCreateToken, SeTcb, SeBackup, SeRestore, SeLoadDriver;
        // present = privilege is in the token and not removed (disabled OK) -
        // potato tools call AdjustTokenPrivileges themselves, so presence suffices
        public bool SeImpersonatePresent, SeAssignPrimaryTokenPresent;
        public string ServiceAccountKind = "";
    }
    internal class Policies
    {
        public bool UACEnabled = true, AppLocker, LsaPPL, LsaCfgProtected, CredentialGuard, DeviceGuard, AmsiPresent;
        public int? RestrictSendingNTLM, DisableDCAuthNTLM, DisableLocalAuthNTLM;
        public string Pspolicy = "Unknown";
        public List<string> AvEdr = new List<string>();
    }
    internal class ServiceScan
    {
        public List<ServiceInfo> All = new List<ServiceInfo>();
        public List<string> Unquoted = new List<string>();
        public List<string> WritableImages = new List<string>();
        public Dictionary<string, ServiceInfo> Key = new Dictionary<string, ServiceInfo>();
        public HashSet<string> WritableFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    // ============================ COLLECTORS ===============================
    internal static class Collector
    {
        static string RGet(string sub, string name)
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(sub))
                    if (k != null)
                    {
                        var v = k.GetValue(name);
                        return v == null ? null : v.ToString();
                    }
            }
            catch { }
            return null;
        }

        public static SystemInfo GetSystem()
        {
            var s = new SystemInfo();
            s.CurrentUser = WindowsIdentity.GetCurrent().Name;
            s.Arch = IntPtr.Size == 8 ? "x64" : "x86";
            s.Edition = RGet(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "ProductName") ?? "Windows";
            var cur = RGet(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentVersion") ?? "10.0";
            var bn = RGet(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber");
            s.Version = cur + (bn != null ? "." + bn : "");
            if (!int.TryParse(bn, out s.BuildNumber)) s.BuildNumber = Environment.OSVersion.Version.Build;
            s.Build = bn ?? s.BuildNumber.ToString();
            var idate = RGet(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "InstallDate");
            if (long.TryParse(idate, out long epoch))
                s.InstallDate = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(epoch).ToLocalTime().ToString("yyyy-MM-dd");
            // domain
            var dom = RGet(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "Domain")
                  ?? RGet(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "NV Domain");
            s.IsDomainMember = !string.IsNullOrEmpty(dom);
            s.Domain = string.IsNullOrEmpty(dom) ? "WORKGROUP" : dom.ToUpperInvariant();
            // DC?
            try { using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\NTDS\Parameters")) s.IsDC = k != null; } catch { }
            return s;
        }

        public static List<string> GetHotfixes()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Hotfixes"))
                    if (k != null) list0(set, k.GetSubKeyNames());
            }
            catch { }
            try
            {
                // Win10 1903+: hotfixes live under AppPatches (subkey names are KBxxxx)
                using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppPatches"))
                    if (k != null)
                    {
                        foreach (var sub in k.GetSubKeyNames())
                            if (sub.StartsWith("KB", StringComparison.OrdinalIgnoreCase)) set.Add(sub);
                    }
            }
            catch { }
            return set.ToList();
        }

        static void list0(HashSet<string> set, string[] names)
        {
            foreach (var n in names)
                if (n.StartsWith("KB", StringComparison.OrdinalIgnoreCase)) set.Add(n);
        }

        // ---- token ----
        static bool QueryTokenRaw(IntPtr tok, int cls, IntPtr buf, int bufLen, out int retLen)
        {
            retLen = 0;
            try { return Native.GetTokenInformation(tok, cls, buf, bufLen, out retLen); }
            catch { return false; }
        }

        static bool QueryRaw(int cls, IntPtr buf, int bufLen, out int retLen)
        {
            IntPtr tok = IntPtr.Zero;
            bool ok = false;
            try
            {
                if (Native.OpenProcessToken(Native.GetCurrentProcess(), Native.TOKEN_QUERY, out tok))
                    ok = QueryTokenRaw(tok, cls, buf, bufLen, out retLen);
                else retLen = 0;
            }
            catch { retLen = 0; }
            finally { if (tok != IntPtr.Zero) Native.CloseHandle(tok); }
            return ok;
        }

        static int QueryInt(int cls)
        {
            var buf = Marshal.AllocHGlobal(8); int len;
            try { return QueryRaw(cls, buf, 8, out len) ? Marshal.ReadInt32(buf) : -1; }
            finally { Marshal.FreeHGlobal(buf); }
        }

        public static TokenInfo GetToken()
        {
            var t = new TokenInfo();
            var id = WindowsIdentity.GetCurrent();
            t.User = id.Name;

            // integrity label: TOKEN_MANDATORY_LABEL = LUID_AND_ATTRIBUTES(12) + SID
            var ibuf = Marshal.AllocHGlobal(128); int ilen;
            try
            {
                if (QueryRaw(Native.TokenIntegrityLevel, ibuf, 128, out ilen))
                {
                    int subCount = Marshal.ReadByte(ibuf, 13); // SID header: rev(12), subCount(13), auth(14..19)
                    if (subCount == 3) t.IntegrityLevel = Marshal.ReadInt32(ibuf, 12 + 8 + 2 * 4); // S-1-16-<rid>
                }
            }
            finally { Marshal.FreeHGlobal(ibuf); }

            // privileges: TOKEN_PRIVILEGES = DWORD count + LUID_AND_ATTRIBUTES[12 bytes each]
            var pbuf = Marshal.AllocHGlobal(8192); int plen;
            try
            {
                if (QueryRaw(Native.TokenPrivileges, pbuf, 8192, out plen))
                {
                    int count = Marshal.ReadInt32(pbuf);
                    const int entry = 12; // LUID(8) + DWORD(4)
                    for (int i = 0; i < count; i++)
                    {
                        var luid = new Native.LUID
                        {
                            LowPart = Marshal.ReadInt32(pbuf, 4 + i * entry),
                            HighPart = (uint)Marshal.ReadInt32(pbuf, 4 + i * entry + 4)
                        };
                        uint attrs = (uint)Marshal.ReadInt32(pbuf, 4 + i * entry + 8);
                        var sb = new StringBuilder(256); uint sz = 256;
                        string name = null;
                        if (Native.LookupPrivilegeNameW(null, ref luid, sb, ref sz)) name = sb.ToString();
                        if (name != null)
                            t.Privileges.Add(new PrivEntry
                            {
                                Name = name,
                                Enabled = (attrs & 0x00000002) != 0,   // SE_PRIVILEGE_ENABLED
                                Removed = (attrs & 0x00000004) != 0    // SE_PRIVILEGE_REMOVED
                            });
                    }
                }
            }
            finally { Marshal.FreeHGlobal(pbuf); }

            // groups: TOKEN_GROUP = PLONG_PTR Sid + DWORD attrs (12/8 bytes)
            var gbuf = Marshal.AllocHGlobal(65536); int glen;
            try
            {
                if (QueryRaw(Native.TokenGroups, gbuf, 65536, out glen))
                {
                    int count = Marshal.ReadInt32(gbuf);
                    int esz = IntPtr.Size == 8 ? 12 : 8;
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr sidPtr = Marshal.ReadIntPtr(gbuf, 4 + i * esz);
                        if (sidPtr != IntPtr.Zero)
                        {
                            string sid;
                            if (Native.ConvertSidToStringSidW(sidPtr, out sid)) t.Groups.Add(sid);
                        }
                    }
                }
            }
            finally { Marshal.FreeHGlobal(gbuf); }

            t.IsElevatedFull = QueryInt(Native.TokenElevationType) == 2; // TokenElevationTypeFull
            t.ImpersonationLevel = QueryInt(Native.TokenImpersonationLevel);
            t.TokenType = QueryInt(Native.TokenType);

            var abuf = Marshal.AllocHGlobal(4); int alen;
            try
            {
                if (QueryRaw(Native.TokenIsAppContainer, abuf, 4, out alen))
                    t.IsAppContainer = Marshal.ReadInt32(abuf) != 0;
            }
            finally { Marshal.FreeHGlobal(abuf); }

            switch (t.IntegrityLevel)
            {
                case 0x00000000: t.IntegrityName = "Low"; break;
                case 0x00001000: t.IntegrityName = "Medium"; break;
                case 0x00002000: t.IntegrityName = "High"; break;
                case 0x00003000: t.IntegrityName = "System"; break;
                default: t.IntegrityName = t.IntegrityLevel == 0 ? "Unknown" : ("0x" + t.IntegrityLevel.ToString("X8")); break;
            }

            bool has(string p)
            {
                var f = t.Privileges.FirstOrDefault(x => x.Name == p);
                return f != null && f.Enabled && !f.Removed;
            }
            bool hasPresent(string p)
            {
                var f = t.Privileges.FirstOrDefault(x => x.Name == p);
                return f != null && !f.Removed; // enabled OR disabled-but-held: tool can AdjustTokenPrivileges
            }
            t.SeImpersonate = has("SeImpersonatePrivilege");
            t.SeImpersonatePresent = hasPresent("SeImpersonatePrivilege");
            t.SeAssignPrimaryToken = has("SeAssignPrimaryTokenPrivilege");
            t.SeAssignPrimaryTokenPresent = hasPresent("SeAssignPrimaryTokenPrivilege");
            t.SeDebug = has("SeDebugPrivilege");
            t.SeCreateToken = has("SeCreateTokenPrivilege");
            t.SeTcb = has("SeTcbPrivilege");
            t.SeBackup = has("SeBackupPrivilege");
            t.SeRestore = has("SeRestorePrivilege");
            t.SeLoadDriver = has("SeLoadDriverPrivilege");

            var u = id.Name ?? "";
            if (u.StartsWith("IIS APPPOOL\\", StringComparison.OrdinalIgnoreCase) ||
                u.StartsWith("IUSR\\", StringComparison.OrdinalIgnoreCase) ||
                u.StartsWith("IWAM\\", StringComparison.OrdinalIgnoreCase))
                t.ServiceAccountKind = "IIS";
            else if (u.StartsWith("MSSQL", StringComparison.OrdinalIgnoreCase))
                t.ServiceAccountKind = "MSSQL";
            else if (u.EndsWith("$") || u.StartsWith("NT SERVICE\\"))
                t.ServiceAccountKind = "virtual service";
            return t;
        }

        static bool RegQ64(string sub, string name, out object val)
        {
            val = null;
            foreach (var view in new[] { Microsoft.Win32.RegistryView.Registry64, Microsoft.Win32.RegistryView.Registry32 })
            {
                try
                {
                    using (var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, view))
                    using (var k = baseKey.OpenSubKey(sub))
                        if (k != null) val = k.GetValue(name);
                    if (val != null) return true;
                }
                catch { }
            }
            return false;
        }

        public static Policies GetPolicies()
        {
            var p = new Policies();
            object v;
            if (RegQ64(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA", out v) && v is int)
                p.UACEnabled = (int)v == 1;

            try
            {
                using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\SrpV2"))
                    p.AppLocker = k != null;
            }
            catch { }

            p.LsaPPL = RegQ64(@"SYSTEM\CurrentControlSet\Control\Lsa", "RunAsPPL", out v) && v is int && (int)v == 1;
            if (RegQ64(@"SYSTEM\CurrentControlSet\Control\Lsa", "LsaCfgFlags", out v) && v is int)
                p.LsaCfgProtected = ((int)v & 0x1) != 0;

            p.CredentialGuard = RegQ64(@"SYSTEM\CurrentControlSet\Control\Session Manager\Protection\Policy", "LsaProtectedCredentialGuard", out v)
                                && v is int && (int)v == 1;

            p.DeviceGuard = RegQ64(@"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios", "HVCEnabled", out v) && v is int && (int)v == 1;

            if (RegQ64(@"SYSTEM\CurrentControlSet\Control\Lsa\MSV1_0", "RestrictSendingNTLMTraffic", out v) && v is int) p.RestrictSendingNTLM = (int)v;
            if (RegQ64(@"SYSTEM\CurrentControlSet\Control\Lsa\MSV1_0", "DisableDomainControllerAuth", out v) && v is int) p.DisableDCAuthNTLM = (int)v;
            if (RegQ64(@"SYSTEM\CurrentControlSet\Control\Lsa\MSV1_0", "DisableLocalAuth", out v) && v is int) p.DisableLocalAuthNTLM = (int)v;

            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\PowerShell\1\ShellIds\Microsoft.PowerShell"))
                    if (k != null && k.GetValue("ExecutionPolicy") is string s) p.Pspolicy = s;
            }
            catch { }

            try { p.AmsiPresent = File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "amsi.dll")); } catch { }

            // AV/EDR via process names (exact match to avoid false positives)
            var exactSigs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "MsMpEng", "avp", "klnagent", "bdagent", "CSFalconService", "sentinelsvchost",
                "SentinelAgent", "CylanceSvc", "ekrn", "Msse", "SfAvTray", "mbam", "MBAMService",
                "normanscanner", "GDataAV", "360tray", "huose", "WebSecurityService", "sophos",
                "SophosSAV", "SavRoamSrv", "F-Secure", "fsav", "F-SecureHShell", "TencentTray",
                "KasperskyService", "klscecat", "BDSmartAgent", "FalconSensor", "falcon", "CylanceAgent"
            };
            var partialSigs = new[] { "sophos", "crowdstrike", "sentinel" };
            try
            {
                foreach (var pr in Process.GetProcesses())
                {
                    string n = pr.ProcessName;
                    if (exactSigs.Contains(n) || partialSigs.Any(s => n.IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0))
                        p.AvEdr.Add(n);
                    pr.Dispose();
                }
                p.AvEdr = p.AvEdr.Distinct().OrderBy(x => x).ToList();
            }
            catch { }
            if (p.AvEdr.Count == 0)
            {
                try
                {
                    using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\WinDefend"))
                        if (k != null) p.AvEdr.Add("Windows Defender (WinDefend)");
                }
                catch { }
            }
            return p;
        }

        // ---- DCOM CLSID (64 + 32 bit views) ----
        public static bool ClsidRegistered(string clsid)
        {
            clsid = clsid.Trim('{', '}');
            foreach (var view in new[] { Microsoft.Win32.RegistryView.Registry64, Microsoft.Win32.RegistryView.Registry32 })
            {
                try
                {
                    using (var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, view))
                    using (var k = baseKey.OpenSubKey(@"SOFTWARE\Classes\CLSID\{" + clsid + "}"))
                        if (k != null) return true;
                }
                catch { }
            }
            return false;
        }

        // ---- services ----
        internal static bool IsStandardAccount(string a)
        {
            if (string.IsNullOrEmpty(a)) return true;
            string s = a.Trim().ToLowerInvariant();
            return s == "localsystem" || s == "local system" || s == ".\\user" || s == "." ||
                   s == "nt authority\\localsystem" || s == "nt authority\\localservice" ||
                   s == "nt authority\\networkservice" || s == "nt authority\\system" ||
                   s == "local account" || s == "local account - no logon" || s == ".globalaccount";
        }

        // ---- PEB command line (for svchost -k groups) ----
        static bool NtQIPebs(IntPtr ph, out IntPtr peb)
        {
            peb = IntPtr.Zero;
            try
            {
                bool x64 = IntPtr.Size == 8;
                var buf = Marshal.AllocHGlobal(x64 ? 48 : 32);
                try
                {
                    int retLen;
                    if (Native.NtQueryInformationProcess(ph, 0, buf, (uint)(x64 ? 48 : 32), out retLen) != 0) return false;
                    peb = Marshal.ReadIntPtr(buf, x64 ? 8 : 4);
                    return peb != IntPtr.Zero;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            catch { return false; }
        }

        static string GetCmdLine(IntPtr ph)
        {
            try
            {
                bool x64 = IntPtr.Size == 8;
                IntPtr peb;
                if (!NtQIPebs(ph, out peb)) return "";
                IntPtr nr;
                byte[] b = new byte[x64 ? 8 : 4];
                if (!Native.ReadProcessMemory(ph, new IntPtr(peb.ToInt64() + (x64 ? 0x20 : 0x18)), b, b.Length, out nr)) return "";
                long ppAddr = x64 ? BitConverter.ToInt64(b, 0) : (uint)BitConverter.ToInt32(b, 0);
                if (ppAddr == 0) return "";
                byte[] us = new byte[16];
                if (!Native.ReadProcessMemory(ph, new IntPtr(ppAddr + (x64 ? 0x70 : 0x38)), us, 16, out nr)) return "";
                ushort len = BitConverter.ToUInt16(us, 0);
                long bufAddr = x64 ? BitConverter.ToInt64(us, 8) : (uint)BitConverter.ToInt32(us, 4);
                if (len == 0 || bufAddr == 0 || len > 8192) return "";
                byte[] cmd = new byte[len];
                if (!Native.ReadProcessMemory(ph, new IntPtr(bufAddr), cmd, len, out nr)) return "";
                int n = nr.ToInt32();
                if (n <= 0 || (n & 1) == 1) n = len;
                return Encoding.Unicode.GetString(cmd, 0, n);
            }
            catch { return ""; }
        }

        // ---- live token scan: which processes have SeImpersonate/SeAssignPrimaryToken ----
        public static List<ProcPriv> GetProcessesWithPrivs()
        {
            var list = new List<ProcPriv>();
            try
            {
                foreach (var pr in Process.GetProcesses())
                {
                    int pid; string pname;
                    try { pid = pr.Id; pname = pr.ProcessName; }
                    finally { pr.Dispose(); }
                    try
                    {
                        // OpenProcessToken needs PROCESS_QUERY_INFORMATION in the handle;
                        // fall back to QUERY_LIMITED_INFORMATION (token query will fail,
                        // but the process is still enumerable by name for contexts).
                        IntPtr ph = Native.OpenProcess(0x0410 /*QUERY_INFORMATION | VM_READ*/, false, pid);
                        if (ph == IntPtr.Zero) ph = Native.OpenProcess(0x1010 /*QUERY_LIMITED_INFORMATION | VM_READ*/, false, pid);
                        if (ph == IntPtr.Zero) continue;
                        try
                        {
                            IntPtr tok = IntPtr.Zero;
                            if (!Native.OpenProcessToken(ph, Native.TOKEN_QUERY, out tok)) continue;
                            try
                            {
                                // user account
                                string account = null;
                                var ub = Marshal.AllocHGlobal(256); int ulen;
                                try
                                {
                                    if (QueryTokenRaw(tok, Native.TokenUser, ub, 256, out ulen))
                                    {
                                        IntPtr sidPtr = Marshal.ReadIntPtr(ub);
                                        if (sidPtr != IntPtr.Zero)
                                        {
                                            uint nameLen = 256, domLen = 256;
                                            var nameSb = new StringBuilder(256);
                                            var domSb = new StringBuilder(256);
                                            int sidType;
                                            if (Native.LookupAccountSidW(null, sidPtr, nameSb, ref nameLen, domSb, ref domLen, out sidType)
                                                && nameSb.Length > 0)
                                                account = (domSb.Length > 0 ? domSb.ToString() + "\\" : "") + nameSb.ToString();
                                            // well-known SIDs: canonical names (LookupAccountSid is locale-dependent: e.g. "СИСТЕМА")
                                            if (account != null)
                                            {
                                                try
                                                {
                                                    var s = new System.Security.Principal.SecurityIdentifier(sidPtr).Value;
                                                    if (s == "S-1-5-18") account = "NT AUTHORITY\\SYSTEM";
                                                    else if (s == "S-1-5-19") account = "NT AUTHORITY\\LOCAL SERVICE";
                                                    else if (s == "S-1-5-20") account = "NT AUTHORITY\\NETWORK SERVICE";
                                                }
                                                catch { }
                                            }
                                        }
                                    }
                                }
                                finally { Marshal.FreeHGlobal(ub); }

                                // privileges
                                bool imp = false, apt = false;
                                var pb = Marshal.AllocHGlobal(8192); int plen;
                                try
                                {
                                    if (QueryTokenRaw(tok, Native.TokenPrivileges, pb, 8192, out plen))
                                    {
                                        int count = Marshal.ReadInt32(pb);
                                        const int entry = 12;
                                        for (int i = 0; i < count && (4 + (i + 1) * entry) <= plen; i++)
                                        {
                                            var luid = new Native.LUID
                                            {
                                                LowPart = Marshal.ReadInt32(pb, 4 + i * entry),
                                                HighPart = (uint)Marshal.ReadInt32(pb, 4 + i * entry + 4)
                                            };
                                            uint attrs = (uint)Marshal.ReadInt32(pb, 4 + i * entry + 8);
                                            // presence (not removed) is the right test: a potato tool
                                            // holding the privilege can AdjustTokenPrivileges itself
                                            if ((attrs & 0x4) != 0) continue;
                                            var sb = new StringBuilder(256); uint sz = 256;
                                            if (!Native.LookupPrivilegeNameW(null, ref luid, sb, ref sz)) continue;
                                            string n = sb.ToString();
                                            if (n == "SeImpersonatePrivilege") imp = true;
                                            else if (n == "SeAssignPrimaryTokenPrivilege") apt = true;
                                        }
                                    }
                                }
                                finally { Marshal.FreeHGlobal(pb); }

                                if (account != null)
                                    list.Add(new ProcPriv
                                    {
                                        Pid = pid, ProcName = pname, Account = account,
                                        Impersonate = imp, AssignPrimary = apt,
                                        Command = GetCmdLine(ph)
                                    });
                            }
                            finally { Native.CloseHandle(tok); }
                        }
                        finally { Native.CloseHandle(ph); }
                    }
                    catch { }
                }
            }
            catch { }
            return list;
        }

        // ---- local accounts (WMI: locale-independent, works non-elevated;
        //      netapi32 is hooked/broken on some systems) ----
        public static List<string> GetLocalUsers()
        {
            var names = new List<string>();
            try
            {
                using (var searcher = new System.Management.ManagementObjectSearcher(
                    "root\\cimv2", "SELECT Name, Domain FROM Win32_UserAccount WHERE LocalAccount=TRUE"))
                using (var col = searcher.Get())
                    foreach (System.Management.ManagementObject mo in col)
                    {
                        var n = mo["Name"] as string;
                        var d = mo["Domain"] as string;
                        if (!string.IsNullOrEmpty(n)) names.Add((string.IsNullOrEmpty(d) ? "" : d + "\\") + n);
                    }
            }
            catch { }
            return names;
        }

        public static List<string> GetLocalAdmins()
        {
            var names = new List<string>();
            try
            {
                // Win32_GroupUser WMI provider is unreliable; Get-LocalGroupMember works everywhere
                var psi = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell\\v1.0\\powershell.exe"),
                    Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; (Get-LocalGroupMember -SID 'S-1-5-32-544' -ErrorAction SilentlyContinue).Name | Out-String\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
                using (var p = Process.Start(psi))
                {
                    string outp = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(20000);
                    foreach (var line in outp.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string n = line.Trim();
                        if (n.Length > 0 && !n.Contains("Exception")) names.Add(n);
                    }
                }
            }
            catch { }
            return names;
        }

        // ---- svchost groups -> services (SharedDLLs) ----
        public static Dictionary<string, List<string>> GetSvchostGroups()
        {
            var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs"))
                    if (k != null)
                        foreach (var vn in k.GetValueNames())
                        {
                            var v = k.GetValue(vn) as string;
                            if (v == null) continue;
                            var parts = v.Split(';');
                            if (parts.Length < 2 || !parts[0].EndsWith("svchost.exe", StringComparison.OrdinalIgnoreCase)) continue;
                            var lst = new List<string>();
                            for (int i = 1; i < parts.Length; i++)
                                if (!string.IsNullOrEmpty(parts[i])) lst.Add(parts[i]);
                            if (lst.Count > 0) map[vn] = lst;
                        }
            }
            catch { }
            return map;
        }

        // ---- who has the required privileges (live tokens + default policy) ----
        public static List<AccountRow> GetAccounts(ServiceScan svcs)
        {
            var rows = new Dictionary<string, AccountRow>(StringComparer.OrdinalIgnoreCase);
            AccountRow Add(string name)
            {
                AccountRow r;
                if (!rows.TryGetValue(name, out r)) { r = new AccountRow { Name = name }; rows[name] = r; }
                return r;
            }

            var admins = GetLocalAdmins();
            var locals = GetLocalUsers();
            var procs = GetProcessesWithPrivs();
            var svchostGroups = GetSvchostGroups();

            // live-verified processes with the privileges
            foreach (var p in procs)
            {
                if (!p.Impersonate && !p.AssignPrimary) continue;
                var r = Add(p.Account);
                r.Impersonate |= p.Impersonate;
                r.AssignPrimary |= p.AssignPrimary;
                r.Verified = true;
                string ctx = p.ProcName + " (pid " + p.Pid + ")";
                if (p.ProcName.ToLowerInvariant() == "svchost" && p.Command.IndexOf("-k ", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    int k = p.Command.IndexOf("-k ", StringComparison.OrdinalIgnoreCase) + 3;
                    string grp = p.Command.Substring(k).Split(' ')[0];
                    List<string> grpsvcs;
                    if (svchostGroups.TryGetValue(grp, out grpsvcs) && grpsvcs.Count > 0)
                        ctx += " [" + grp + ": " + string.Join(",", grpsvcs.Take(3)) + (grpsvcs.Count > 3 ? ",..." : "") + "]";
                }
                if (r.Contexts.Count < 4 && !r.Contexts.Contains(ctx)) r.Contexts.Add(ctx);
            }

            // local admins: default policy grants SeImpersonate (non-DC)
            foreach (var a in admins)
            {
                var r = Add(a);
                if (!r.Verified) { r.Impersonate = true; r.PolicyDefault = true; }
                if (!r.Contexts.Contains("local Administrators (elevated shell)")) r.Contexts.Add("local Administrators (elevated shell)");
            }

            // IIS app pool identities: SeImpersonate by default
            foreach (var u in locals)
                if (u.StartsWith("IIS APPPOOL\\", StringComparison.OrdinalIgnoreCase))
                {
                    var r = Add(u);
                    if (!r.Verified) { r.Impersonate = true; r.PolicyDefault = true; }
                    if (!r.Contexts.Contains("IIS app pool identity")) r.Contexts.Add("IIS app pool identity");
                }

            // running services under non-standard accounts (context hint)
            var svcByAcc = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in svcs.All.Where(s => s.State == "Running"))
            {
                if (string.IsNullOrEmpty(s.Account) || IsStandardAccount(s.Account)) continue;
                if (!svcByAcc.ContainsKey(s.Account)) svcByAcc[s.Account] = new List<string>();
                if (svcByAcc[s.Account].Count < 5) svcByAcc[s.Account].Add(s.Name);
            }
            foreach (var kv in svcByAcc)
            {
                var r = Add(kv.Key);
                string ctx = "service: " + string.Join(",", kv.Value.Take(3)) + (kv.Value.Count > 3 ? ",..." : "");
                if (!r.Contexts.Contains(ctx)) r.Contexts.Add(ctx);
                if (kv.Key.IndexOf("localservice", StringComparison.OrdinalIgnoreCase) >= 0 && !r.Verified)
                {
                    r.Impersonate = true; r.PolicyDefault = true; // LocalService has SeImpersonate since Win8
                }
            }

            return rows.Values.Where(r => r.Impersonate || r.AssignPrimary)
                              .OrderByDescending(r => r.Verified).ThenBy(r => r.Name).ToList();
        }

        static void EnrichService(ServiceInfo si)
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + si.Name))
                {
                    if (k == null) return;
                    si.ImagePath = k.GetValue("ImagePath") as string;
                    si.DisplayName = (k.GetValue("DisplayName") as string) ?? si.DisplayName;
                    var acc = k.GetValue("ObjectName") as string;
                    si.Account = acc ?? "(none)";
                }
            }
            catch { }
        }

        public static ServiceScan GetServices()
        {
            var scan = new ServiceScan();
            try
            {
                // Managed SCM (System.ServiceProcess) — robust across integrity levels
                foreach (var sc in ServiceController.GetServices())
                {
                    var si = new ServiceInfo
                    {
                        Name = sc.ServiceName,
                        DisplayName = sc.DisplayName,
                        State = sc.Status.ToString()
                    };
                    EnrichService(si); // ImagePath / ObjectName (service account) from registry
                    scan.All.Add(si);
                    if (si.Name == "Spooler" || si.Name == "Efs" || si.Name == "RpcSs" || si.Name == "DcomLaunch" ||
                        si.Name == "WinRM" || si.Name == "BITS" || si.Name == "McpManagementService" ||
                        si.Name == "UmRdpService" || si.Name == "RemoteAccess" || si.Name == "LanmanServer")
                        scan.Key[si.Name] = si;
                }
            }
            catch { }

            // unquoted service paths + writable images
            var id = WindowsIdentity.GetCurrent();
            foreach (var si in scan.All)
            {
                if (string.IsNullOrEmpty(si.ImagePath)) continue;
                string pth = si.ImagePath.Trim();
                if (pth.StartsWith("\"")) continue;
                if (pth.Contains(" "))
                {
                    // unquoted only if the first token is NOT an existing file
                    // (svchost.exe -k netsvcs is an exe with args, not an unquoted path)
                    string first = pth.Split(' ')[0];
                    bool firstIsFile;
                    try { firstIsFile = File.Exists(first); } catch { firstIsFile = false; }
                    if (!firstIsFile)
                    {
                        si.UnquotedPath = true;
                        scan.Unquoted.Add(si.Name + " -> " + si.ImagePath);
                    }
                }
                try
                {
                    // for "exe.exe -k netsvcs" style images, the file is the first token
                    string file = pth;
                    int sp = pth.IndexOf(' ');
                    if (sp > 0) file = pth.Substring(0, sp);
                    var fi = new FileInfo(file);
                    if (!fi.Exists) continue;
                    var acl = File.GetAccessControl(file, System.Security.AccessControl.AccessControlSections.Access);
                    foreach (var aceObj in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                    {
                        if (!(aceObj is System.Security.AccessControl.FileSystemAccessRule)) continue;
                        var fa = (System.Security.AccessControl.FileSystemAccessRule)aceObj;
                        if ((fa.FileSystemRights & (System.Security.AccessControl.FileSystemRights.WriteData |
                                                    System.Security.AccessControl.FileSystemRights.Modify |
                                                    System.Security.AccessControl.FileSystemRights.FullControl)) == 0) continue;
                        var sid = fa.IdentityReference as SecurityIdentifier;
                        string s = sid == null ? fa.IdentityReference.ToString() : sid.ToString();
                        bool granted = s == "S-1-5-11" || s == "S-1-5-18" || s == id.User.ToString();
                        if (!granted)
                        {
                            try { granted = id.Groups.Contains(new SecurityIdentifier(s)); } catch { }
                        }
                        if (granted)
                        {
                            si.Writable = true;
                            si.WriteReason = s;
                            if (scan.WritableFiles.Add(file))
                                scan.WritableImages.Add(si.Name + " -> " + file + " (" + s + ")");
                            break;
                        }
                    }
                }
                catch { }
            }
            return scan;
        }

        public static bool NamedPipeWritable(string pipe)
        {
            IntPtr h = Native.CreateFileW(@"\\.\pipe\" + pipe, Native.GENERIC_READ | Native.GENERIC_WRITE, Native.FILE_SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return false;
            Native.CloseHandle(h);
            return true;
        }

        public static List<Tuple<int, int, int>> GetTcpTable()
        {
            var res = new List<Tuple<int, int, int>>();
            try
            {
                int len = 0;
                if (Native.GetExtendedTcpTable(IntPtr.Zero, ref len, 1, 4, 5, 0) != 0 || len == 0) return res;
                IntPtr tbl = Marshal.AllocHGlobal(len);
                try
                {
                    if (Native.GetExtendedTcpTable(tbl, ref len, 1, 4, 5, 0) == 0)
                    {
                        int count = Marshal.ReadInt32(tbl, 0);
                        int off = 4;
                        for (int i = 0; i < count; i++)
                        {
                            int state = Marshal.ReadInt32(tbl, off);
                            int lport = (ushort)Marshal.ReadInt32(tbl, off + 8);
                            int pid = Marshal.ReadInt32(tbl, off + 14);
                            res.Add(Tuple.Create(lport, pid, state));
                            off += 20;
                        }
                    }
                }
                finally { Marshal.FreeHGlobal(tbl); }
            }
            catch { }
            return res;
        }

        public static bool PortListening(int port)
        {
            try { return GetTcpTable().Any(x => x.Item1 == port && x.Item3 == 2); } // MIB_TCP_STATE_LISTEN = 2
            catch { return false; }
        }

        public static bool CanBindPort(int port)
        {
            try
            {
                // loopback bind: proves the port is free WITHOUT triggering the
                // Windows Firewall / UAC prompt (that only fires for non-loopback binds)
                var l = new System.Net.Sockets.TcpListener(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, port));
                l.Start(); l.Stop();
                return true;
            }
            catch { return false; }
        }
    }

    // ============================ CHECKS ===================================
    internal static class Checks
    {
        static bool Running(ServiceScan s, string name)
        {
            ServiceInfo si;
            return s.Key.TryGetValue(name, out si) && si.State == "Running";
        }

        public static List<Finding> RunAll(SystemInfo sys, TokenInfo tok, Policies pol, ServiceScan svcs, List<string> hotfixes, string[] only)
        {
            var f = new List<Finding>();
            bool sel(string n) { return only == null || only.Any(x => x.Equals(n, StringComparison.OrdinalIgnoreCase)); }
            bool kb(string[] ks) { return ks.Any(k => hotfixes.Contains(k)); }
            // enabled in token (for tools that do NOT call AdjustTokenPrivileges)
            bool imp = tok.SeImpersonate, apt = tok.SeAssignPrimaryToken;
            // present in token (disabled OK - tool enables it via AdjustTokenPrivileges itself)
            bool impP = tok.SeImpersonatePresent, aptP = tok.SeAssignPrimaryTokenPresent;
            bool privP = impP || aptP;
            bool privE = imp || apt;

            // ---------- 1. PrintSpoofer (CVE-2021-34534) ----------
            if (sel("PrintSpoofer"))
            {
                var fd = new Finding { Name = "PrintSpoofer", Mechanism = "Spooler RPC via \\pipe\\spoolss: hijack SetPrinterDefaults to run as SYSTEM", Tool = "itm4n/PrintSpoofer", Mitigation = "Disable Print Spooler, run spooler as limited account", ExampleCommand = "PrintSpoofer_x64.exe cmd.exe" };
                bool spool = Running(svcs, "Spooler");
                bool pipe = false;
                try { pipe = Collector.NamedPipeWritable("spoolss"); } catch { }
                if (!spool) fd.Evidence.Add("Spooler service not running");
                else
                {
                    fd.Evidence.Add("Spooler service is RUNNING");
                    if (pipe) fd.Evidence.Add("RW access to \\\\.\\pipe\\spoolss confirmed");
                    else fd.Evidence.Add("spoolss pipe not directly accessible from this context (RPC path may still work)");
                }
                bool patched = kb(new[] { "KB5005565", "KB5005573", "KB5005569", "KB5005568", "KB5005566" });
                if (patched) fd.Evidence.Add("Sep-2021 spooler patches present (mitigates related CVEs; PrintSpoofer vector often persists)");
                if (impP && !imp) fd.Evidence.Add("SeImpersonatePrivilege present but disabled - tool enables it itself (AdjustTokenPrivileges)");
                if (spool && impP)
                {
                    fd.Status = pipe ? "VULNERABLE" : "LIKELY";
                    fd.Confidence = pipe ? (patched ? 7 : 9) : (patched ? 5 : 7);
                }
                else if (spool) { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 2; fd.Evidence.Add("SeImpersonatePrivilege not in current token (tool requires it; runs from a service/app-pool holding it)"); }
                else { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 1; }
                f.Add(fd);
            }

            // ---------- 2. GodPotato (RPCSS OXID/DCOM, build >= 17763) ----------
            if (sel("GodPotato"))
            {
                var fd = new Finding { Name = "GodPotato", Mechanism = "DCOM activation via RPCSS OXID flaw: activate built-in CLSID, OLE32 unmarshal in SYSTEM context", Tool = "BeichenDream/GodPotato", Mitigation = "Apply 2024 CUs (Win11 24H2 / 23H2+), restrict DCOM", ExampleCommand = "GodPotato.exe -cmd \"cmd /c whoami\"" };
                bool rpc = Running(svcs, "RpcSs"), dcom = Running(svcs, "DcomLaunch");
                fd.Evidence.Add("OS build " + sys.BuildNumber);
                fd.Evidence.Add("RpcSs: " + (rpc ? "running" : "NOT running"));
                fd.Evidence.Add("DcomLaunch: " + (dcom ? "running" : "NOT running"));
                if (impP && !imp) fd.Evidence.Add("SeImpersonatePrivilege present but disabled - tool enables it itself");
                // HARD CUTOFF: the 2024 DCOM/OXID fix ships out of box with build 26100 (Win11 24H2)
                if (sys.BuildNumber >= 26100)
                {
                    fd.Status = "NOT_VULNERABLE"; fd.Confidence = 8;
                    fd.Evidence.Add("HARD CUTOFF: build " + sys.BuildNumber + " >= 26100 (Win11 24H2) - patched from this build (2024 DCOM/OXID CUs shipped out of box)");
                }
                else if (sys.BuildNumber >= 9200 && rpc && dcom && impP)
                {
                    if (sys.BuildNumber >= 22631)
                    {
                        fd.Status = "LIKELY"; fd.Confidence = 6;
                        fd.Evidence.Add("Build 22631..26099 (Win11 23H2) - fixed only by Apr/May-2024 CUs, not out of box - verify hotfix list (patched from build 26100)");
                    }
                    else
                    {
                        fd.Status = "VULNERABLE"; fd.Confidence = 8;
                        fd.Evidence.Add("Build 9200..22630 (Win8 .. Win11 22H2) - known affected range (patched from build 26100)");
                        fd.Evidence.Add("Note: Apr/May-2024 DCOM CUs may fix this build too (backport) - verify hotfix list");
                    }
                }
                else if (sys.BuildNumber < 9200) { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 1; fd.Evidence.Add("Build < 9200 (pre-Win8): GodPotato not applicable - try JuicyPotatoNG/RottenPotatoNG"); }
                else if (!rpc || !dcom) { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 2; fd.Evidence.Add("DCOM services not running (RpcSs and DcomLaunch both required)"); }
                else { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 5; fd.Evidence.Add("SeImpersonatePrivilege not in current token (tool requires it)"); }
                f.Add(fd);
            }

            // ---------- 3. JuicyPotatoNG (DCOM CLSID redirection) ----------
            if (sel("JuicyPotato"))
            {
                var fd = new Finding { Name = "JuicyPotatoNG", Mechanism = "DCOM LocalActivation: CoCreateInstance on vulnerable CLSID -> local server binds to our listener -> OLE unmarshal with our command", Tool = "ohpe/juicy-potato (NG)", Mitigation = "Restrict DCOM launch permissions, remove vulnerable CLSIDs", ExampleCommand = "JuicyPotatoNG_x64.exe -c 4991D34B-80A1-4291-83B6-3328366B9097 -p cmd.exe" };
                string[] clsids = {
                    "4991D34B-80A1-4291-83B6-3328366B9097", // BITS
                    "854A20FB-2D44-457D-992F-EF13785D2B51", // Print Notify Service
                    "ECABAFBC-7F19-11D2-978E-0000F8757E2A", // MMC
                    "6D8FF8E1-730D-11D4-BF42-00B0D0118B56"
                };
                var found = clsids.Where(Collector.ClsidRegistered).ToList();
                foreach (var c in found) fd.Evidence.Add("CLSID registered: " + c);
                if (found.Count == 0) fd.Evidence.Add("No known vulnerable CLSIDs from the default list registered (tool -b brute-forces any CLSID with APPID)");
                bool dcom = Running(svcs, "RpcSs") && Running(svcs, "DcomLaunch");
                fd.Evidence.Add("DCOM infrastructure (RpcSs + DcomLaunch): " + (dcom ? "present" : "MISSING"));
                if (privP && !imp && !apt) fd.Evidence.Add("SeImpersonate/SeAssignPrimaryToken present but disabled - tool enables it itself");
                if (found.Count > 0 && dcom && privP)
                {
                    fd.Status = sys.BuildNumber < 17763 ? "VULNERABLE" : "LIKELY";
                    fd.Confidence = sys.BuildNumber < 17763 ? 8 : 7;
                    if (sys.BuildNumber >= 17763) fd.Evidence.Add("Build >= 1809: default Print Notify CLSID restricted by Feb-2022 CU - pick a working CLSID or test -b brute force");
                }
                else if (found.Count > 0) { fd.Status = "POSSIBLE"; fd.Confidence = 3; fd.Evidence.Add("Missing privileges or DCOM services"); }
                else { fd.Status = "POSSIBLE"; fd.Confidence = 2; fd.Evidence.Add("No default CLSIDs - brute-force mode (-b) may still find an APPID CLSID"); }
                f.Add(fd);
            }

            // ---------- 4. RottenPotatoNG (IStorage + DCOM, BITS CLSID) ----------
            if (sel("RottenPotato"))
            {
                var fd = new Finding { Name = "RottenPotatoNG", Mechanism = "IStorage coercion + DCOM activation (BITS CLSID): local COM server unmarshals our IStorage -> command in SYSTEM context", Tool = "ohpe/RottenPotatoNG", Mitigation = "Patch DCOM activation, restrict service rights", ExampleCommand = "MSFRottenPotato_x64.exe -c 4991D34B-80A1-4291-83B6-3328366B9097 -p cmd.exe" };
                bool bits = Running(svcs, "BITS");
                bool dcom = Running(svcs, "RpcSs") && Running(svcs, "DcomLaunch");
                bool clsid = Collector.ClsidRegistered("4991D34B-80A1-4291-83B6-3328366B9097");
                fd.Evidence.Add("BITS service: " + (bits ? "running" : "not running"));
                fd.Evidence.Add("BITS CLSID registered: " + clsid);
                fd.Evidence.Add("DCOM (RpcSs + DcomLaunch): " + (dcom ? "present" : "missing"));
                if (privP && !imp && !apt) fd.Evidence.Add("SeImpersonate/SeAssignPrimaryToken present but disabled - tool enables it itself");
                if (clsid && dcom && privP) { fd.Status = bits ? "VULNERABLE" : "POSSIBLE"; fd.Confidence = bits ? 9 : 4; if (!bits) fd.Evidence.Add("BITS stopped - start BITS or run SweetPotato -e DCOM with another CLSID"); }
                else if (clsid) { fd.Status = "NOT_VULNERABLE"; fd.Confidence = privP ? 4 : 5; fd.Evidence.Add(privP ? "DCOM services (RpcSs+DcomLaunch) not running" : "SeImpersonate/SeAssignPrimaryToken not in current token"); }
                else { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 2; fd.Evidence.Add("Core prerequisites not met (BITS CLSID / DCOM / privilege)"); }
                f.Add(fd);
            }

            // ---------- 5. RoguePotato (OXID redirect) ----------
            if (sel("RoguePotato"))
            {
                var fd = new Finding { Name = "RoguePotato", Mechanism = "Rogue OXID resolver: intercept DCOM OXID exchange on redirected port 135, unmarshal OLE32 object in SYSTEM", Tool = "decoderit/RoguePotato", Mitigation = "Restrict DCOM/ports, patch DCOM activation", ExampleCommand = "RoguePotato.exe -r <attacker_ip> -e cmd.exe -l 9999" };
                bool dcom = Running(svcs, "RpcSs") && Running(svcs, "DcomLaunch");
                bool clsid = Collector.ClsidRegistered("4991D34B-80A1-4291-83B6-3328366B9097")
                          || Collector.ClsidRegistered("6D8FF8E1-730D-11D4-BF42-00B0D0118B56");
                fd.Evidence.Add("DCOM (RpcSs + DcomLaunch): " + (dcom ? "present" : "missing"));
                fd.Evidence.Add("Suitable APPID CLSID: " + clsid + " (tool -c accepts any APPID CLSID; its service need not be running)");
                if (impP && !imp) fd.Evidence.Add("SeImpersonatePrivilege present but disabled - tool enables it itself");
                if (dcom && clsid && impP)
                {
                    fd.Status = "LIKELY"; fd.Confidence = 8;
                    fd.Evidence.Add("Local OXID resolver mode available in-process; remote mode needs socat/forwarder on 135");
                }
                else if (!impP) { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 5; fd.Evidence.Add("SeImpersonatePrivilege not in current token (tool requires it)"); }
                else { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 3; fd.Evidence.Add("DCOM services or APPID CLSID missing"); }
                f.Add(fd);
            }

            // ---------- 6. LocalPotato (CVE-2023-21746) ----------
            if (sel("LocalPotato"))
            {
                var fd = new Finding { Name = "LocalPotato (CVE-2023-21746)", Mechanism = "NTLM local reflection via Print Notify Service / LSA: force target service to auth us locally with our token", Tool = "decoder-it/LocalPotato", Mitigation = "KB5022282+ or disable NTLM (RestrictSendingNTLMTraffic=2)", ExampleCommand = "LocalPotato.exe -c 854A20FB-2D44-457D-992F-EF13785D2B51 -p cmd.exe" };
                bool patched = kb(new[] { "KB5022282", "KB5022834", "KB5023696", "KB5023697", "KB5023705", "KB5023706" });
                fd.Evidence.Add("Jan-2023 fix (KB5022282 or superseding CU): " + (patched ? "INSTALLED (patched)" : "not found"));
                bool spool = Running(svcs, "Spooler");
                bool winrm = Running(svcs, "WinRM");
                fd.Evidence.Add("Spooler (Print Notify target): " + (spool ? "running" : "not running"));
                fd.Evidence.Add("WinRM (alt target): " + (winrm ? "running" : "not running"));
                bool ntlmOk = pol.RestrictSendingNTLM != 2 && pol.DisableLocalAuthNTLM != 1;
                bool smb445 = Running(svcs, "LanmanServer");
                fd.Evidence.Add("NTLM sending " + (ntlmOk ? "allowed" : "BLOCKED (RestrictSendingNTLMTraffic=2 / DisableLocalAuth)"));
                fd.Evidence.Add("SMB 445 (LanmanServer): " + (smb445 ? "running (SMB reflection path)" : "not running (HTTP/WebDAV path only)"));
                // no privilege required - elevation comes from SYSTEM's NTLM being reflected
                if (ntlmOk && (spool || winrm) && patched)
                {
                    fd.Status = "NOT_VULNERABLE"; fd.Confidence = 6;
                    fd.Evidence.Add("HARD CUTOFF: Jan-2023 CU (KB5022282 or superseding) present - SMB reflection patched (fix released for supported builds >= 17763)");
                    fd.Evidence.Add("Note: HTTP/WebDAV variant reportedly persists on updated systems - manual check if needed");
                }
                else if (ntlmOk && (spool || winrm)) { fd.Status = "VULNERABLE"; fd.Confidence = 8; fd.Evidence.Add("SMB path unpatched (Jan-2023 CU absent)" + (sys.BuildNumber >= 17763 ? " - fix available for this build but not installed" : " - fixes were released for supported builds only (incl. Srv2016) - verify manually")); }
                else if (ntlmOk) { fd.Status = "POSSIBLE"; fd.Confidence = 4; fd.Evidence.Add("No target service (Spooler/WinRM) running"); }
                else { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 1; fd.Evidence.Add("Local NTLM blocked by policy"); }
                f.Add(fd);
            }

            // ---------- 7. SharpEfsPotato / EfsPotato (CVE-2021-36942 bypass via EfsRpcEncryptFileSrv) ----------
            if (sel("EfsPotato"))
            {
                var fd = new Finding { Name = "SharpEfsPotato / EfsPotato", Mechanism = "EFS RPC EfsRpcEncryptFileSrv trigger - documented bypass of the CVE-2021-36942 EfsRpcOpenFileRaw fix -> SYSTEM unmarshal", Tool = "bugch3ck/SharpEfsPotato, zcgonvh/EfsPotato", Mitigation = "2021-22 EFS CUs (CVE-2021-43217/43893, CVE-2021-36942, CVE-2022-30145) + Jan/Feb-2023 MS-EFSR window, or disable EFS", ExampleCommand = "SharpEfsPotato.exe -p cmd.exe -a \"/c whoami\"" };
                bool efs = Running(svcs, "Efs");
                bool dcLsass = sys.IsDC; // on DCs LSASS hosts EFSRPC (lsarpc pipe), Efs service usually stopped
                bool target = efs || dcLsass;
                bool iface = false;
                try
                {
                    using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Rpc\Interfaces\DF1941C5-FE89-4E79-BF10-463657ACF44D"))
                        iface = k != null;
                }
                catch { }
                bool patched = kb(new[] { "KB5022121", "KB5022122", "KB5022123", "KB5022124", "KB5022125", "KB5022126", "KB5022127", "KB5022128", "KB5022129", "KB5022130", "KB5022131", "KB5022132", "KB5022133", "KB5011039", "KB5011040", "KB5011047", "KB5011048", "KB5024048", "KB5024068", "KB5024074", "KB5024075", "KB5024076" });
                fd.Evidence.Add("Efs service: " + (efs ? "running (efsrpc pipe)" : dcLsass ? "not running - DC: LSASS hosts EFSRPC (zcgonvh EfsPotato can hit it via lsarpc pipe; SharpEfsPotato binds only the efsrpc endpoint)" : "not running and not a DC"));
                fd.Evidence.Add("EFSRPC interface DF1941C5 registered: " + iface);
                fd.Evidence.Add("MS-EFSR fix window CUs (Jan/Feb-2023 Patch Tuesday family + superseding): " + (patched ? "present (patched)" : "not found"));
                if (privP && !imp && !apt) fd.Evidence.Add("SeImpersonate/SeAssignPrimaryToken present but disabled - tool enables it itself");
                if (privP && target && iface && !patched)
                {
                    fd.Status = efs ? "VULNERABLE" : "LIKELY"; fd.Confidence = efs ? 8 : 7;
                    if (sys.BuildNumber >= 19044) fd.Evidence.Add("Build >= 19044: 2021-22 EFS fixes shipped out of box, but the tool targets the EfsRpcEncryptFileSrv bypass - applicability on this build unverified");
                    if (sys.BuildNumber < 14393) fd.Evidence.Add("Build < 14393 (Win10 1507/1511, out of support): 2021-22 EFS fixes were backported but no later CUs apply - vector stays open");
                }
                else if (privP && target && iface && patched)
                {
                    fd.Status = "NOT_VULNERABLE"; fd.Confidence = 6;
                    fd.Evidence.Add("CUTOFF: Jan/Feb-2023 MS-EFSR fix-window CUs present (KB502212x / KB5011039-48 family + superseding) - EfsRpcOpenFileRaw path patched; the tool claims the EfsRpcEncryptFileSrv bypass - verify with a PoC before ruling out");
                }
                else if (target && iface) { fd.Status = "POSSIBLE"; fd.Confidence = 3; fd.Evidence.Add("SeImpersonate/SeAssignPrimaryToken not in current token"); }
                else { fd.Status = "NOT_VULNERABLE"; fd.Confidence = efs || iface || dcLsass ? 2 : 1; }
                f.Add(fd);
            }

            // ---------- 8. SweetPotato (multi-mode) ----------
            if (sel("SweetPotato"))
            {
                var fd = new Finding { Name = "SweetPotato", Mechanism = "Swiss-army potato: DCOM (BITS CLSID) | WinRM | EfsRpc | PrintSpoofer modes", Tool = "_EthicalChaos_/SweetPotato", Mitigation = "Same as respective modes", ExampleCommand = "SweetPotato.exe -e EfsRpc" };
                var modes = new List<string>();
                if (Collector.ClsidRegistered("4991D34B-80A1-4291-83B6-3328366B9097") && Running(svcs, "BITS") && Running(svcs, "RpcSs") && Running(svcs, "DcomLaunch")) modes.Add("DCOM (BITS)");
                if (Running(svcs, "WinRM") || Collector.PortListening(5985)) modes.Add("WinRM");
                if (Running(svcs, "Efs")) modes.Add("EfsRpc");
                if (Running(svcs, "Spooler")) modes.Add("PrintSpoofer");
                foreach (var m in modes) fd.Evidence.Add("Mode available: " + m);
                if (privP && !imp && !apt) fd.Evidence.Add("SeImpersonate/SeAssignPrimaryToken present but disabled - tool enables it itself");
                if (privP && modes.Count > 0) { fd.Status = modes.Count >= 2 ? "VULNERABLE" : "LIKELY"; fd.Confidence = modes.Count >= 2 ? 8 : 6; }
                else if (modes.Count > 0) { fd.Status = "POSSIBLE"; fd.Confidence = 3; fd.Evidence.Add("SeImpersonate/SeAssignPrimaryToken not in current token"); }
                else { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 1; fd.Evidence.Add("No working mode (no DCOM-BITS/WinRM/EFS/Spooler)"); }
                f.Add(fd);
            }

            // ---------- 9. BadPotato (Spooler + LSA) ----------
            if (sel("BadPotato"))
            {
                var fd = new Finding { Name = "BadPotato", Mechanism = "Spooler MS-RPWN: force spooler (SYSTEM) to connect to our pipe -> OpenThreadToken + DuplicateTokenEx its token -> CreateProcessWithTokenW", Tool = "BeichenDream/BadPotato", Mitigation = "Patch spooler, run spooler as limited account", ExampleCommand = "BadPotato.exe -p cmd.exe" };
                bool spool = Running(svcs, "Spooler");
                fd.Evidence.Add("Spooler: " + (spool ? "running" : "not running"));
                if (impP && !imp) fd.Evidence.Add("SeImpersonatePrivilege present but disabled - tool does NOT AdjustTokenPrivileges (needs it enabled)");
                if (aptP && !apt) fd.Evidence.Add("SeAssignPrimaryTokenPrivilege present but disabled - tool does NOT AdjustTokenPrivileges (needs it enabled)");
                if (spool && imp && apt) { fd.Status = "VULNERABLE"; fd.Confidence = 8; fd.Evidence.Add("OpenThreadToken(Impersonation) needs SeImpersonate enabled; CreateProcessWithTokenW needs SeAssignPrimaryToken enabled - both in token"); }
                else if (spool && impP && aptP) { fd.Status = "POSSIBLE"; fd.Confidence = 4; fd.Evidence.Add("Privileges present but not enabled and the tool never enables them - run from a context holding them enabled (e.g. elevated shell)"); }
                else if (spool) { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 3; fd.Evidence.Add("SeImpersonate/SeAssignPrimaryToken not in current token"); }
                else { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 1; }
                f.Add(fd);
            }

            // ---------- 10. DCOMPotato PrinterNotify ----------
            if (sel("DCOMPotato-PrinterNotify"))
            {
                var fd = new Finding { Name = "DCOMPotato (PrinterNotify)", Mechanism = "MS-RPWN NotifyPrinterDriverChange via Print Notify CLSID {854A20FB...}: SYSTEM spooler calls our IStorage", Tool = "h3xvortex/DCOMPotato", Mitigation = "Patch MS-RPWN, disable spooler", ExampleCommand = "PrinterNotifyPotato.exe -c cmd.exe" };
                bool spool = Running(svcs, "Spooler");
                bool clsid = Collector.ClsidRegistered("854A20FB-2D44-457D-992F-EF13785D2B51");
                fd.Evidence.Add("Spooler: " + (spool ? "running" : "not running"));
                fd.Evidence.Add("Print Notify CLSID {854A20FB}: " + (clsid ? "registered" : "not registered"));
                if (impP && !imp) fd.Evidence.Add("SeImpersonatePrivilege present but disabled - tool enables it itself");
                if (spool && clsid && impP) { fd.Status = "VULNERABLE"; fd.Confidence = 9; }
                else if (spool && clsid && apt && !impP) { fd.Status = "POSSIBLE"; fd.Confidence = 4; fd.Evidence.Add("Only SeAssignPrimaryToken held - this tool hard-requires SeImpersonate; try DCOMPotato McpManagement / JuicyPotatoNG"); }
                else if (spool && clsid) { fd.Status = "POSSIBLE"; fd.Confidence = 4; fd.Evidence.Add("SeImpersonatePrivilege not in current token"); }
                else if (spool || clsid) { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 2; }
                else { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 1; }
                f.Add(fd);
            }

            // ---------- 11. DCOMPotato McpManagement ----------
            if (sel("DCOMPotato-McpManagement"))
            {
                var fd = new Finding { Name = "DCOMPotato (McpManagement)", Mechanism = "McpManagementService CLSID {A9819296...} DCOM activation -> OLE unmarshal in SYSTEM", Tool = "h3xvortex/DCOMPotato", Mitigation = "Remove McpManagementService / patch", ExampleCommand = "McpManagementPotato.exe -c cmd.exe" };
                bool svcRunning = Running(svcs, "McpManagementService");
                bool svcInstalled = svcs.All.Any(x => x.Name == "McpManagementService");
                bool clsid = Collector.ClsidRegistered("A9819296-E5B3-4E67-8226-5E72CE9E1FB7");
                fd.Evidence.Add("McpManagementService: " + (svcRunning ? "running (Server 2016+)" : svcInstalled ? "installed but STOPPED - start it for DCOM activation" : "not installed"));
                fd.Evidence.Add("CLSID {A9819296}: " + (clsid ? "registered" : "not registered"));
                if (impP && !imp) fd.Evidence.Add("SeImpersonatePrivilege present but disabled - tool enables it itself");
                if (svcRunning && clsid && impP) { fd.Status = "VULNERABLE"; fd.Confidence = 8; }
                else if (svcInstalled && !svcRunning && clsid && impP) { fd.Status = "POSSIBLE"; fd.Confidence = 3; }
                else if ((svcRunning || svcInstalled) && impP) { fd.Status = "POSSIBLE"; fd.Confidence = 3; }
                else { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 1; fd.Evidence.Add("Component or privilege not present"); }
                f.Add(fd);
            }

            // ---------- 12. CoercedPotato ----------
            if (sel("CoercedPotato"))
            {
                var fd = new Finding { Name = "CoercedPotato", Mechanism = "Coerce SYSTEM to RPC to our listener: MS-EFSR (efsrpc/lsarpc) or MS-RPWN (spoolss) - bundled source", Tool = "ohpe/CoercedPotato", Mitigation = "Jan/Feb-2023 Patch Tuesday (MS-EFSR fix window), restrict spooler/NTLM", ExampleCommand = "CoercedPotato.exe -c \"cmd /c whoami\" -i ms-efsr" };
                bool efs = Running(svcs, "Efs");
                bool dcLsass = sys.IsDC;
                bool efsMode = efs || dcLsass; // on DCs LSASS hosts EFSRPC
                bool spool = Running(svcs, "Spooler");
                bool efsPatched = kb(new[] { "KB5022121", "KB5022122", "KB5022123", "KB5022124", "KB5022125", "KB5022126", "KB5022127", "KB5022128", "KB5022129", "KB5022130", "KB5022131", "KB5022132", "KB5022133", "KB5011039", "KB5011040", "KB5011047", "KB5011048", "KB5024048", "KB5024068", "KB5024074", "KB5024075", "KB5024076" });
                fd.Evidence.Add("Efs service: " + (efs ? "running (EFSRPC coercion)" : dcLsass ? "not running - DC: LSASS hosts EFSRPC" : "not running"));
                fd.Evidence.Add("Spooler: " + (spool ? "running (MS-RPWN coercion)" : "not running"));
                fd.Evidence.Add("EFS patches (Jan/Feb-2023 MS-EFSR fix window + superseding): " + (efsPatched ? "present - EFSRPC path patched" : "not found - EFSRPC path open"));
                // bundled source has no AdjustTokenPrivileges - the privilege must be ENABLED (imp/apt)
                if (privE && (spool || (efsMode && !efsPatched))) { fd.Status = "LIKELY"; fd.Confidence = 7; }
                else if (privE && spool) { fd.Status = "LIKELY"; fd.Confidence = 5; fd.Evidence.Add("MS-RPWN only (EFS path patched)"); }
                else if (privE && efsMode) { fd.Status = "POSSIBLE"; fd.Confidence = 2; fd.Evidence.Add("EfsRpcOpenFileRaw patched; source marks only EfsRpcFileKeyInfo/Ex not-working - other ms-efsr coercing functions may still work, verify"); }
                else if (privE) { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 2; fd.Evidence.Add("No coercion target (Efs/LSA-DC/Spooler) available"); }
                else if (efsMode || spool) { fd.Status = "POSSIBLE"; fd.Confidence = 3; fd.Evidence.Add("Privilege not enabled in this token - works when run from a service holding it enabled"); }
                else { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 1; }
                f.Add(fd);
            }

            // ---------- 13. SigmaPotato ----------
            if (sel("SigmaPotato"))
            {
                var fd = new Finding { Name = "SigmaPotato", Mechanism = "DCOM activation via ORCB hook + OLE32 unmarshal, Win8/Server2012 .. Win11/Server2022 (no CLSID required)", Tool = "GuitreSigma/SigmaPotato (fork r3d-0r30n)", Mitigation = "Restrict DCOM, 2024 CUs", ExampleCommand = "SigmaPotato.exe -prog cmd.exe" };
                bool dcom = Running(svcs, "RpcSs") && Running(svcs, "DcomLaunch");
                bool clsid = Collector.ClsidRegistered("4991D34B-80A1-4291-83B6-3328366B9097");
                fd.Evidence.Add("Build " + sys.BuildNumber + " (validated range 9200..26100, Win11 24H2 claimed affected)");
                fd.Evidence.Add("DCOM (RpcSs + DcomLaunch): " + (dcom ? "present" : "missing"));
                fd.Evidence.Add("BITS CLSID registered: " + clsid + " (informational - not a prerequisite)");
                if (privP && !imp && !apt) fd.Evidence.Add("SeImpersonate/SeAssignPrimaryToken present but disabled - tool enables it itself");
                if (sys.BuildNumber >= 26100)
                {
                    fd.Status = "NOT_VULNERABLE"; fd.Confidence = 6;
                    fd.Evidence.Add("CUTOFF: build " + sys.BuildNumber + " >= 26100 (Win11 24H2) - same 2024 DCOM/OXID fix family as GodPotato shipped out of box; author claims persistence on 24H2, verify manually");
                }
                else if (sys.BuildNumber >= 9200 && dcom && privP)
                {
                    if (sys.BuildNumber >= 22631) { fd.Status = "LIKELY"; fd.Confidence = 7; fd.Evidence.Add("Build 22631..26099 (Win11 23H2) - 2024 DCOM CUs may have fixed it (same as GodPotato) - verify hotfix list"); }
                    else { fd.Status = "VULNERABLE"; fd.Confidence = 8; fd.Evidence.Add("Build 9200..22630 - known affected range; Apr/May-2024 DCOM CU backport may apply - verify hotfix list"); }
                }
                else if (sys.BuildNumber < 9200) { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 1; fd.Evidence.Add("Build < 9200 (pre-Win8)"); }
                else if (!dcom) { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 1; fd.Evidence.Add("DCOM services not running"); }
                else { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 5; fd.Evidence.Add("SeImpersonate/SeAssignPrimaryToken not in current token"); }
                f.Add(fd);
            }

            // ---------- 14. HotPotato (legacy, build <= 14393) ----------
            if (sel("HotPotato"))
            {
                var fd = new Finding { Name = "HotPotato", Mechanism = "Srv2008..Win10 1607 CRL/WPAD CIFS: SYSTEM validates CRL over WPAD -> our SMB relay -> SYSTEM shell (no privilege needed)", Tool = "seantonnin/HotPotato", Mitigation = "Upgrade Windows (build > 14393)", ExampleCommand = "Potato.exe -u <user> -p <pass> -d <dc>" };
                bool okBuild = sys.BuildNumber >= 6002 && sys.BuildNumber <= 14393;
                fd.Evidence.Add("Build " + sys.BuildNumber + " in 6002..14393 range (Srv2008 .. Win10 1607): " + okBuild);
                if (okBuild)
                {
                    fd.Status = "LIKELY"; fd.Confidence = 5;
                    fd.Evidence.Add("Needs WPAD (no DNS entry or -disable_exhaust false) + UDP 137 NBNS + per-OS trigger (Defender WU / Windows Update / cert-trust-list update); can wait up to 24h");
                }
                else if (sys.BuildNumber > 14393) { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 1; fd.Evidence.Add("HARD CUTOFF: build " + sys.BuildNumber + " > 14393 - patched from this build (OS replaced the CRL/WPAD auto-update path)"); }
                else { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 1; fd.Evidence.Add("Build " + sys.BuildNumber + " < 6002 (XP/2003 era) - outside documented range"); }
                f.Add(fd);
            }

            // ---------- 15. RemotePotato0 ----------
            if (sel("RemotePotato0"))
            {
                var fd = new Finding { Name = "RemotePotato0", Mechanism = "Cross-session: privileged user logged on in session 2 + rogue OXID resolver bridges sessions (no privilege needed in our token)", Tool = "david-rogier/RemotePotato0", Mitigation = "Session isolation, DCOM patches", ExampleCommand = "RemotePotato0.exe -e cmd.exe -l 9999" };
                bool dcom = Running(svcs, "RpcSs") && Running(svcs, "DcomLaunch");
                bool clsid = Collector.ClsidRegistered("5167B42F-C111-47A1-ACC4-8EABE61B0B54")
                           || Collector.ClsidRegistered("BA441419-0B3F-4FB6-A903-D16CC14CCA44");
                fd.Evidence.Add("Domain member: " + sys.IsDomainMember);
                fd.Evidence.Add("DCOM (RpcSs + DcomLaunch): " + (dcom ? "present" : "missing"));
                fd.Evidence.Add("Suitable CLSID registered: " + clsid);
                if (sys.BuildNumber > 17134) fd.Evidence.Add("Build > 17134: local OXID resolver unavailable - remote resolver + socat :135 redirector required");
                if (sys.BuildNumber >= 26100) fd.Evidence.Add("Build >= 26100 (24H2): 2024 DCOM CUs shipped out of box (same fix family as GodPotato); not documented for this tool - verify manually");
                if (dcom && clsid)
                {
                    fd.Status = sys.BuildNumber >= 26100 ? "POSSIBLE" : "LIKELY";
                    fd.Confidence = sys.BuildNumber >= 26100 ? 4 : 6;
                    fd.Evidence.Add("Needs a privileged user (e.g. DA) logged on in a second session + NTLM relay infra - manual");
                }
                else if (dcom) { fd.Status = "POSSIBLE"; fd.Confidence = 3; fd.Evidence.Add("Known CLSIDs not registered - -c accepts per-OS CLSID list"); }
                else { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 1; fd.Evidence.Add("DCOM services not running"); }
                f.Add(fd);
            }

            // ---------- 16. RogueWinRM ----------
            if (sel("RogueWinRM"))
            {
                var fd = new Finding { Name = "RogueWinRM", Mechanism = "Hijack port 5985 (WinRM HTTP): respond to WinRM clients with crafted certificate -> cert-based privesc path", Tool = "antonioCoco/RogueWinRM", Mitigation = "WinRM over HTTPS", ExampleCommand = "roguewinrm.exe --cert mycert.pem --key mykey.pem" };
                bool inUse = Collector.PortListening(5985);
                bool svc = svcs.All.Any(x => x.Name == "WinRM");
                bool bind = !inUse && Collector.CanBindPort(5985);
                fd.Evidence.Add("Port 5985: " + (inUse ? "IN USE" : "free"));
                fd.Evidence.Add("WinRM service: " + (svc ? (Running(svcs, "WinRM") ? "running (5985 held - stop it first, then take over the port)" : "installed, stopped - working state: bind 5985, WinRM clients dial you") : "not installed"));
                if (bind) fd.Evidence.Add("Can bind to 5985");
                if (!inUse && svc && bind) { fd.Status = "POSSIBLE"; fd.Confidence = 5; fd.Evidence.Add("WinRM installed + port free - stop WinRM, bind 5985, clients relay NTLM to your cert"); }
                else if (!inUse && bind) { fd.Status = "POSSIBLE"; fd.Confidence = 3; }
                else { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 1; }
                f.Add(fd);
            }

            // ---------- 17. Rasman (CVE-2020-13374) ----------
            if (sel("Rasman"))
            {
                var fd = new Finding { Name = "Rasman (CVE-2020-13374)", Mechanism = "RemoteAccess per-session named pipe write access from non-elevated user -> SYSTEM", Tool = "manual / rasapi32 (harmj0y checks)", Mitigation = "MSRC guidance / restrict pipe DACL", ExampleCommand = "check: \\\\.\\pipe\\rasman ACL + interactive session" };
                ServiceInfo ra = null;
                foreach (var s in svcs.All) if (s.Name == "RemoteAccess") ra = s;
                bool present = ra != null;
                bool raRunning = present && ra.State == "Running";
                fd.Evidence.Add("RemoteAccess service: " + (present ? ra.State + " (as " + ra.Account + ")" : "not found"));
                if (present) fd.Evidence.Add("CVE-2020-13374 chiefly affects Win10 1803/1809 / Server 2019 (builds 16299..19045) - no full product fix (won't fix, DACL guidance)");
                if (raRunning)
                {
                    bool pipe = false;
                    try { pipe = Collector.NamedPipeWritable("rasman"); } catch { }
                    if (pipe) { fd.Status = "LIKELY"; fd.Confidence = 7; fd.Evidence.Add("RW access to \\\\.\\pipe\\rasman confirmed"); }
                    else { fd.Status = "POSSIBLE"; fd.Confidence = 5; fd.Evidence.Add("Verify pipe \\\\.\\pipe\\rasman ACL + interactive session (rasapi32/RasDial)"); }
                }
                else if (present) { fd.Status = "POSSIBLE"; fd.Confidence = 2; fd.Evidence.Add("Service installed but stopped - per-session pipes absent until it runs"); }
                else { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 1; }
                f.Add(fd);
            }

            // ---------- 18. CertPotato (AD CS) ----------
            if (sel("CertPotato"))
            {
                var fd = new Finding { Name = "CertPotato", Mechanism = "AD CS ESC1 (CA account holds SeImpersonate) / ESC8 (CA account is WriteDA) + PKINIT -> request cert -> PKINIT to DC", Tool = "mkjacob/AD-Certs", Mitigation = "Fix CA trust / restrict templates", ExampleCommand = "Find-DomainCertifyTemplate -CanRequest -PredefinedTemplate 'Workstation Authentication'" };
                fd.Evidence.Add("Domain member: " + sys.IsDomainMember + (sys.IsDC ? " (this IS the DC)" : ""));
                if (sys.IsDomainMember) { fd.Status = "INFO"; fd.Confidence = 3; fd.Evidence.Add("Needs AD CS on domain + PKINIT on DC - verify remotely"); }
                else { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 1; fd.Evidence.Add("Not a domain member"); }
                f.Add(fd);
            }

            // ---------- 19. GenericPotato (custom CLSID harness) ----------
            if (sel("GenericPotato"))
            {
                var fd = new Finding { Name = "GenericPotato", Mechanism = "Generic potato harness: named-pipe/HTTP listener + any NTLM-authenticating trigger you supply (PetitPotam/EfsRpc/PrintSpoofer/DCOM/relay)", Tool = "ohpe/GenericPotato", Mitigation = "-", ExampleCommand = "GenericPotato.exe -p cmd.exe" };
                int clsidCount = 0;
                foreach (var c in new[] { "4991D34B-80A1-4291-83B6-3328366B9097", "854A20FB-2D44-457D-992F-EF13785D2B51", "ECABAFBC-7F19-11D2-978E-0000F8757E2A", "A9819296-E5B3-4E67-8226-5E72CE9E1FB7" })
                    if (Collector.ClsidRegistered(c)) clsidCount++;
                var triggers = new List<string>();
                if (Running(svcs, "Efs")) triggers.Add("EfsRpc (Efs running)");
                if (Running(svcs, "Spooler")) triggers.Add("PrintSpoofer (Spooler running)");
                if (Running(svcs, "WinRM")) triggers.Add("WinRM (running)");
                if (Running(svcs, "RpcSs") && Running(svcs, "DcomLaunch") && clsidCount > 0) triggers.Add("DCOM CLSIDs x" + clsidCount);
                if (sys.IsDomainMember) triggers.Add("relay to DC");
                fd.Evidence.Add("Available triggers on this host: " + (triggers.Count > 0 ? string.Join("; ", triggers) : "none found"));
                if (privP && !imp && !apt) fd.Evidence.Add("SeImpersonate/SeAssignPrimaryToken present but disabled - tool enables it itself");
                if (privP) { fd.Status = "POSSIBLE"; fd.Confidence = 6; fd.Evidence.Add("Harness - run with any available NTLM-auth target above"); }
                else { fd.Status = "NOT_VULNERABLE"; fd.Confidence = 3; fd.Evidence.Add("SeImpersonate/SeAssignPrimaryToken not in current token"); }
                f.Add(fd);
            }

            // short "key requirement" column for the MATRIX
            string R(string key) { return key; }
            foreach (var fd in f)
            {
                if (fd.Name.StartsWith("PrintSpoofer")) fd.Requirement = R("Spooler + Imp present");
                else if (fd.Name.StartsWith("GodPotato")) fd.Requirement = R("build 9200..26099 + Imp present + DCOM");
                else if (fd.Name.StartsWith("JuicyPotato")) fd.Requirement = R("CLSID(+APPID) + DCOM + Imp/Apt present");
                else if (fd.Name.StartsWith("RottenPotato")) fd.Requirement = R("BITS CLSID + DCOM + Imp/Apt present");
                else if (fd.Name.StartsWith("RoguePotato")) fd.Requirement = R("DCOM + APPID CLSID + Imp present");
                else if (fd.Name.StartsWith("LocalPotato")) fd.Requirement = R("NTLM + target; SMB patched from 17763+KB");
                else if (fd.Name.StartsWith("SharpEfsPotato")) fd.Requirement = R("EFS/EFSRPC + Imp/Apt present; MS-EFSR CUs");
                else if (fd.Name.StartsWith("SweetPotato")) fd.Requirement = R("any mode: DCOM-BITS/WinRM/EFS/Spooler + Imp/Apt");
                else if (fd.Name.StartsWith("BadPotato")) fd.Requirement = R("Spooler + Imp+Apt ENABLED");
                else if (fd.Name.StartsWith("DCOMPotato")) fd.Requirement = R("CLSID + service running + Imp present");
                else if (fd.Name.StartsWith("CoercedPotato")) fd.Requirement = R("EFSR/RPWN target + Imp/Apt ENABLED");
                else if (fd.Name.StartsWith("SigmaPotato")) fd.Requirement = R("build 9200..26099 + DCOM + Imp/Apt present");
                else if (fd.Name.StartsWith("HotPotato")) fd.Requirement = R("build 7600..14393 + WPAD/NBNS (no priv)");
                else if (fd.Name.StartsWith("RemotePotato0")) fd.Requirement = R("DCOM + CLSID + privileged 2nd session");
                else if (fd.Name.StartsWith("RogueWinRM")) fd.Requirement = R("free port 5985 + WinRM");
                else if (fd.Name.StartsWith("Rasman")) fd.Requirement = R("RemoteAccess running + pipe ACL");
                else if (fd.Name.StartsWith("CertPotato")) fd.Requirement = R("AD CS ESC1/ESC8 + PKINIT (domain)");
                else if (fd.Name.StartsWith("GenericPotato")) fd.Requirement = R("Imp/Apt present + any NTLM trigger");
            }
            return f;
        }
    }

    // ============================ REPORT ===================================
    internal static class Report
    {
        static string C(bool color, string code, string s) => color ? "\x1b[" + code + "m" + s + "\x1b[0m" : s;

        // display form only (JSON/exit-code logic keeps the canonical NOT_VULNERABLE)
        static string Disp(string st) => st == "NOT_VULNERABLE" ? "NOT VULNERABLE" : st;

        static string StatusColor(string st)
        {
            switch (st)
            {
                case "VULNERABLE": return "1;31"; // red
                case "LIKELY": return "1;33";     // yellow
                case "POSSIBLE": return "1;36";   // cyan
                case "INFO": return "1;34";       // blue
                default: return "1;32";           // green
            }
        }

        public static string BuildText(SystemInfo sys, TokenInfo tok, Policies pol, ServiceScan svcs, List<string> hotfixes, List<Finding> findings, List<AccountRow> accounts, bool showDetails, bool showMatrix, bool color)
        {
            var b = new StringBuilder();
            void L(string s = "") { b.AppendLine(s); }
            void H(string s) { b.AppendLine(s); }
            bool hasRequired = tok.SeImpersonatePresent || tok.SeAssignPrimaryTokenPresent;
            string Trunc(string s, int n)
            {
                if (string.IsNullOrEmpty(s)) return new string(' ', n);
                if (s.Length <= n) return s.PadRight(n);
                return s.Substring(0, n - 1) + "~";
            }
            void KV(string label, string value)
            {
                int w = 24;
                string pad = label.Length >= w - 1 ? " " : new string('.', w - 1 - label.Length);
                L("    " + label + pad + " " + value);
            }

            H("================================================================");

            // [1] SYSTEM
            L(C(color, "1;36", "[1] SYSTEM"));
            KV("OS", Col2(color, sys.Edition));
            KV("Build", Col2(color, sys.Build) + "  (v" + sys.Version + ")");
            KV("Arch", sys.Arch);
            KV("Installed", sys.InstallDate ?? "?");
            KV("Domain", sys.Domain + (sys.IsDomainMember ? "  (domain member)" : "") + (sys.IsDC ? "  - DOMAIN CONTROLLER" : ""));
            KV("AV/EDR", pol.AvEdr.Count == 0 ? "none detected" : string.Join(", ", pol.AvEdr));
            KV("AMSI", pol.AmsiPresent ? "present" : "absent");
            KV("Hotfixes", hotfixes.Count + " installed");
            L("----------------------------------------------------------------");

            // [2] POLICIES (skipped in vectors mode - replaced by [4] users)
            if (!showDetails)
            {
                L(C(color, "1;36", "[2] SECURITY POLICIES"));
                KV("UAC", pol.UACEnabled ? "Enabled" : "Disabled");
                KV("LSA PPL", pol.LsaPPL || pol.LsaCfgProtected ? "Enabled" : "Disabled");
                KV("Credential Guard", pol.CredentialGuard ? "Enabled" : "Disabled");
                KV("AppLocker", pol.AppLocker ? "Enabled" : "Disabled");
                KV("Device Guard", pol.DeviceGuard ? "Enabled" : "Disabled");
                KV("NTLM sending", pol.RestrictSendingNTLM == 2 ? "BLOCKED" : "allowed");
                KV("PS ExecutionPolicy", pol.Pspolicy);
                L("----------------------------------------------------------------");
            }

            if (!showDetails)
            {
            // [3] CURRENT CONTEXT
            L(C(color, "1;36", "[3] CURRENT CONTEXT"));
            KV("User", Col2(color, tok.User));
            KV("Integrity", tok.IntegrityName);
            KV("Elevated", (tok.IsElevatedFull ? "yes" : "no") + "    AppContainer: " + (tok.IsAppContainer ? "yes" : "no"));
            if (tok.ServiceAccountKind != "") KV("Type", "service account (" + tok.ServiceAccountKind + ")");
            if (tok.Groups.Contains("S-1-5-32-544")) KV("Local admin", "yes (S-1-5-32-544)");
            var enabled = tok.Privileges.Where(p => p.Enabled && !p.Removed).Select(p => p.Name).ToList();
            if (enabled.Count == 0)
                KV("Enabled privileges", "(none)");
            else
            {
                L("    Enabled privileges");
                foreach (var p in enabled)
                {
                    string tag = "";
                    if (p == "SeImpersonatePrivilege") tag = "   <== KEY";
                    if (p == "SeAssignPrimaryTokenPrivilege") tag = "   <== KEY";
                    if (p == "SeDebugPrivilege") tag = "   <== token stealing";
                    if (p == "SeCreateTokenPrivilege" || p == "SeTcbPrivilege") tag = "   <== full token creation";
                    L("      " + C(color, "1;32", p) + tag);
                }
            }
            var heldDisabled = tok.Privileges
                .Where(p => !p.Enabled && !p.Removed && (p.Name == "SeImpersonatePrivilege" || p.Name == "SeAssignPrimaryTokenPrivilege"))
                .Select(p => p.Name).ToList();
            foreach (var p in heldDisabled)
                L("      " + C(color, "1;33", p) + "   <== KEY (present, disabled - tool enables it via AdjustTokenPrivileges)");

            if (hasRequired)
            {
                if (tok.SeImpersonate || tok.SeAssignPrimaryToken)
                    L("    >> [+] CONTEXT HAS SeImpersonate/SeAssignPrimaryToken - " + C(color, "1;32", "potatoes can run directly from here"));
                else
                    L("    >> [+] CONTEXT HOLDS SeImpersonate/SeAssignPrimaryToken (disabled) - " + C(color, "1;32", "potatoes can run directly from here (tool enables the privilege)"));
            }
            L("----------------------------------------------------------------");

            }

            // [4] logged-in users that can potato into SYSTEM
            // (always shown in vectors mode; otherwise only if current context lacks the privileges)
            if (showDetails || !hasRequired)
            {
                L(C(color, "1;36", "[4] LOGGED-IN USERS THAT CAN POTATO INTO SYSTEM"));
                var shown = (accounts ?? new List<AccountRow>())
                             .Where(r => !r.Name.StartsWith("NT AUTHORITY\\", StringComparison.OrdinalIgnoreCase))
                             .Where(r => !r.Name.StartsWith("IIS APPPOOL\\", StringComparison.OrdinalIgnoreCase))
                             .Where(r => !r.Contexts.All(c => c.StartsWith("service:", StringComparison.OrdinalIgnoreCase)))
                             .Take(20).ToList();
                if (shown.Count == 0)
                    L("    (none found)");
                else
                    foreach (var r in shown)
                    {
                        string src = r.Verified ? "live token verified" : "default policy";
                        L("    " + C(color, "1;31", Trunc(r.Name, 34)) + "  (" + src + ")");
                    }
                L("----------------------------------------------------------------");
            }

            if (!showDetails)
            {
            L(C(color, "1;36", "[5] SERVICES"));
            var running = svcs.All.Where(s => s.State == "Running").ToList();
            L("    Total: " + svcs.All.Count + "  (running: " + running.Count + ")");
            L("    Key potato-relevant services:");
            string[] keys = { "Spooler", "Efs", "RpcSs", "DcomLaunch", "WinRM", "BITS", "McpManagementService", "UmRdpService", "RemoteAccess" };
            foreach (var k in keys)
            {
                ServiceInfo si;
                if (svcs.Key.TryGetValue(k, out si))
                    L("      [" + (si.State == "Running" ? C(color, "1;32", "RUNNING") : si.State.PadLeft(7)) + "] " + k.PadRight(20) + " as " + si.Account + "  | " + si.ImagePath);
                else
                    L("      [" + C(color, "1;31", "  absent") + "] " + k);
            }
            L("----------------------------------------------------------------");
            }

            int matrixSec = 6;
            if (showDetails)
            {
                L(C(color, "1;36", "[6] VECTOR ASSESSMENT (evidence-based details)"));
                foreach (var fd in findings)
                {
                    L("[" + C(color, StatusColor(fd.Status), Disp(fd.Status).PadRight(14)) + "] " + C(color, "1;33", fd.Name) + "   (confidence " + fd.Confidence + "/10)");
                    L("        Mechanism:   " + fd.Mechanism);
                    foreach (var e in fd.Evidence) L("        * " + e);
                    L("        Tool:        " + fd.Tool);
                    L("        Mitigation:  " + fd.Mitigation);
                    L();
                }
                L("----------------------------------------------------------------");
                matrixSec = 7;
            }

            // MATRIX: what fits / what doesn't (only with --verbose)
            if (showMatrix)
            {
                L(C(color, "1;36", "[" + matrixSec + "] MATRIX: vector fitness for THIS context"));
                L("    [VECTOR                            ] STATUS           CONF   KEY REQUIREMENT");
                L("    ----------------------------------   ---------------  ----   ----------------------------------------");
                foreach (var fd in findings)
                {
                    bool fit = fd.Status == "VULNERABLE" || fd.Status == "LIKELY" || fd.Status == "POSSIBLE";
                    string mark = fit ? C(color, "1;31", "[VULNERABILITY]") : "[-  -]";
                    L("    [" + Trunc(fd.Name, 30) + "] " +
                      C(color, StatusColor(fd.Status), Disp(fd.Status).PadRight(15)) + " " +
                      (fd.Confidence + "/10") + "   " +
                      Trunc(fd.Requirement, 40) + "  " + mark);
                }
                L("    ----------------------------------   ---------------  ----   ----------------------------------------");
                L();
            }

            // VULNERABILITY shortlist - always shown, most severe first
            var exploits = findings
                .Where(f => f.Status == "VULNERABLE" || f.Status == "LIKELY" || f.Status == "POSSIBLE")
                .OrderBy(f => f.Status == "VULNERABLE" ? 0 : f.Status == "LIKELY" ? 1 : 2)
                .ThenByDescending(f => f.Confidence)
                .ToList();
            if (exploits.Count > 0)
            {
                L(C(color, "1;33", ">> [+] VULNERABILITY (" + exploits.Count + " exploitable vector(s) for THIS context):"));
                foreach (var fd in exploits)
                    L(C(color, "1;33", "   VULNERABILITY  " + fd.Name.PadRight(32) + " " + fd.Status.PadRight(13) + fd.Confidence + "/10"));
            }
            return b.ToString();
        }

        static string Col2(bool color, string s) => color ? "\x1b[1;34m" + s + "\x1b[0m" : s;

        static string S(string v) => "\"" + (v ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "") + "\"";

        public static string BuildJson(SystemInfo sys, TokenInfo tok, Policies pol, ServiceScan svcs, List<string> hotfixes, List<Finding> findings, List<AccountRow> accounts)
        {
            var b = new StringBuilder();
            b.Append("{");
            b.Append("\"generated\":" + S(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")) + ",");
            b.Append("\"system\":{");
            b.Append("\"os\":" + S(sys.Edition) + ",\"build\":" + sys.BuildNumber + ",\"buildName\":" + S(sys.Build) + ",\"arch\":" + S(sys.Arch) + ",");
            b.Append("\"user\":" + S(sys.CurrentUser) + ",\"domain\":" + S(sys.Domain) + ",\"domainMember\":" + (sys.IsDomainMember ? "true" : "false") + ",\"dc\":" + (sys.IsDC ? "true" : "false") + ",");
            b.Append("\"integrity\":" + S(tok.IntegrityName) + ",\"elevated\":" + (tok.IsElevatedFull ? "true" : "false") + ",\"appContainer\":" + (tok.IsAppContainer ? "true" : "false") + "}");
            b.Append(",\"privileges\":" + S(string.Join(";", tok.Privileges.Where(p => p.Enabled && !p.Removed).Select(p => p.Name))) + ",");
            b.Append("\"policies\":{");
            b.Append("\"uac\":" + (pol.UACEnabled ? "true" : "false") + ",\"lsaPPL\":" + (pol.LsaPPL || pol.LsaCfgProtected ? "true" : "false") + ",\"credGuard\":" + (pol.CredentialGuard ? "true" : "false") + ",");
            b.Append("\"appLocker\":" + (pol.AppLocker ? "true" : "false") + ",\"deviceGuard\":" + (pol.DeviceGuard ? "true" : "false") + ",\"ntlmSending\":" + S(pol.RestrictSendingNTLM == 2 ? "blocked" : "allowed") + ",\"avEdr\":" + S(string.Join(";", pol.AvEdr)) + "}");
            b.Append(",\"services\":{\"total\":" + svcs.All.Count + ",\"running\":" + svcs.All.Count(s => s.State == "Running") + ",\"unquotedPaths\":" + svcs.Unquoted.Count + ",\"writableImages\":" + svcs.WritableImages.Count + "}");
            b.Append(",\"context\":{\"hasRequiredPrivs\":" + (tok.SeImpersonatePresent || tok.SeAssignPrimaryTokenPresent ? "true" : "false") +
                    ",\"impersonate\":" + (tok.SeImpersonate ? "true" : "false") +
                    ",\"impersonatePresent\":" + (tok.SeImpersonatePresent ? "true" : "false") +
                    ",\"assignPrimaryToken\":" + (tok.SeAssignPrimaryToken ? "true" : "false") +
                    ",\"assignPrimaryTokenPresent\":" + (tok.SeAssignPrimaryTokenPresent ? "true" : "false") + "}");
            b.Append(",\"accountsWithPrivs\":[");
            for (int a = 0; a < accounts.Count; a++)
            {
                var r = accounts[a];
                if (a > 0) b.Append(",");
                b.Append("{\"name\":" + S(r.Name) + ",\"impersonate\":" + (r.Impersonate ? "true" : "false") +
                    ",\"assignPrimaryToken\":" + (r.AssignPrimary ? "true" : "false") +
                    ",\"verified\":" + (r.Verified ? "true" : "false") +
                    ",\"contexts\":[" + string.Join(",", r.Contexts.Select(S)) + "]}");
            }
            b.Append("]");
            b.Append(",\"findings\":[");
            for (int i = 0; i < findings.Count; i++)
            {
                var fnd = findings[i];
                if (i > 0) b.Append(",");
                b.Append("{");
                b.Append("\"name\":" + S(fnd.Name) + ",\"status\":" + S(fnd.Status) + ",\"confidence\":" + fnd.Confidence + ",");
                b.Append("\"mechanism\":" + S(fnd.Mechanism) + ",\"tool\":" + S(fnd.Tool) + ",\"mitigation\":" + S(fnd.Mitigation) + ",\"command\":" + S(fnd.ExampleCommand) + ",");
                b.Append("\"evidence\":[" + string.Join(",", fnd.Evidence.Select(S)) + "]}");
            }
            b.Append("]}");
            return b.ToString();
        }
    }

    // ============================ MAIN =====================================
    internal static class Program
    {
        // exact --vectors tokens + year the vector/tool was published
        // canonical check tokens used by Checks.RunAll sel() - keep in sync
        static readonly string[] VectorTokens =
        {
            "PrintSpoofer", "GodPotato", "JuicyPotato", "RottenPotato", "RoguePotato",
            "LocalPotato", "EfsPotato", "SweetPotato", "BadPotato",
            "DCOMPotato-PrinterNotify", "DCOMPotato-McpManagement",
            "CoercedPotato", "SigmaPotato", "HotPotato", "RemotePotato0",
            "Rasman", "RogueWinRM", "CertPotato", "GenericPotato",
        };

        // case-insensitive, substring-tolerant vector name resolution:
        // "godpotato" / "GODPOTATO" / "spoofer" / "dcom" (matches both DCOMPotato modes)
        static string[] ResolveVectors(string[] input)
        {
            var res = new List<string>();
            foreach (var raw in input)
            {
                var t = raw.Trim();
                if (t.Length == 0) continue;
                var hit = VectorTokens.Where(x => x.Equals(t, StringComparison.OrdinalIgnoreCase)).ToList();
                if (hit.Count == 0)
                    hit = VectorTokens.Where(x => x.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                if (hit.Count == 0)
                {
                    Console.WriteLine("[!] Unknown vector '" + raw + "' - ignored (see -v for the list)");
                    continue;
                }
                foreach (var h in hit) if (!res.Contains(h)) res.Add(h);
            }
            return res.ToArray();
        }

        static readonly (string Name, int Year)[] Vectors = new[]
        {
            ("GodPotato", 2025),
            ("RoguePotato", 2025),
            ("RogueWinRM", 2025),
            ("CertPotato", 2025),
            ("GenericPotato", 2025),
            ("DCOMPotato (McpManagement)", 2024),
            ("DCOMPotato (PrinterNotify)", 2024),
            ("CoercedPotato", 2024),
            ("SigmaPotato", 2024),
            ("LocalPotato (CVE-2023-21746)", 2023),
            ("SharpEfsPotato / EfsPotato", 2023),
            ("BadPotato", 2023),
            ("JuicyPotatoNG", 2023),
            ("RottenPotatoNG", 2023),
            ("SweetPotato", 2022),
            ("RemotePotato0", 2021),
            ("PrintSpoofer", 2020),
            ("Rasman (CVE-2020-13374)", 2020),
            ("HotPotato", 2015),
        };

        static string YearColor(int y)
        {
            if (y >= 2025) return "1;91";  // bright red - newest
            if (y >= 2024) return "1;31";  // red
            if (y >= 2023) return "1;33";  // yellow
            if (y >= 2021) return "1;36";  // cyan
            if (y >= 2019) return "1;34";  // blue
            return "90";                   // gray - legacy
        }

        static void PrintVectorList(bool color)
        {
            Console.WriteLine("  checkable vectors (color = release year, newest first):");
            foreach (var g in Vectors.GroupBy(v => v.Year).OrderByDescending(g => g.Key))
            {
                string c = YearColor(g.Key);
                string tag = color ? "\x1b[" + c + "m[" + g.Key + "]\x1b[0m" : "[" + g.Key + "]";
                string names = string.Join(color ? "\x1b[0m   \x1b[" + c + "m" : "   ", g.Select(v => v.Name));
                Console.WriteLine("    " + tag + "  " + names);
            }
            Console.WriteLine("  e.g.: --vectors SigmaPotato,GodPotato");
        }

        static int Main(string[] args)
        {
            bool json = false, quiet = false, noColor = false, forceColor = false, verbose = false;
            string outFile = null;
            string[] only = null;

            // net48 does not enable VT mode by itself: explicitly turn on
            // ENABLE_VIRTUAL_TERMINAL_PROCESSING so ANSI codes render in conhost (Win10+)
            // (before arg parsing, so -h / --vectors are colored too)
            try
            {
                IntPtr h = Native.GetStdHandle(Native.STD_OUTPUT_HANDLE);
                uint mode;
                if (h != IntPtr.Zero && h != new IntPtr(-1) && Native.GetConsoleMode(h, out mode))
                    Native.SetConsoleMode(h, mode | Native.ENABLE_VIRTUAL_TERMINAL_PROCESSING);
                Console.OutputEncoding = Encoding.UTF8;
            }
            catch { }

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if (a == "--json" || a == "-j") json = true;
                else if (a == "--quiet" || a == "-q") quiet = true;
                else if (a == "--no-color") noColor = true;
                else if (a == "--force-color") forceColor = true;
                else if (a == "--verbose" || a == "-verbose") verbose = true;
                else if (a == "--out" || a == "-o") { if (i + 1 < args.Length) outFile = args[++i]; }
                else if (a == "--vectors" || a == "-v")
                {
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("-"))
                        only = ResolveVectors(args[++i].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries));
                    bool c = forceColor || (!noColor && !Console.IsOutputRedirected);
                    if (only == null || only.Length == 0)
                    {
                        Console.WriteLine("PotatoHound - potato-family LPE recon scanner (C#)\n" +
                            "  --vectors A,B  show VECTOR ASSESSMENT details (only for listed vectors)\n");
                        PrintVectorList(c);
                        return 0;
                    }
                }
                else if (a == "--help" || a == "-h" || a == "-?")
                {
                    bool c = forceColor || (!noColor && !Console.IsOutputRedirected);
                    Console.WriteLine("PotatoHound - potato-family LPE recon scanner (C#)\n" +
                        "  --json         print JSON to stdout\n  --quiet        no console output\n" +
                        "  --no-color     plain console\n  --force-color  color even when redirected\n" +
                        "  --out <path>   save report\n" +
                        "  --vectors A,B  show VECTOR ASSESSMENT details (only for listed vectors)\n" +
                        "  --verbose      show the full 19-vector matrix (default: VULNERABILITY shortlist only)\n");
                    PrintVectorList(c);
                    return 0;
                }
            }

            bool color = forceColor || (!noColor && !Console.IsOutputRedirected);
            try
            {
                var sys = Collector.GetSystem();
                var tok = Collector.GetToken();
                var pol = Collector.GetPolicies();
                var svcs = Collector.GetServices();
                var hotfixes = Collector.GetHotfixes();
                var findings = Checks.RunAll(sys, tok, pol, svcs, hotfixes, only);
                bool hasRequired = tok.SeImpersonatePresent || tok.SeAssignPrimaryTokenPresent;
                var accounts = (!hasRequired || only != null) ? Collector.GetAccounts(svcs) : new List<AccountRow>();

                string path = outFile;

                if (path != null)
                {
                    try { File.WriteAllText(path, json ? Report.BuildJson(sys, tok, pol, svcs, hotfixes, findings, accounts) : Report.BuildText(sys, tok, pol, svcs, hotfixes, findings, accounts, only != null, verbose, false), new System.Text.UTF8Encoding(true)); }
                    catch (Exception e) { if (!quiet) Console.WriteLine("[!] Could not save report: " + e.Message); }
                }

                if (!quiet)
                {
                    Console.WriteLine(Report.BuildText(sys, tok, pol, svcs, hotfixes, findings, accounts, only != null, verbose, color));
                    if (json) Console.WriteLine(Report.BuildJson(sys, tok, pol, svcs, hotfixes, findings, accounts));
                    if (path != null) Console.WriteLine("[*] Report saved to: " + path);
                }
                else if (json)
                {
                    Console.WriteLine(Report.BuildJson(sys, tok, pol, svcs, hotfixes, findings, accounts));
                }

                return findings.Count(f => f.Status == "VULNERABLE" || f.Status == "LIKELY");
            }
            catch (Exception e)
            {
                Console.WriteLine("[!] Auditor failed: " + e);
                return 2;
            }
        }
    }
}
