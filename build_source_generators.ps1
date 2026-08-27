# build_source_generators.ps1

Write-Host "Building NetShift Source Generators..." -ForegroundColor Cyan

# 1. Run dotnet build (Release: this generator runs inside the compiler on every
# keystroke/domain reload, so an unoptimized Debug build is wasted cost on every one of
# those invocations, not just at build time)
dotnet build SourceGenerators/NetShift.SourceGenerators/NetShift.SourceGenerators.csproj -c Release
if ($LASTEXITCODE -ne 0) {
    Write-Error "Failed to build Source Generators."
    exit $LASTEXITCODE
}

# 2. Define paths
$sourceDll = "SourceGenerators/NetShift.SourceGenerators/bin/Release/netstandard2.0/NetShift.SourceGenerators_v2.dll"
$destDll = "Assets/BATTLEOVERRIDE/NetShift/Runtime/SourceGenerators/NetShift.SourceGenerators_v2.dll"

# 3. Copy DLL to Assets
Write-Host "Copying compiled DLL to Assets..." -ForegroundColor Green
Copy-Item -Path $sourceDll -Destination $destDll -Force

# Record which sources produced it. The checked-in analyzer was previously a stale Debug artifact
# older than StateGenerator.cs, so no generator fix reached a compilation and nobody could tell
# from the repo which source produced the shipped analyzer. CI now fails on that drift.
Write-Host "Stamping artifact provenance..." -ForegroundColor Green
& bash "./scripts/artifact_stamp.sh" stamp generator
if ($LASTEXITCODE -ne 0) {
    Write-Warning "Could not write the artifact stamp; CI's drift check will fail until 'scripts/artifact_stamp.sh stamp generator' runs."
}

# 4. Check if Unity is running and warn/clean cache
$unityProcesses = Get-Process -Name "Unity" -ErrorAction SilentlyContinue
if ($unityProcesses) {
    Write-Host "WARNING: Unity is currently running." -ForegroundColor Yellow
    Write-Host "Unity caches loaded Source Generator DLLs in memory." -ForegroundColor Yellow
    Write-Host "You may need to restart Unity or select the DLL in the Project view and click 'Reimport' to apply updates." -ForegroundColor Yellow
    
    # Try to clear Burst Cache (might fail if locked)
    try {
        if (Test-Path "Library/BurstCache") {
            Remove-Item -Path "Library/BurstCache" -Recurse -Force -ErrorAction SilentlyContinue
            Write-Host "Cleared stale BurstCache items (unlocked ones)." -ForegroundColor Gray
        }
    } catch {
        # Ignore locks
    }
} else {
    Write-Host "Unity is not running. Clearing BurstCache and ScriptAssemblies..." -ForegroundColor Gray
    if (Test-Path "Library/BurstCache") {
        Remove-Item -Path "Library/BurstCache" -Recurse -Force
    }
    if (Test-Path "Library/ScriptAssemblies") {
        Remove-Item -Path "Library/ScriptAssemblies" -Recurse -Force
    }
    Write-Host "Caches cleared successfully!" -ForegroundColor Green
}

Write-Host "Done!" -ForegroundColor Green
