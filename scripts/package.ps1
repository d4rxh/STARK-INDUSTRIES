# Makes dist\release\JARVIS-Setup-<version>.exe: the whole program in one file, for PCs without .NET.
# The large models are not inside; JARVIS downloads them itself if the user wants them. Needs the .NET 10 SDK.
$ErrorActionPreference = 'Stop'; $root = Split-Path $PSScriptRoot; $stage = Join-Path $root 'dist\stage'; $out = Join-Path $root 'dist\release'; $version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version
if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }; New-Item -ItemType Directory -Force $stage, $out | Out-Null
# The settings window comes last: its WindowsBase.dll is the complete one, and the others get by with it.
foreach ($p in 'Jarvis.Service', 'Jarvis.Cli', 'Jarvis.Spatial', 'Jarvis.Control') {
    dotnet publish (Join-Path $root "src\$p") -c Release -r win-x64 --self-contained true -v q --nologo --disable-build-servers -p:UseSharedCompilation=false -m:1 -p:DebugType=none -p:GenerateDocumentationFile=false -o (Join-Path $stage 'app')
    if ($LASTEXITCODE) { throw "Publishing $p failed." }
}

# Beside the program: fonts, sounds, voice bridge script, optional small voice models, and guides.
New-Item -ItemType Directory -Force (Join-Path $stage 'assets'), (Join-Path $stage 'docs'), (Join-Path $stage 'models\audio'), (Join-Path $stage 'scripts') | Out-Null
Copy-Item (Join-Path $root 'assets\cues.json'), (Join-Path $root 'assets\jarvis.ico') (Join-Path $stage 'assets')
Copy-Item -Recurse (Join-Path $root 'assets\fonts') (Join-Path $stage 'assets')
New-Item -ItemType Directory -Force (Join-Path $stage 'assets\sounds') | Out-Null
Copy-Item -Recurse (Join-Path $root 'assets\sounds\v2') (Join-Path $stage 'assets\sounds')
if (Test-Path (Join-Path $root 'scripts\voice_bridge.py')) { Copy-Item (Join-Path $root 'scripts\voice_bridge.py') (Join-Path $stage 'scripts') }

$small = Join-Path $root 'models\audio'; $kws = 'sherpa-onnx-kws-zipformer-gigaspeech-3.3M-2024-01-01'
if (Test-Path (Join-Path $small 'silero_vad.onnx')) {
    Copy-Item (Join-Path $small 'silero_vad.onnx') (Join-Path $stage 'models\audio')
    if (Test-Path (Join-Path $small 'gtcrn_simple.onnx')) { Copy-Item (Join-Path $small 'gtcrn_simple.onnx') (Join-Path $stage 'models\audio') }
    if (Test-Path (Join-Path $small $kws)) {
        New-Item -ItemType Directory -Force (Join-Path $stage "models\audio\$kws") | Out-Null
        $speech = Get-Content (Join-Path $root 'src\Jarvis.Service\Voice\Speech.cs') -Raw
        foreach ($f in ([regex]::Matches($speech, 'Where\.Kws\("([^"]+)"\)') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)) {
            $srcKws = Join-Path $small "$kws\$f"
            if (Test-Path $srcKws) { Copy-Item $srcKws (Join-Path $stage "models\audio\$kws") }
        }
    }
}
foreach ($f in 'INTEGRATIONS.md', 'SECURITY.md', 'THIRD_PARTY_LICENSES.md') { Copy-Item (Join-Path $root "docs\$f") (Join-Path $stage 'docs') }
Copy-Item (Join-Path $root 'LICENSE'), (Join-Path $root 'NOTICE.md') $stage
Copy-Item -Recurse (Join-Path $root 'extension'), (Join-Path $root 'cloud') $stage

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'; $src = Join-Path $root 'src\Jarvis.Setup\Setup.cs'; $icon = Join-Path $root 'assets\jarvis.ico'; $manifest = Join-Path $root 'src\Jarvis.Setup\app.manifest'
$refs = '/r:System.IO.Compression.dll', '/r:System.IO.Compression.FileSystem.dll', '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', '/r:System.Core.dll'
& $csc /nologo /target:winexe /optimize+ /platform:x64 "/win32icon:$icon" "/win32manifest:$manifest" $refs "/out:$(Join-Path $stage 'Uninstall.exe')" $src; if ($LASTEXITCODE) { throw 'Building the uninstaller failed.' }
$zip = Join-Path $root 'dist\payload.zip'; if (Test-Path $zip) { Remove-Item $zip }; Add-Type -AssemblyName System.IO.Compression.FileSystem; [IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, 'Optimal', $false)
$exe = Join-Path $out "JARVIS-Setup-$version.exe"; & $csc /nologo /target:winexe /optimize+ /platform:x64 "/win32icon:$icon" "/win32manifest:$manifest" $refs "/resource:$zip,payload.zip" "/out:$exe" $src; if ($LASTEXITCODE) { throw 'Building the installer failed.' }; Remove-Item $zip
"{0}  {1:0} MB, installed {2:0} MB" -f $exe, ((Get-Item $exe).Length / 1MB), ((Get-ChildItem -Recurse $stage | Measure-Object Length -Sum).Sum / 1MB)
