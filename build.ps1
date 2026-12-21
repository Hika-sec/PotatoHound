param (
    [string]$OutDir = "$PSScriptRoot\dist",
    [string]$Configuration = "Release"
)

$PSNativeCommandUseErrorActionPreference = $false
$ErrorActionPreference = "Continue"

Write-Host "==========================================" -ForegroundColor Cyan
Write-Host "     Building Potato Exploits Suite       " -ForegroundColor Cyan
Write-Host "==========================================" -ForegroundColor Cyan

$baseDir = $PSScriptRoot

if (-not (Test-Path $OutDir)) {
    New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
}

# Locate MSBuild
$msbuild = "msbuild.exe"
if (-not (Get-Command $msbuild -ErrorAction SilentlyContinue)) {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path $vswhere) {
        $vsPath = & $vswhere -latest -requires Microsoft.Component.MSBuild -property installationPath
        if ($vsPath) {
            $foundMsbuild = Join-Path $vsPath "MSBuild\Current\Bin\MSBuild.exe"
            if (Test-Path $foundMsbuild) {
                $msbuild = $foundMsbuild
                Write-Host "[+] Found MSBuild: $msbuild" -ForegroundColor Green
            }
        }
    }
}

# Locate csc.exe
$csc = (Get-Command "csc.exe" -ErrorAction SilentlyContinue).Source
if (-not $csc) {
    $frameworkPaths = @(
        "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe",
        "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe"
    )
    foreach ($fp in $frameworkPaths) {
        if (Test-Path $fp) {
            $csc = $fp
            break
        }
    }
}
Write-Host "[+] Using csc: $csc" -ForegroundColor Green

# Locate nuget.exe
$hasNuGet = [bool](Get-Command "nuget.exe" -ErrorAction SilentlyContinue)

function Build-MSBuild {
    param(
        [string]$Path,
        [string]$Platform = "",
        [string[]]$ExtraArgs = @()
    )
    $argsList = @(
        $Path,
        "/p:Configuration=$Configuration",
        "/m",
        "/v:minimal"
    )
    if ($Platform) {
        $argsList += "/p:Platform=$Platform"
    }
    if ($ExtraArgs) {
        $argsList += $ExtraArgs
    }
    Write-Host "[*] Building MSBuild: $Path ($Platform)" -ForegroundColor Yellow
    & $msbuild $argsList
}

function Copy-Artifacts {
    param(
        [string]$SourceDir,
        [string]$DestSubDir,
        [string[]]$Filter = @("*.exe", "*.dll")
    )
    $dest = Join-Path $OutDir $DestSubDir
    if (-not (Test-Path $dest)) {
        New-Item -ItemType Directory -Path $dest -Force | Out-Null
    }
    foreach ($pattern in $Filter) {
        Get-ChildItem -Path $SourceDir -Filter $pattern -Recurse -File -ErrorAction SilentlyContinue | ForEach-Object {
            Copy-Item $_.FullName -Destination $dest -Force
            Write-Host "    -> Copied $($_.Name) to $DestSubDir" -ForegroundColor Gray
        }
    }
}

$commonCppArgs = @("/p:PlatformToolset=v143", "/p:WindowsTargetPlatformVersion=10.0")

# 1. BadPotato
Write-Host "`n--- [1/18] BadPotato ---" -ForegroundColor Magenta
Build-MSBuild "$baseDir\potatos\BadPotato\BadPotato.csproj" "AnyCPU" @("/p:OutputType=Exe", "/p:TargetFrameworkVersion=v4.8")
Copy-Artifacts "$baseDir\potatos\BadPotato\bin\$Configuration" "BadPotato"

# 2. CoercedPotato
Write-Host "`n--- [2/18] CoercedPotato ---" -ForegroundColor Magenta
Build-MSBuild "$baseDir\potatos\CoercedPotato\CoercedPotato.sln" "x64" $commonCppArgs
Copy-Artifacts "$baseDir\potatos\CoercedPotato\x64\$Configuration" "CoercedPotato"

