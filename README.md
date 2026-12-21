## PotatoHound - Potato LPE Recon Scanner

[./potatohound](./potatohound) is not a single exploit but an evidence-based **recon/audit scanner** for the whole potato class: run it once (no elevation, no UAC prompts, read-only) and it tells you which potatoes from this collection are viable on the target and from which context.

- **No dependencies**, .NET Framework 4.8, C2-friendly: `execute-assembly PotatoHound.exe --json --force-color`
- Token privilege analysis via direct P/Invoke (no `whoami` parsing)
- OS build/edition/arch, security policies (UAC, LSA PPL, CredGuard, AppLocker, Device Guard, NTLM)
- Service analysis: status, account, image path, unquoted paths, writable images
- Finds logged-in users holding `SeImpersonate` / `SeAssignPrimaryToken` (live token scan + default policy) - the contexts from which a potato lands in SYSTEM
- Each finding: status (`VULNERABLE`/`LIKELY`/`POSSIBLE`/`NOT_VULNERABLE`/`INFO`), confidence 0-10, evidence, tool reference, mitigation
- The report ends with a `>> [+] VULNERABILITY (n ...)` shortlist (bold yellow) — exploitable vectors sorted most severe first; the full 19-vector matrix (with red `[VULNERABILITY]` tags) is available via `--verbose`
- Hard build cutoffs: a vector is cut off the moment the OS ships the fix out of the box (GodPotato/SigmaPotato from build 26100, HotPotato above 14393, RemotePotato0 downgraded from 26100); CU-only fixes (LocalPotato, EFS) are cut only when the CU itself is installed
- Exit code = number of `VULNERABLE`/`LIKELY` findings (C2 scripting)
- Privilege semantics are per-exploit (verified against the exploit sources): most potatoes `AdjustTokenPrivileges` themselves, so a privilege **present but disabled** in the token counts as exploitable; `BadPotato` / `CoercedPotato` (no `AdjustTokenPrivileges` in the bundled source) require it **enabled**; `LocalPotato` / `HotPotato` / `RemotePotato0` need **no privilege at all**

### Covered vectors (audited)

| Vector | Mechanism |
|--------|-----------|
| PrintSpoofer | Spooler RPC - hijack `SetPrinterDefaults`, run as SYSTEM |
| GodPotato | DCOM activation via RPCSS OXID flaw |
| JuicyPotatoNG | DCOM LocalActivation on vulnerable CLSIDs (brute-force CLSID mode) |
| RottenPotatoNG | DCOM LocalActivation on the BITS CLSID + local RPC relay |
| RoguePotato | Rogue OXID resolver on redirected port 135 |
| LocalPotato (CVE-2023-21746) | NTLM local reflection via Print Notify / LSA |
| SharpEfsPotato / EfsPotato | EFS RPC `EfsRpcEncryptFileSrv` — bypass of the CVE-2021-36942 `EfsRpcOpenFileRaw` fix |
| SweetPotato | Multi-mode: DCOM / WinRM / EfsRpc / Spooler |
| BadPotato | Spooler MS-RPWN + token duplication (`Imp`+`Apt` enabled) |
| DCOMPotato (PrinterNotify) | Print Notify DCOM object via MS-RPWN (needs running Spooler) |
| DCOMPotato (McpManagement) | McpManagementService DCOM activation (needs running service) |
| CoercedPotato | Coerce SYSTEM into RPCing your listener (MS-EFSR / MS-RPWN) |
| SigmaPotato | DCOM activation via ORCB hook + OLE32 unmarshal (no CLSID required) |
| HotPotato | Srv2008..Win10 1607 CRL/WPAD CIFS relay |
| RemotePotato0 | Cross-session rogue OXID bridging |
| GenericPotato | Generic DCOM activation harness |
| RogueWinRM | Hijack port 5985, crafted certificate |
| Rasman (CVE-2020-13374) | RemoteAccess named pipe write access |
| CertPotato | AD CS ESC1/ESC8 + PKINIT (domain) |

```
PotatoHound.exe                 full report to console
PotatoHound.exe --json --quiet  clean JSON only (C2 parsing)
PotatoHound.exe --out <path>    save report to path
PotatoHound.exe --vectors A,B  vector assessment details (only listed vectors)
PotatoHound.exe --verbose       full 19-vector matrix (default: VULNERABILITY shortlist only)
PotatoHound.exe --force-color   color even when redirected
PotatoHound.exe --no-color      plain console
PotatoHound.exe -v              list all checkable vectors
PotatoHound.exe -h              help
```

Build: `dotnet build -c Release` (any modern .NET SDK) - no Visual Studio or targeting packs required.

## Precompiled Binaries

- **In Repository:** Ready-to-use binaries are organized in the [`bin/`](./bin) directory for each exploit.
- **Releases:** Download individual packages or the all-in-one bundle (`potato-exploits-all.zip`) from [GitHub Releases](https://github.com/Hika-sec/potato-exploits/releases/tag/latest).

## Building
On a Windows machine with Visual Studio (C++ and .NET desktop development tools):
```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```
All compiled executables and packages will be located in the `dist/` directory.

# Potato-Exploits

Collection of Windows privilege escalation potato exploits.

| # | Exploit | Architecture | Windows Versions | Build Method | .NET / PlatformToolset | GitHub |
|---|---------|--------------|------------------|--------------|----------------------|--------|
| 1 | RotenPotato | x86/x64 | Windows 7-10 / Server 2008-2019 | C++ (MSVC) - 3 vcxproj files | PlatformToolset v141, WinTarget 8.1 | https://github.com/breenmachine/RottenPotatoNG/ |
| 2 | JuicyPotato | x86/x64 | Windows 7-10 / Server 2008-2019 | C++ (MSVC) | PlatformToolset v142, WinTarget 10.0 | https://github.com/antonioCoco/JuicyPotatoNG |
| 3 | RoguePotato | x86/x64 | Windows 10 / Server 2016+ | C++ (MSVC) - 2 vcxproj files | PlatformToolset v142, WinTarget 10.0 | https://github.com/antonioCoco/RoguePotato |
| 4 | PrintSpoofer | x64 | Windows 8.1-10 / Server 2012-2019 | C++ (MSVC) | PlatformToolset v142, WinTarget 10.0 | https://github.com/itm4n/printspoofer |
| 5 | SweetPotato | x86/x64 | Windows 7-10 / Server 2008-2019 | C# (MSBuild) | .NET Framework v4.6.1, ToolsVersion 15.0 | https://github.com/CCob/SweetPotato |
| 6 | EFSPotato | x86/x64 | Windows 7-10 / Server 2008-2019 | C# (csc.exe) | .NET Framework 2.0/3.5/4.x | https://github.com/zcgonvh/efspotato |
| 7 | GodPotato | x86/x64 (AnyCPU) | Windows 8-11 / Server 2012-2022 | C# (MSBuild) | .NET Framework v2.0, ToolsVersion 15.0 | https://github.com/BeichenDream/GodPotato |
| 8 | RemotePotato0 | x64 | Windows 10 / Server 2016+ | C++ (MSVC) | PlatformToolset v142, WinTarget 10.0 | https://github.com/antonioCoco/RemotePotato0 |
| 9 | LocalPotato | x64 | Windows 10 / Server 2016+ | C++ (MSVC) | PlatformToolset v143, WinTarget 10.0 | https://github.com/decoder-it/LocalPotato |
| 10 | BadPotato | x86/x64 | Windows 7-10 / Server 2008-2019 | C# (MSBuild) | .NET Framework (unspecified), ToolsVersion 15.0 | https://github.com/BeichenDream/BadPotato |
| 11 | SigmaPotato | x64 | Windows 10 / Server 2016+ | C# (MSBuild) | .NET Framework v4.8, ToolsVersion 15.0 | https://github.com/tylerdotrar/SigmaPotato |
| 12 | SharpEfsPotato | x86/x64 | Windows 7-10 / Server 2008-2019 | C# (MSBuild) | .NET Framework v4.0, ToolsVersion 15.0 | https://github.com/bugch3ck/SharpEfsPotato |
| 13 | DCOMPotato | x64 | Windows 10 / Server 2016+ | C# (csc.exe) | .NET Framework 4.x (x64 only) | https://github.com/zcgonvh/DCOMPotato |
| 14 | Hot Potato | x86 | Windows 7-8.1 | C# (MSBuild) - 3 projects | .NET Framework v3.5, ToolsVersion 12.0 | https://github.com/foxglovesec/Potato |
| 15 | GhostPotato | Python (arch-independent) | Windows 7-10 | Python 3 | Python 3.x | https://github.com/Ridter/GhostPotato |
| 16 | GenericPotato | x86/x64 | Windows 7-11 / Server 2008-2022 | C# (MSBuild) | .NET Framework v4.5, ToolsVersion 15.0 | https://github.com/micahvandeusen/GenericPotato |
| 17 | CoercedPotato | x64 | Windows 10 / Server 2016+ | C++ (MSVC) | PlatformToolset v143, WinTarget 10.0 | https://github.com/Prepouce/CoercedPotato |
| 18 | PotatoHound | x86/x64 (AnyCPU) | Windows 7-11 / Server 2008-2022 | C# (dotnet SDK / MSBuild) | .NET Framework v4.8 | [./potatohound](./potatohound) |

## Learning Resources
- https://hideandsec.sh/books/windows-sNL/page/in-the-potato-family-i-want-them-all/
- https://jlajara.gitlab.io/Potatoes_Windows_Privesc
