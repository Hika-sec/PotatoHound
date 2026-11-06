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

## Precompiled Binaries

- **In Repository:** Ready-to-use binaries are organized in the [`bin/`](./bin) directory for each exploit.
- **Releases:** Download individual packages or the all-in-one bundle (`potato-exploits-all.zip`) from [GitHub Releases](https://github.com/Hika-sec/potato-exploits/releases/tag/latest).

## Building
On a Windows machine with Visual Studio (C++ and .NET desktop development tools):
```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```
All compiled executables and packages will be located in the `dist/` directory.

## Learning Resources
- https://hideandsec.sh/books/windows-sNL/page/in-the-potato-family-i-want-them-all/
- https://jlajara.gitlab.io/Potatoes_Windows_Privesc