# 3. DCOMPotato
Write-Host "`n--- [3/18] DCOMPotato ---" -ForegroundColor Magenta
$dcomDest = Join-Path $OutDir "DCOMPotato"
New-Item -ItemType Directory -Path $dcomDest -Force | Out-Null
if ($csc) {
    & $csc /unsafe /out:"$dcomDest\McpManagementPotato.exe" "$baseDir\potatos\DCOMPotato\McpManagementPotato.cs"
    & $csc /unsafe /out:"$dcomDest\PrinterNotifyPotato.exe" "$baseDir\potatos\DCOMPotato\PrinterNotifyPotato.cs"
    Write-Host "    -> Built McpManagementPotato.exe & PrinterNotifyPotato.exe" -ForegroundColor Gray
}

# 4. efspotato
Write-Host "`n--- [4/18] efspotato ---" -ForegroundColor Magenta
$efsDest = Join-Path $OutDir "efspotato"
New-Item -ItemType Directory -Path $efsDest -Force | Out-Null
if ($csc) {
    & $csc /platform:x64 /nowarn:1691,618 /out:"$efsDest\EfsPotato_x64.exe" "$baseDir\potatos\efspotato\EfsPotato.cs"
    & $csc /platform:x86 /nowarn:1691,618 /out:"$efsDest\EfsPotato_x86.exe" "$baseDir\potatos\efspotato\EfsPotato.cs"
    Write-Host "    -> Built EfsPotato_x64.exe & EfsPotato_x86.exe" -ForegroundColor Gray
}

# 5. GenericPotato
Write-Host "`n--- [5/18] GenericPotato ---" -ForegroundColor Magenta
if ($hasNuGet) {
    nuget restore "$baseDir\potatos\GenericPotato\GenericPotato.sln" -PackagesDirectory "$baseDir\potatos\GenericPotato\packages"
}
Build-MSBuild "$baseDir\potatos\GenericPotato\GenericPotato.sln" "Any CPU" @("/p:TargetFrameworkVersion=v4.8")
Copy-Artifacts "$baseDir\potatos\GenericPotato\bin\$Configuration" "GenericPotato"

# 6. GhostPotato
Write-Host "`n--- [6/18] GhostPotato ---" -ForegroundColor Magenta
$ghostDest = Join-Path $OutDir "GhostPotato"
New-Item -ItemType Directory -Path $ghostDest -Force | Out-Null
Copy-Item "$baseDir\potatos\GhostPotato\*" -Destination $ghostDest -Recurse -Force
Write-Host "    -> Copied GhostPotato scripts" -ForegroundColor Gray

# 7. GodPotato
Write-Host "`n--- [7/18] GodPotato ---" -ForegroundColor Magenta
Build-MSBuild "$baseDir\potatos\GodPotato\GodPotato.csproj" "AnyCPU" @("/p:OutputType=Exe", "/p:TargetFrameworkVersion=v4.8")
Copy-Artifacts "$baseDir\potatos\GodPotato\bin\$Configuration" "GodPotato"

# 8. HotPotato
Write-Host "`n--- [8/18] HotPotato ---" -ForegroundColor Magenta
Build-MSBuild "$baseDir\potatos\HotPotato\source\Potato\Potato.sln" "Any CPU" @("/p:TargetFrameworkVersion=v4.8")
Copy-Artifacts "$baseDir\potatos\HotPotato\source\Potato\Potato\bin\$Configuration" "HotPotato"

# 9. JuicyPotatoNG
Write-Host "`n--- [9/18] JuicyPotatoNG ---" -ForegroundColor Magenta
Build-MSBuild "$baseDir\potatos\JuicyPotatoNG\JuicyPotatoNG.sln" "x64" $commonCppArgs
Build-MSBuild "$baseDir\potatos\JuicyPotatoNG\JuicyPotatoNG.sln" "x86" $commonCppArgs
$jDest = Join-Path $OutDir "JuicyPotatoNG"
New-Item -ItemType Directory -Path $jDest -Force | Out-Null
if (Test-Path "$baseDir\potatos\JuicyPotatoNG\x64\$Configuration\JuicyPotatoNG.exe") {
    Copy-Item "$baseDir\potatos\JuicyPotatoNG\x64\$Configuration\JuicyPotatoNG.exe" -Destination "$jDest\JuicyPotatoNG_x64.exe" -Force
}
if (Test-Path "$baseDir\potatos\JuicyPotatoNG\$Configuration\JuicyPotatoNG.exe") {
    Copy-Item "$baseDir\potatos\JuicyPotatoNG\$Configuration\JuicyPotatoNG.exe" -Destination "$jDest\JuicyPotatoNG_x86.exe" -Force
}

