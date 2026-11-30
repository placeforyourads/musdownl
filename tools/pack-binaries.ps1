# Собирает musdownl\Resources\Binaries.zip: yt-dlp и ffmpeg (из текущего архива)
# плюс управляемые библиотеки из packages в папку libs/.
#
# Запуск из корня репозитория:
#     pwsh -File tools\pack-binaries.ps1
#
# Управляемые DLL попадают в libs/ и распаковываются приложением в папку lib
# рядом с exe при первом запуске (см. EmbeddedBinaries.EnsureLibraries).
# Пересобирать архив нужно после обновления версий пакетов в packages.config.

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$repo = Split-Path -Parent $PSScriptRoot
$archivePath = Join-Path $repo 'musdownl\Resources\Binaries.zip'
$packages = Join-Path $repo 'packages'

if (-not (Test-Path $archivePath)) {
    throw "Не найден $archivePath — соберите его с yt-dlp.exe и ffmpeg.exe."
}

# Сборка -> папка внутри пакета. Совпадает с HintPath в musdownl.csproj.
$libraries = [ordered]@{
    'Microsoft.Bcl.AsyncInterfaces.9.0.8' = 'lib\net462'
    'Newtonsoft.Json.13.0.3'              = 'lib\net45'
    'SoundCloudExplode.1.6.7'             = 'lib\netstandard2.0'
    'System.Buffers.4.5.1'                = 'lib\net461'
    'System.IO.Pipelines.9.0.8'           = 'lib\net462'
    'System.Memory.4.5.5'                 = 'lib\net461'
    'System.Numerics.Vectors.4.5.0'       = 'lib\net46'
    'System.Runtime.CompilerServices.Unsafe.6.1.2' = 'lib\net462'
    'System.Text.Encodings.Web.9.0.8'     = 'lib\net462'
    'System.Text.Json.9.0.8'              = 'lib\net462'
    'System.Threading.Tasks.Extensions.4.6.3' = 'lib\net462'
    'System.ValueTuple.4.5.0'             = 'lib\net47'
    'TagLibSharp.2.3.0'                   = 'lib\net462'
    'YoutubeDLSharp.1.2.0'                = 'lib\net45'
}

# Проверяем, что все DLL на месте, до изменения архива.
$sources = @{}
foreach ($package in $libraries.Keys) {
    $packageDir = Join-Path $packages $package
    if (-not (Test-Path $packageDir)) {
        throw "Нет пакета $package. Выполните nuget restore."
    }

    foreach ($dll in Get-ChildItem (Join-Path $packageDir $libraries[$package]) -Filter *.dll) {
        $sources[$dll.Name] = $dll.FullName
    }
}

if ($sources.Count -ne $libraries.Count) {
    throw "Ожидалось $($libraries.Count) DLL, найдено $($sources.Count)."
}

$tempZip = $archivePath + '.new'

$zip = [System.IO.Compression.ZipFile]::Open($archivePath, [System.IO.Compression.ZipArchiveMode]::Read)
try {
    $out = [System.IO.Compression.ZipFile]::Open($tempZip, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        # 1. Переносим всё, что уже было в архиве, кроме старой папки libs/.
        foreach ($entry in $zip.Entries) {
            if ($entry.FullName.StartsWith('libs/', [System.StringComparison]::OrdinalIgnoreCase)) {
                continue
            }
            if ([string]::IsNullOrEmpty($entry.Name)) {
                continue
            }

            $copy = $out.CreateEntry($entry.FullName, [System.IO.Compression.CompressionLevel]::Optimal)
            $copy.LastWriteTime = $entry.LastWriteTime
            $input = $entry.Open()
            try {
                $output = $copy.Open()
                try { $input.CopyTo($output) } finally { $output.Dispose() }
            } finally {
                $input.Dispose()
            }
        }

        # 2. Добавляем библиотеки в libs/.
        foreach ($name in $sources.Keys) {
            $copy = $out.CreateEntry("libs/$name", [System.IO.Compression.CompressionLevel]::Optimal)
            $copy.LastWriteTime = (Get-Item $sources[$name]).LastWriteTime
            $output = $copy.Open()
            try {
                $input = [System.IO.File]::OpenRead($sources[$name])
                try { $input.CopyTo($output) } finally { $input.Dispose() }
            } finally {
                $output.Dispose()
            }
        }
    } finally {
        $out.Dispose()
    }
} finally {
    $zip.Dispose()
}

Move-Item $tempZip $archivePath -Force

$result = [System.IO.Compression.ZipFile]::OpenRead($archivePath)
try {
    $result.Entries | Select-Object FullName, Length | Format-Table -AutoSize
} finally {
    $result.Dispose()
}

Write-Host "Готово: $archivePath"
