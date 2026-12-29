# Đóng gói NDV Remote thành một file exe chạy được ngay, không cần cài .NET.
# Nếu app đang mở từ dist/ thì file bị khóa: thêm -Output <thư mục khác>.
param([string]$Output = "$PSScriptRoot/dist")
$ErrorActionPreference = 'Stop'
dotnet publish "$PSScriptRoot/src/NdvRemote" -c Release -r win-x64 --self-contained true -o $Output `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none
if ($LASTEXITCODE -ne 0) { throw 'Đóng gói thất bại.' }
Get-Item "$Output/NdvRemote.exe" | Select-Object FullName, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } }
