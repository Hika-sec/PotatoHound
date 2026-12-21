# PotatoHound

Red team recon scanner for the Windows "Potato" family of LPEs — local privilege escalation to `NT AUTHORITY\SYSTEM`.

Single-file C# / .NET Framework 4.8, **no dependencies**, runs **without UAC / elevation** (read-only scanner, no prompts, no files written by default).

Re-implementation of `SeImpersonateAuditor.ps1` — checks are built from the actual exploit mechanisms of each potato, not from generic keyword checks.

## What it checks

- **Current token** — privileges via direct P/Invoke (`OpenProcessToken` + `TokenPrivileges`), integrity level, admin membership
- **System** — OS edition / build / architecture, install date, domain/DC, AV/EDR, AMSI, hotfixes
- **Security policies** — UAC, LSA PPL, Credential Guard, AppLocker, Device Guard, NTLM sending, PowerShell policy
- **Services** — status / account / image path for the key potato-relevant services, unquoted paths, writable images, custom service accounts
- **Logged-in users** that hold `SeImpersonate` / `SeAssignPrimaryToken` (live token scan + default policy) — contexts from which a potato lands you in SYSTEM

### Vectors (19 checks)

| Vector | Mechanism |
|---|---|
| PrintSpoofer | Spooler RPC — hijack `SetPrinterDefaults`, run as SYSTEM |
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

Each finding carries: status (`VULNERABLE` / `LIKELY` / `POSSIBLE` / `NOT_VULNERABLE` / `INFO`), confidence 0–10, evidence lines, tool reference and mitigation.

**Privilege semantics** (verified against the exploit sources): most potatoes call `AdjustTokenPrivileges` themselves, so a privilege **present in the token but disabled** is treated as exploitable (`POSSIBLE 3` → `VULNERABLE` for e.g. PrintSpoofer). The exceptions are `CoercedPotato` (bundled ohpe source) and `BadPotato` (bundled BeichenDream source) — neither enables the privilege itself, so they require `SeImpersonate`/`SeAssignPrimaryToken` **already enabled** (`BadPotato`: `OpenThreadToken(Impersonation)` + `CreateProcessWithTokenW`). `LocalPotato`, `HotPotato` and `RemotePotato0` need **no privilege at all** in the current token.

## Usage

```
PotatoHound.exe                 full report to console
PotatoHound.exe --json          print JSON to stdout (after the text report)
PotatoHound.exe --json --quiet  clean JSON only (C2 parsing)
PotatoHound.exe --out <path>    save report to path (not written by default)
PotatoHound.exe --quiet         no console output
PotatoHound.exe --no-color      plain console output
PotatoHound.exe --force-color   color even when redirected (C2)
PotatoHound.exe --vectors A,B  vector assessment details (only listed vectors)
PotatoHound.exe -v              list all checkable vectors
PotatoHound.exe -h              help
```

`--vectors` names are **case-insensitive and substring-tolerant**: `--vectors godpOtato`, `--vectors spoofer,dcom,efs` all work (partial names resolve to every matching check, e.g. `dcom` → both DCOMPotato modes). Unknown names are warned and ignored: `[!] Unknown vector 'xyz' - ignored (see -v for the list)`.

### Exit code (for C2 scripting)

`0` = no `VULNERABLE`/`LIKELY` findings, `N` = their count, `2` = fatal error.

### Examples

```
# minimal output for C2: only the matrix
PotatoHound.exe --no-color

# deep-dive on specific vectors (case-insensitive, partial names OK; also prints users you can potato from)
PotatoHound.exe --vectors godpotato,sigma

# machine-readable, clean JSON only
PotatoHound.exe --json --quiet
```

## C2 (Cobalt Strike `execute-assembly`)

The tool is a plain managed .NET 4.8 assembly with no native dependencies — it runs in-memory inside the C2 backend process:

```
execute-assembly <path>\PotatoHound.exe --json --force-color
```

Output goes to the agent's stdout; no process, no file, no prompts are created on the target.

## Building

Requires the .NET SDK (any modern SDK builds net48 via the bundled reference assemblies):

```
dotnet build -c Release
# -> bin\Release\PotatoHound.exe
```

