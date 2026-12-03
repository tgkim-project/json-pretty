<#
.SYNOPSIS
  JsonPretty.exe(자체 포함 단일 파일)를 빌드해 GitHub Releases에 올린다.
  exe는 저장소에 커밋하지 않는다 (publish\ 폴더에만 만들고 Releases에 첨부).

.EXAMPLE
  .\release.ps1 -Version 1.3.0 -Message "다크 테마 개선"
  csproj 버전을 1.3.0으로 바꿔 커밋·push하고, 빌드한 exe를 Releases에 v1.3.0 으로 올린다.

.EXAMPLE
  .\release.ps1 -Version 1.3.0
  -Message 를 빼면 직전 릴리스 이후의 커밋 제목들로 릴리스 노트를 만든다.

.NOTES
  - 기능 변경은 먼저 평소처럼 커밋해 두고 실행한다. 커밋 안 된 변경이 있으면 멈춘다.
  - GitHub CLI(gh)가 필요하다. 처음 한 번 'gh auth login' 으로 로그인해야 한다.
  - 예전 릴리스는 그대로 둔다 (예전 버전도 Releases에서 내려받을 수 있음).
#>
param(
    # 앱 버전(예: 1.3.0). csproj의 <Version>을 바꾸고 "버전 x.y.z" 로 커밋한다. 안 주면 지금 버전 그대로.
    [string]$Version,
    # 릴리스 노트 본문. 안 주면 직전 릴리스 태그 이후 커밋 제목 목록을 쓴다.
    [string]$Message,
    # 빌드·테스트만 하고 커밋·push·릴리스는 하지 않는다
    [switch]$BuildOnly
)

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$exeName = 'JsonPretty.exe'
$csproj = Join-Path $PSScriptRoot 'src\JsonPretty.App\JsonPretty.App.csproj'
$publishDir = Join-Path $PSScriptRoot 'publish'
$utf8 = New-Object Text.UTF8Encoding $false

function Invoke-Git {
    # git은 줄바꿈 경고 등을 stderr로 내보내는데, PowerShell 5.1은 이를 오류로 취급할 수 있다.
    # 결과(stdout)만 돌려주고 stderr는 화면에만 보여 준 뒤, 성공 여부는 종료 코드로 판단한다.
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $out = & git @args 2>&1 | ForEach-Object {
            if ($_ -is [System.Management.Automation.ErrorRecord]) {
                $text = $_.ToString()
                if ($text -notmatch 'LF will be replaced') { Write-Host $text -ForegroundColor DarkGray }
            }
            else { $_ }
        }
        $code = $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $prev }
    if ($code -ne 0) { throw "git $($args -join ' ') 실패" }
    return $out
}

function Test-Gh {
    # gh를 실행해 성공 여부만 돌려준다. PowerShell 5.1은 stderr 출력을 오류로 바꿔
    # $ErrorActionPreference='Stop' 에서 멈추므로, 잠시 Continue로 두고 종료 코드로 판단한다.
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & gh @args *> $null; return ($LASTEXITCODE -eq 0) }
    finally { $ErrorActionPreference = $prev }
}

# 0) 사전 확인
if (Invoke-Git status --porcelain) { throw '커밋하지 않은 변경이 있습니다. 먼저 커밋하거나 정리하세요.' }
$branch = (Invoke-Git rev-parse --abbrev-ref HEAD).Trim()

if (-not $BuildOnly) {
    if (-not (Get-Command gh -ErrorAction SilentlyContinue)) { throw 'GitHub CLI(gh)가 없습니다. winget install GitHub.cli 후 gh auth login 하세요.' }
    if (-not (Test-Gh auth status)) { throw 'gh 로그인이 필요합니다. gh auth login 을 먼저 실행하세요.' }
    $originUrl = (Invoke-Git remote get-url origin).Trim()
    if ($originUrl -notmatch 'github\.com[:/](?<repo>[^/]+/[^/]+?)(\.git)?$') { throw "origin이 GitHub 저장소가 아닙니다: $originUrl" }
    $repo = $Matches['repo']
}

# 1) 버전
$projXml = [IO.File]::ReadAllText($csproj)
if ($Version) {
    if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "버전 형식은 1.2.3 이어야 합니다: $Version" }
    $projXml = [regex]::Replace($projXml, '<Version>[^<]*</Version>', "<Version>$Version</Version>")
}
$appVersion = [regex]::Match($projXml, '<Version>([^<]*)</Version>').Groups[1].Value
if (-not $appVersion) { throw 'csproj에서 <Version>을 찾지 못했습니다.' }
$tag = "v$appVersion"
Write-Host "버전: $appVersion"

if (-not $BuildOnly) {
    if (Test-Gh release view $tag --repo $repo) { throw "릴리스 $tag 가 이미 있습니다. -Version 으로 새 버전을 지정하세요." }
}
if ($Version) { [IO.File]::WriteAllText($csproj, $projXml, $utf8) }

try {
    # 2) 테스트
    dotnet test --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw '테스트 실패: 배포를 중단합니다.' }

    # 3) 자체 포함 단일 exe 만들기 (.NET 설치 없이 실행, 압축)
    if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
    dotnet publish src/JsonPretty.App -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o $publishDir --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'publish 실패' }
}
catch {
    # 실패하면 바꾼 버전을 되돌린다
    if ($Version) { Invoke-Git checkout -- $csproj | Out-Null }
    throw
}
$exePath = Join-Path $publishDir $exeName
Write-Host ("{0} 생성: {1:N1} MB  ({2})" -f $exeName, ((Get-Item $exePath).Length / 1MB), $exePath)

if ($BuildOnly) { return }

# 4) 버전 커밋 → push
if (Invoke-Git status --porcelain) {
    Invoke-Git add -- $csproj | Out-Null
    Invoke-Git commit -q -m "버전 $appVersion" | Out-Null
}
Invoke-Git push origin $branch
$target = (Invoke-Git rev-parse HEAD).Trim()

# 5) 릴리스 노트
if (-not $Message) {
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { $prevTag = (& gh release list --repo $repo --limit 1 --exclude-drafts --json tagName --jq '.[0].tagName' 2>$null) }
    finally { $ErrorActionPreference = $prev }
    Invoke-Git fetch -q --tags origin | Out-Null
    $range = if ($prevTag) { "$($prevTag.Trim())..HEAD" } else { 'HEAD' }
    $subjects = @(Invoke-Git log $range --no-merges --format=%s) | Where-Object { $_ -notmatch '^버전 \d' }
    $Message = if ($subjects) { ($subjects | ForEach-Object { "- $_" }) -join "`n" } else { "JSON Pretty $tag" }
}
$notes = [IO.Path]::GetTempFileName()
$body = "$Message`n`n---`n**JsonPretty.exe** 를 내려받아 바로 실행하세요. Windows x64, .NET 설치 필요 없음 (자체 포함 단일 파일)."
[IO.File]::WriteAllText($notes, $body, $utf8)

# 6) GitHub Release 만들기 (태그는 방금 push한 커밋에 붙는다)
$prev = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
try {
    & gh release create $tag $exePath --repo $repo --target $target --title "JSON Pretty $tag" --notes-file $notes --latest
    $code = $LASTEXITCODE
}
finally {
    $ErrorActionPreference = $prev
    Remove-Item $notes
}
if ($code -ne 0) { throw 'GitHub Release 생성 실패' }
Write-Host "GitHub Release: https://github.com/$repo/releases/tag/$tag"
