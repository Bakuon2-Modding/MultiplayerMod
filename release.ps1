<#
.SYNOPSIS
  PrivateServerMod のタグ作成と GitHub リリースを自動で行う。

.DESCRIPTION
  1. Core.cs の PLUGIN_VERSION から版を読み、タグ名 v<版> を決める
  2. 事前点検 (main ブランチか・未コミットの変更がないか・同じタグ/リリースがないか)
  3. Release 構成でビルド (ゲームフォルダの plugins へはコピーしない)
  4. PrivateServerMod.dll を PrivateServerMod.zip に固める
  5. リリースノートを作る (前のタグからのコミットメッセージ。初回は最新コミットの本文)
  6. 確認のあと、注釈付きタグを作成 → main とタグをプッシュ → gh で GitHub リリースを作成し zip を添付

  版の上げ忘れを防ぐため、同じ版のタグが既にあれば中止する。
  配布の前に Core.cs の PLUGIN_VERSION を上げてコミットしておくこと。

.PARAMETER DryRun
  ビルドと zip 作成、リリースノートの表示までで止める (タグ・プッシュ・リリースはしない)。

.PARAMETER Yes
  確認を省略する。

.PARAMETER NotesFile
  リリースノートを自動生成せず、このファイルの内容を使う (UTF-8)。

.PARAMETER Draft
  下書きとしてリリースを作る (公開はブラウザで行う)。

.PARAMETER Account
  リリースに使う GitHub アカウント (既定: remokasu)。
  gh のログイン (リリース作成) と git のプッシュ (SSH 鍵) の両方がこのアカウントでなければ中止する。

.EXAMPLE
  .\release.ps1 -DryRun
  .\release.ps1
  .\release.ps1 -NotesFile notes.md -Draft