No Visual Studio, no .NET Framework targeting packs, no NuGet restore of runtime packages needed on the target machine.

## Sample output (abridged)

```
================================================================
[1] SYSTEM
    OS..................... Windows 10 Pro
    Build.................. 19045  (v6.3.19045)
    ...
[2] SECURITY POLICIES
    UAC.................... Enabled
    LSA PPL................ Disabled
    ...
[3] CURRENT CONTEXT
    User................... DESKTOP-XXX\User
    Integrity.............. Low
    Elevated............... no    AppContainer: no
    Local admin............ yes (S-1-5-32-544)
    Enabled privileges..... (none)
----------------------------------------------------------------
[4] LOGGED-IN USERS THAT CAN POTATO INTO SYSTEM
    DESKTOP-XXX\User                (default policy)
----------------------------------------------------------------
[5] SERVICES
    Total: 295  (running: 115)
    Key potato-relevant services:
      [RUNNING] Spooler              as LocalSystem  | C:\Windows\System32\spoolsv.exe
      ...
----------------------------------------------------------------
[6] MATRIX: vector fitness for THIS context
    [VECTOR                            ] STATUS           CONF   KEY REQUIREMENT
    ----------------------------------   ---------------  ----   ----------------------------------------
    [PrintSpoofer                  ] NOT_VULNERABLE  2/10   Spooler + Imp present               [-  -]
    [GodPotato                     ] NOT_VULNERABLE  5/10   build 9200..26099 + Imp present +~  [-  -]
    ...
    [LocalPotato (CVE-2023-21746)  ] VULNERABLE      8/10   NTLM + target; SMB patched from ~  [VULNERABILITY]
    ...
    ----------------------------------   ---------------  ----   ----------------------------------------

    >> [+] VULNERABILITY (8 exploitable vector(s) for THIS context):
       VULNERABILITY  LocalPotato (CVE-2023-21746)     VULNERABLE   8/10
       VULNERABILITY  RemotePotato0                    LIKELY       6/10
       VULNERABILITY  RogueWinRM                       POSSIBLE     5/10
       ...
```
Every vector that can plausibly exploit into SYSTEM from the current context is tagged `[VULNERABILITY]` in the matrix (bold red) and repeated in the closing `>> [+] VULNERABILITY (n ...)` block — grep for `VULNERABILITY` to collect the shortlist.

## Patch cutoffs (when a vector is cut off)

| Vector | Cut off when | Result |
|--------|--------------|--------|
| GodPotato | build >= 26100 (Win11 24H2: 2024 DCOM/OXID CUs shipped out of box) | NOT_VULNERABLE 8 |
| SigmaPotato | build >= 26100 (same DCOM fix family; author claims persistence) | NOT_VULNERABLE 6 |
| HotPotato | build > 14393 (OS replaced the CRL/WPAD path) | NOT_VULNERABLE 1 |
| RemotePotato0 | build >= 26100 (2024 DCOM CUs, not documented for this tool) | downgraded to POSSIBLE 4 |
| LocalPotato (SMB) | Jan-2023 CU installed (KB5022282 or superseding) | NOT_VULNERABLE 6 (HTTP/WebDAV variant noted) |
| SharpEfsPotato / EfsPotato | Jan/Feb-2023 MS-EFSR fix-window CUs installed | NOT_VULNERABLE 6 (EfsRpcEncryptFileSrv bypass noted - verify with PoC) |
| CoercedPotato (MS-EFSR path) | same MS-EFSR fix-window CUs | EFSR path closed, MS-RPWN (spooler) stays |
| Everything else | no build-based mitigation known | evaluated without cutoff |

CU-only fixes are cut **only when the CU is actually installed** (hotfix list check) - an unpatched 22H2 still reads VULNERABLE.

## Notes

- Findings are **potential**, not proven — always verify in a controlled environment.
- The scanner opens process tokens with `PROCESS_QUERY_INFORMATION`; processes it cannot open simply yield no live evidence (policy-based rows are marked `(default policy)`).
- 32-bit host process (e.g. a 32-bit C2 backend): tokens of 64-bit processes cannot be inspected — live-verified rows will be sparse.