# 10. LocalPotato
Write-Host "`n--- [10/18] LocalPotato ---" -ForegroundColor Magenta
Build-MSBuild "$baseDir\potatos\LocalPotato\LocalPotato.sln" "x64" $commonCppArgs
Copy-Artifacts "$baseDir\potatos\LocalPotato\x64\$Configuration" "LocalPotato"

# 11. printspoofer
Write-Host "`n--- [11/18] printspoofer ---" -ForegroundColor Magenta
Build-MSBuild "$baseDir\potatos\printspoofer\PrintSpoofer.sln" "x64" $commonCppArgs
Build-MSBuild "$baseDir\potatos\printspoofer\PrintSpoofer.sln" "x86" $commonCppArgs
$pDest = Join-Path $OutDir "PrintSpoofer"
New-Item -ItemType Directory -Path $pDest -Force | Out-Null
if (Test-Path "$baseDir\potatos\printspoofer\x64\$Configuration\PrintSpoofer.exe") {
    Copy-Item "$baseDir\potatos\printspoofer\x64\$Configuration\PrintSpoofer.exe" -Destination "$pDest\PrintSpoofer_x64.exe" -Force
}
if (Test-Path "$baseDir\potatos\printspoofer\$Configuration\PrintSpoofer.exe") {
    Copy-Item "$baseDir\potatos\printspoofer\$Configuration\PrintSpoofer.exe" -Destination "$pDest\PrintSpoofer_x86.exe" -Force
}

# 12. RemotePotato0
Write-Host "`n--- [12/18] RemotePotato0 ---" -ForegroundColor Magenta
Build-MSBuild "$baseDir\potatos\RemotePotato0\RemotePotato0.sln" "x64" $commonCppArgs
Copy-Artifacts "$baseDir\potatos\RemotePotato0\x64\$Configuration" "RemotePotato0"

# 13. RoguePotato
Write-Host "`n--- [13/18] RoguePotato ---" -ForegroundColor Magenta
Build-MSBuild "$baseDir\potatos\RoguePotato\RoguePotato.sln" "x64" $commonCppArgs
Copy-Artifacts "$baseDir\potatos\RoguePotato\x64\$Configuration" "RoguePotato"

# 14. RottenPotatoNG
Write-Host "`n--- [14/18] RottenPotatoNG ---" -ForegroundColor Magenta
Build-MSBuild "$baseDir\potatos\RottenPotatoNG\RottenPotatoEXE\MSFRottenPotato.sln" "x64" $commonCppArgs
Build-MSBuild "$baseDir\potatos\RottenPotatoNG\RottenPotatoEXE\MSFRottenPotato.sln" "x86" $commonCppArgs
$rDest = Join-Path $OutDir "RottenPotatoNG"
New-Item -ItemType Directory -Path $rDest -Force | Out-Null
if (Test-Path "$baseDir\potatos\RottenPotatoNG\RottenPotatoEXE\x64\$Configuration\MSFRottenPotato.exe") {
    Copy-Item "$baseDir\potatos\RottenPotatoNG\RottenPotatoEXE\x64\$Configuration\MSFRottenPotato.exe" -Destination "$rDest\MSFRottenPotato_x64.exe" -Force
}
if (Test-Path "$baseDir\potatos\RottenPotatoNG\RottenPotatoEXE\$Configuration\MSFRottenPotato.exe") {
    Copy-Item "$baseDir\potatos\RottenPotatoNG\RottenPotatoEXE\$Configuration\MSFRottenPotato.exe" -Destination "$rDest\MSFRottenPotato_x86.exe" -Force
}

# 15. SharpEfsPotato
Write-Host "`n--- [15/18] SharpEfsPotato ---" -ForegroundColor Magenta
Build-MSBuild "$baseDir\potatos\SharpEfsPotato\SharpEfsPotato.sln" "Any CPU" @("/p:TargetFrameworkVersion=v4.8")
Copy-Artifacts "$baseDir\potatos\SharpEfsPotato\SharpEfsPotato\bin\$Configuration" "SharpEfsPotato"

# 16. SigmaPotato
Write-Host "`n--- [16/18] SigmaPotato ---" -ForegroundColor Magenta
Build-MSBuild "$baseDir\potatos\SigmaPotato\SigmaPotato.csproj" "AnyCPU"
Copy-Artifacts "$baseDir\potatos\SigmaPotato\bin\$Configuration" "SigmaPotato"

# 17. SweetPotato
Write-Host "`n--- [17/18] SweetPotato ---" -ForegroundColor Magenta
if ($hasNuGet) {
    nuget restore "$baseDir\potatos\SweetPotato\SweetPotato.sln" -PackagesDirectory "$baseDir\potatos\SweetPotato\packages"
}
Build-MSBuild "$baseDir\potatos\SweetPotato\SweetPotato.sln" "Any CPU" @("/p:TargetFrameworkVersion=v4.8")
Copy-Artifacts "$baseDir\potatos\SweetPotato\bin\$Configuration" "SweetPotato"

# 18. PotatoHound
Write-Host "`n--- [18/18] PotatoHound ---" -ForegroundColor Magenta
$phDest = Join-Path $OutDir "PotatoHound"
New-Item -ItemType Directory -Path $phDest -Force | Out-Null
$dotnet = (Get-Command "dotnet.exe" -ErrorAction SilentlyContinue).Source
if ($dotnet) {
    & $dotnet build "$baseDir\potatohound\PotatoHound.csproj" -c $Configuration -v minimal
    $phExe = "$baseDir\potatohound\bin\$Configuration\PotatoHound.exe"
    if (Test-Path $phExe) {
        Copy-Item $phExe -Destination "$phDest\PotatoHound.exe" -Force
        Write-Host "    -> Built PotatoHound.exe" -ForegroundColor Gray
    }
} elseif ($msbuild) {
    Build-MSBuild "$baseDir\potatohound\PotatoHound.csproj" "AnyCPU" @("/restore")
    $phExe = "$baseDir\potatohound\bin\$Configuration\PotatoHound.exe"
    if (Test-Path $phExe) {
        Copy-Item $phExe -Destination "$phDest\PotatoHound.exe" -Force
        Write-Host "    -> Built PotatoHound.exe" -ForegroundColor Gray
    }
} else {
    # precompiled fallback
    Copy-Item "$baseDir\bin\PotatoHound\PotatoHound.exe" -Destination "$phDest\PotatoHound.exe" -Force
    Write-Host "    -> Using precompiled PotatoHound.exe (no dotnet/msbuild found)" -ForegroundColor Yellow
}

Write-Host "`n==========================================" -ForegroundColor Cyan
Write-Host "Creating ZIP Archives" -ForegroundColor Cyan
Write-Host "==========================================" -ForegroundColor Cyan

$zipDir = Join-Path $OutDir "zips"
if (-not (Test-Path $zipDir)) {
    New-Item -ItemType Directory -Path $zipDir -Force | Out-Null
}

Get-ChildItem -Path $OutDir -Directory | Where-Object { $_.Name -ne "zips" } | ForEach-Object {
    $files = Get-ChildItem -Path $_.FullName -File -Recurse
    if ($files.Count -gt 0) {
        $subName = $_.Name
        $targetZip = Join-Path $zipDir "$subName.zip"
        Compress-Archive -Path "$($_.FullName)\*" -DestinationPath $targetZip -Force
        Write-Host "[+] Created $targetZip ($($files.Count) files)" -ForegroundColor Green
    } else {
        Write-Host "[-] Skipping empty folder: $($_.Name)" -ForegroundColor Yellow
    }
}

$allZip = Join-Path $zipDir "potato-exploits-all.zip"
$builtZips = Get-ChildItem -Path $zipDir -Filter "*.zip" | Where-Object { $_.Name -ne "potato-exploits-all.zip" }
if ($builtZips.Count -gt 0) {
    $validFolders = Get-ChildItem -Path $OutDir -Directory | Where-Object {
        $_.Name -ne "zips" -and (Get-ChildItem -Path $_.FullName -File -Recurse).Count -gt 0
    }
    if ($validFolders.Count -gt 0) {
        Compress-Archive -Path $validFolders.FullName -DestinationPath $allZip -Force
        Write-Host "[+] Created Full Bundle: $allZip" -ForegroundColor Green
    }
}

Write-Host "`n[✓] All builds completed! Output in: $OutDir" -ForegroundColor Green
exit 0