#>
[CmdletBinding()]
param(
    [switch]$DryRun,
    [switch]$Yes,
    [string]$NotesFile,
    [switch]$Draft,
    [string]$Account = 'remokasu'
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$OutputEncoding = [System.Text.Encoding]::UTF8

$ProjectDir  = $PSScriptRoot
$ProjectFile = Join-Path $ProjectDir 'PrivateServerMod.csproj'
$VersionFile = Join-Path $ProjectDir 'Core.cs'
$DllName     = 'PrivateServerMod.dll'
$ZipName     = 'PrivateServerMod.zip'
$Branch      = 'main'
$WorkDir     = Join-Path $ProjectDir 'bin\release_work'

function Write-Step([string]$msg) { Write-Host "==> $msg" -ForegroundColor Cyan }
function Stop-Release([string]$msg) { Write-Host "中止: $msg" -ForegroundColor Red; exit 1 }

# git / gh の実行。失敗したら中止する
function Invoke-Tool {
    param([string]$Exe, [string[]]$Arguments, [switch]$AllowFail)
    # PowerShell 5.1 は外部コマンドの標準エラー出力を例外にするため、この中だけ止めない
    $ErrorActionPreference = 'Continue'
    $out = & $Exe @Arguments 2>&1
    $code = $LASTEXITCODE
    $global:LASTEXITCODE = $code
    if ($code -ne 0 -and -not $AllowFail) {
        Stop-Release ("$Exe $($Arguments -join ' ') が失敗しました (終了コード $code)`n" + ($out | Out-String))
    }
    return ,@($out | ForEach-Object { "$_" })
}

Push-Location $ProjectDir
try {
    foreach ($exe in 'git', 'gh', 'dotnet') {
        if (-not (Get-Command $exe -ErrorAction SilentlyContinue)) { Stop-Release "$exe が見つかりません" }
    }

    # ---- 1. 版 ----
    Write-Step 'version check'
    $coreText = [System.IO.File]::ReadAllText($VersionFile)
    $m = [regex]::Match($coreText, 'PLUGIN_VERSION\s*=\s*"([^"]+)"')
    if (-not $m.Success) { Stop-Release "Core.cs に PLUGIN_VERSION が見つかりません" }
    $Version = $m.Groups[1].Value
    $Tag = "v$Version"
    Write-Host "   版: $Version  タグ: $Tag"

    # GitHub のリポジトリ名 (origin の URL から。SSH の別名ホストにも対応)
    $remoteUrl = (Invoke-Tool git @('remote', 'get-url', 'origin'))[0]
    $rm = [regex]::Match($remoteUrl, '[:/]([^/:]+/[^/]+?)(\.git)?$')
    if (-not $rm.Success) { Stop-Release "origin の URL からリポジトリ名を読めません: $remoteUrl" }
    $Repo = $rm.Groups[1].Value
    Write-Host "   リポジトリ: $Repo"

    # ---- 2. 事前点検 ----
    Write-Step 'accaunt'

    # GitHub アカウントの確認 (gh と git のプッシュで別のログインを使うため両方見る)
    $ghLogin = (Invoke-Tool gh @('api', 'user', '--jq', '.login') -AllowFail)
    if ($LASTEXITCODE -ne 0) { Stop-Release ("gh が GitHub にログインしていません (gh auth login):`n" + ($ghLogin -join "`n")) }
    $ghLogin = ($ghLogin -join '').Trim()
    if ($ghLogin -ne $Account) {
        Stop-Release "gh のログインが $ghLogin です ($Account のはず)。gh auth switch -u $Account で切り替えてください"
    }
    Write-Host "   gh のアカウント: $ghLogin"

    $sm = [regex]::Match($remoteUrl, '^(?:ssh://)?([^@/]+@[^:/]+)[:/]')
    if ($remoteUrl -notmatch '^https?://' -and $sm.Success) {
        # SSH: 鍵がどのアカウントのものかを GitHub に名乗らせる (成功しても終了コードは 1)
        $sshOut = Invoke-Tool ssh @('-T', '-o', 'BatchMode=yes', '-o', 'ConnectTimeout=15', $sm.Groups[1].Value) -AllowFail
        $hm = [regex]::Match(($sshOut -join "`n"), 'Hi ([^!]+)!')
        if (-not $hm.Success) { Stop-Release ("プッシュ用の SSH 鍵でアカウントを確認できません:`n" + ($sshOut -join "`n")) }
        if ($hm.Groups[1].Value -ne $Account) {
            Stop-Release "プッシュに使う SSH 鍵のアカウントが $($hm.Groups[1].Value) です ($Account のはず)。~/.ssh/config を確認してください"
        }
        Write-Host "   プッシュのアカウント: $($hm.Groups[1].Value) (SSH $($sm.Groups[1].Value))"
    } else {
        # HTTPS: git の資格情報は gh 経由とは限らないので確認できない。止めずに知らせる
        Write-Host "   警告: origin が HTTPS のため、プッシュに使うアカウントは確認できません" -ForegroundColor Yellow
    }
    $cur = (Invoke-Tool git @('branch', '--show-current'))[0]
    if ($cur -ne $Branch) { Stop-Release "今のブランチは $cur です ($Branch で実行してください)" }

    $dirty = Invoke-Tool git @('status', '--porcelain')
    if ($dirty.Count -gt 0 -and ($dirty -join '').Trim() -ne '') {
        if ($DryRun) { Write-Host "   警告: 未コミットの変更があります (DryRun なので続けます)" -ForegroundColor Yellow }
        else { Stop-Release ("未コミットの変更があります。コミットしてから実行してください:`n" + ($dirty -join "`n")) }
    }

    Invoke-Tool git @('fetch', '--tags', 'origin') | Out-Null

    $localTag = Invoke-Tool git @('tag', '-l', $Tag)
    if (($localTag -join '').Trim() -ne '') { Stop-Release "タグ $Tag は既にあります (PLUGIN_VERSION の上げ忘れ?)" }

    Invoke-Tool gh @('release', 'view', $Tag, '-R', $Repo) -AllowFail | Out-Null
    if ($LASTEXITCODE -eq 0) { Stop-Release "リリース $Tag は既に GitHub にあります" }

    # リモートの main が手元より進んでいないか (進んでいたらプッシュが拒否される)
    $remoteHead = Invoke-Tool git @('rev-parse', '--verify', '--quiet', "origin/$Branch") -AllowFail
    if ($LASTEXITCODE -eq 0) {
        Invoke-Tool git @('merge-base', '--is-ancestor', "origin/$Branch", 'HEAD') -AllowFail | Out-Null
        if ($LASTEXITCODE -ne 0) { Stop-Release "origin/$Branch に手元にないコミットがあります。先に取り込んでください" }
    }

    # ---- 3. ビルド ----
    Write-Step 'Release 構成でビルドします'
    $buildOut = Invoke-Tool dotnet @('build', $ProjectFile, '-c', 'Release', '-p:SkipPluginsCopy=true', '-nologo', '-v:minimal') -AllowFail
    if ($LASTEXITCODE -ne 0) {
        $buildOut | ForEach-Object { Write-Host "$_" }
        Stop-Release 'ビルドに失敗しました'
    }
    $Dll = Join-Path $ProjectDir "bin\Release\net471\$DllName"
    if (-not (Test-Path $Dll)) { Stop-Release "$Dll ができていません" }
    Write-Host "   $Dll"

    # ---- 4. zip ----
    Write-Step "$ZipName を作ります"
    if (Test-Path $WorkDir) { Remove-Item -LiteralPath $WorkDir -Recurse -Force }
    New-Item -ItemType Directory -Path $WorkDir | Out-Null
    $Zip = Join-Path $WorkDir $ZipName
    Compress-Archive -LiteralPath $Dll -DestinationPath $Zip
    Write-Host "   $Zip"

    # ---- 5. リリースノート ----
    Write-Step 'リリースノートを作ります'
    $NotesPath = Join-Path $WorkDir 'notes.md'
    if ($NotesFile) {
        if (-not (Test-Path $NotesFile)) { Stop-Release "$NotesFile がありません" }
        $notes = [System.IO.File]::ReadAllText((Resolve-Path $NotesFile))
    } else {
        $prevTag = (Invoke-Tool git @('describe', '--tags', '--abbrev=0', 'HEAD') -AllowFail)[0]
        if ($LASTEXITCODE -eq 0 -and $prevTag) {
            $log = Invoke-Tool git @('log', "$prevTag..HEAD", '--no-merges', '--format=- %s')
            $notes = "## 変更点 ($prevTag → $Tag)`n`n" + ($log -join "`n")
        } else {
            # 初回: 最新コミットのメッセージをそのまま使う
            $log = Invoke-Tool git @('log', '-1', '--format=%B')
            $notes = "## 変更点`n`n" + (($log -join "`n").Trim())
        }
        $notes += "`n`n## インストール`n`n``$ZipName`` を解凍し、``$DllName`` をゲームフォルダの ``BepInEx/plugins/`` に配置してください。`n前提 MOD: OfflinePatch`n"
    }
    [System.IO.File]::WriteAllText($NotesPath, $notes, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host '----------------------------------------'
    Write-Host $notes
    Write-Host '----------------------------------------'

    if ($DryRun) {
        Write-Host "DryRun のためここで止めます (タグ・プッシュ・リリースは行っていません)" -ForegroundColor Yellow
        Write-Host "zip: $Zip"
        Write-Host "リリースノート: $NotesPath"
        exit 0
    }

    # ---- 6. タグ・プッシュ・リリース ----
    $head = (Invoke-Tool git @('log', '-1', '--format=%h %s'))[0]
    Write-Host ""
    Write-Host "次の操作を $Account アカウントで行います:" -ForegroundColor Yellow
    Write-Host "  - コミット $head に注釈付きタグ $Tag を作成"
    Write-Host "  - $Branch とタグ $Tag を origin ($Repo) へプッシュ"
    Write-Host ("  - GitHub リリース $Tag を作成し $ZipName を添付" + $(if ($Draft) { ' (下書き)' } else { '' }))
    if (-not $Yes) {
        $ans = Read-Host '実行しますか? (y/N)'
        if ($ans -notmatch '^[yY]') { Write-Host '取りやめました'; exit 0 }
    }

    Write-Step "タグ $Tag を作成"
    Invoke-Tool git @('tag', '-a', $Tag, '-m', "PrivateServerMod $Tag") | Out-Null

    Write-Step 'プッシュ'
    $pushOut = Invoke-Tool git @('push', 'origin', $Branch, $Tag) -AllowFail
    if ($LASTEXITCODE -ne 0) {
        $pushOut | ForEach-Object { Write-Host "$_" }
        Invoke-Tool git @('tag', '-d', $Tag) -AllowFail | Out-Null
        Stop-Release 'プッシュに失敗しました (手元のタグは削除しました)'
    }

    Write-Step 'GitHub リリースを作成'
    $ghArgs = @('release', 'create', $Tag, $Zip, '-R', $Repo, '--title', $Tag, '--notes-file', $NotesPath, '--verify-tag')
    if ($Draft) { $ghArgs += '--draft' }
    $ghOut = Invoke-Tool gh $ghArgs -AllowFail
    if ($LASTEXITCODE -ne 0) {
        $ghOut | ForEach-Object { Write-Host "$_" }
        Stop-Release "リリースの作成に失敗しました。タグ $Tag はプッシュ済みです。直したら次で作り直せます:`n  gh $($ghArgs -join ' ')"
    }
    $ghOut | ForEach-Object { Write-Host "   $_" }
    Write-Host "完了: $Tag" -ForegroundColor Green
}
finally {
    Pop-Location
}
