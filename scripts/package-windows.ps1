[CmdletBinding()]
param(
  [switch]$Clean,
  [switch]$Updater
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$repo = Split-Path -Parent $PSScriptRoot
Push-Location $repo
try {
  [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new()

  # Load the full MSVC/Windows SDK environment so Rust can resolve link.exe,
  # INCLUDE, LIB, and the SDK libraries when the script is launched from a
  # regular PowerShell window.
  $vsDevCmdCandidates = @()
  $vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
  if (Test-Path -LiteralPath $vswhere) {
    $vsInstallPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath |
      Select-Object -First 1
    if ($vsInstallPath) {
      $vsDevCmdCandidates += Join-Path $vsInstallPath "Common7\Tools\VsDevCmd.bat"
    }
  }
  $vsDevCmdCandidates += @(
    (Join-Path ${env:ProgramFiles} "Microsoft Visual Studio\2022\BuildTools\Common7\Tools\VsDevCmd.bat"),
    (Join-Path ${env:ProgramFiles} "Microsoft Visual Studio\2022\Enterprise\Common7\Tools\VsDevCmd.bat"),
    (Join-Path ${env:ProgramFiles} "Microsoft Visual Studio\2022\Professional\Common7\Tools\VsDevCmd.bat"),
    (Join-Path ${env:ProgramFiles} "Microsoft Visual Studio\2022\Community\Common7\Tools\VsDevCmd.bat"),
    "D:\1_Application\5_Coding\VisualStudio\BuildTools\Common7\Tools\VsDevCmd.bat"
  )
  $vsDevCmd = $vsDevCmdCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
  if (-not $vsDevCmd) {
    throw "未找到 Visual Studio Build Tools 的 VsDevCmd.bat，无法加载 MSVC 编译环境。"
  }
  $vsEnvironment = & cmd.exe /d /s /c "`"$vsDevCmd`" -arch=x64 -host_arch=x64 >nul && set"
  foreach ($line in $vsEnvironment) {
    if ($line -match '^([^=]+)=(.*)$') {
      Set-Item -Path ("Env:{0}" -f $Matches[1]) -Value $Matches[2]
    }
  }
  $resolvedLinker = (Get-Command link.exe -ErrorAction SilentlyContinue).Source
  if (-not $resolvedLinker -or $resolvedLinker -match "\\Git\\.*usr\\bin") {
    throw "MSVC link.exe 未加载，当前解析到：$resolvedLinker"
  }
  Write-Host "       MSVC 链接器：$resolvedLinker" -ForegroundColor DarkGray

  $stepTotal = if ($Clean) { 8 } else { 6 }
  $stepIndex = 0

  function Invoke-PackageStep {
    param(
      [Parameter(Mandatory = $true)][string]$Name,
      [Parameter(Mandatory = $true)][scriptblock]$Action
    )

    $script:stepIndex++
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    Write-Host ""
    Write-Host ("[{0}/{1}] {2}" -f $script:stepIndex, $stepTotal, $Name) -ForegroundColor Cyan
    Write-Host ("       开始时间：{0}" -f (Get-Date -Format "HH:mm:ss")) -ForegroundColor DarkGray
    & $Action
    if ($LASTEXITCODE -ne 0) {
      throw "步骤失败（退出码 $LASTEXITCODE）：$Name"
    }
    $watch.Stop()
    Write-Host ("       完成，用时 {0:mm\:ss\.fff}" -f $watch.Elapsed) -ForegroundColor Green
  }

  Write-Host "===============================================" -ForegroundColor DarkCyan
  Write-Host "  桌上英雄联盟 · Windows 单文件打包" -ForegroundColor White
  Write-Host "  输出目录：$repo\dist\windows" -ForegroundColor DarkGray
  if ($Clean) {
    Write-Host "  构建模式：全量构建（清理 lol-desktop 编译缓存）" -ForegroundColor Yellow
  } else {
    Write-Host "  构建模式：增量构建（保留 Rust 中间产物；使用 -Clean 可清理）" -ForegroundColor DarkGray
  }
  Write-Host "===============================================" -ForegroundColor DarkCyan

  Invoke-PackageStep "安装并锁定前端依赖" { pnpm install --frozen-lockfile }
  if ($Clean) {
    Invoke-PackageStep "清理旧 Windows 产物与前端中间目录" {
      $output = Join-Path $repo "dist/windows"
      $runExe = Join-Path $output "桌上英雄联盟.exe"
      if (Test-Path $runExe) {
        $resolvedRunExe = (Resolve-Path -LiteralPath $runExe).Path
        $runningApps = Get-Process -Name ([System.IO.Path]::GetFileNameWithoutExtension($runExe)) -ErrorAction SilentlyContinue |
          Where-Object { $_.Path -and $_.Path.Equals($resolvedRunExe, [System.StringComparison]::OrdinalIgnoreCase) }
        if ($runningApps) {
          $processIds = ($runningApps.Id | Sort-Object -Unique) -join ", "
          throw "无法清理 $runExe：该程序仍在运行（PID：$processIds）。请先关闭桌上英雄联盟，再重新执行 -Clean。"
        }
      }
      if (Test-Path $output) {
        try {
          Remove-Item -LiteralPath $output -Recurse -Force -ErrorAction Stop
        } catch {
          throw "无法清理 $output：$($_.Exception.Message) 请确认其中的程序和文件均未被占用。"
        }
      }
      New-Item -ItemType Directory -Force -Path $output | Out-Null
      Get-ChildItem -LiteralPath (Join-Path $repo "dist") -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -in @(".exe", ".msi", ".msix") } |
        Remove-Item -Force
      Remove-Item -LiteralPath (Join-Path $repo "dist/web") -Recurse -Force -ErrorAction SilentlyContinue
      Remove-Item -LiteralPath (Join-Path $repo "dist/generated-icons") -Recurse -Force -ErrorAction SilentlyContinue
      Remove-Item -LiteralPath (Join-Path $repo "node_modules/.vite") -Recurse -Force -ErrorAction SilentlyContinue
      Remove-Item -LiteralPath (Join-Path $repo "target/generated-icons") -Recurse -Force -ErrorAction SilentlyContinue
      Remove-Item -LiteralPath (Join-Path $repo "target/icon-probe") -Recurse -Force -ErrorAction SilentlyContinue
      Remove-Item -LiteralPath (Join-Path $repo "target/release/bundle") -Recurse -Force -ErrorAction SilentlyContinue
    }
    Invoke-PackageStep "清理 Rust 工作区编译缓存" { cargo clean }
  }
  Invoke-PackageStep "从 lol-mark.png 生成桌面与安装包图标" {
    $generatedIconDir = Join-Path $repo "target/generated-icons"
    New-Item -ItemType Directory -Force -Path $generatedIconDir | Out-Null
    pnpm tauri icon .\public\lol-mark.png --output $generatedIconDir
    Get-ChildItem -LiteralPath $generatedIconDir -File | ForEach-Object {
      Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $repo "src-tauri/icons/$($_.Name)") -Force
    }
  }
  Invoke-PackageStep "构建前端、编译 Rust / Tauri 并生成 NSIS 安装包" {
    $tauriArgs = @("tauri", "build", "--bundles", "nsis")
    # if ($Updater) {
    #   if (-not $env:TAURI_SIGNING_PRIVATE_KEY) {
    #     throw "启用 updater 产物时必须提供 TAURI_SIGNING_PRIVATE_KEY。"
    #   }
    #   # Keep the checked-in config usable for local builds; release CI merges
    #   # this small override to turn on signed updater artifacts.
    #   # $tauriArgs += @("--config", '{"bundle":{"createUpdaterArtifacts":true}}')
    #   $tauriArgs += @("--config", '{\"bundle\":{\"createUpdaterArtifacts\":true}}')
    # }
    if ($Updater) {
      # 如果存在私钥则启用更新产物，否则仅生成安装包（跳过签名）  这个只是本地好用 生产还是要配置的
      if ($env:TAURI_SIGNING_PRIVATE_KEY) {
        $tauriArgs += @("--config", '{\"bundle\":{\"createUpdaterArtifacts\":true}}')
        Write-Host "       Updater 模式：已启用（使用环境变量中的私钥）" -ForegroundColor Green
      } else {
        Write-Host "       Updater 模式：未找到私钥，仅生成标准安装包（跳过签名）" -ForegroundColor Yellow
        # 不添加 --config 参数，保持默认行为
      }
    }
    & pnpm @tauriArgs
  }

  $binary = Join-Path $repo "target/release/lol-desktop.exe"
  $output = Join-Path $repo "dist/windows"
  $appVersion = (Get-Content (Join-Path $repo "src-tauri/tauri.conf.json") -Raw | ConvertFrom-Json).version
  Invoke-PackageStep "整理可直接运行的 EXE 与安装包" {
    New-Item -ItemType Directory -Force -Path $output | Out-Null
    if (-not (Test-Path $binary)) {
      throw "未找到 release 可执行文件：$binary"
    }
    Get-ChildItem -LiteralPath $output -File -ErrorAction SilentlyContinue | Remove-Item -Force
    Copy-Item $binary (Join-Path $output "桌上英雄联盟.exe") -Force
    $installers = Get-ChildItem (Join-Path $repo "target/release/bundle/nsis") -Filter "*_${appVersion}_*.exe" -ErrorAction SilentlyContinue
    if (-not $installers) { throw "未找到版本 $appVersion 的 NSIS 安装包，拒绝复制旧版本产物。" }
    foreach ($installer in $installers) {
      Copy-Item $installer.FullName $output -Force
    }
    if ($Updater) {
      # 复制 .sig 签名文件（如果有）
      $sigFiles = Get-ChildItem (Join-Path $repo "target/release/bundle/nsis") -Filter "*.sig" -ErrorAction SilentlyContinue
      foreach ($sig in $sigFiles) {
        Copy-Item $sig.FullName $output -Force
      }
      
      # 尝试复制 .nsis.zip（如果存在的话），但不再强制要求
      $updaterBundles = Get-ChildItem (Join-Path $repo "target/release/bundle/nsis") -Filter "*.nsis.zip" -ErrorAction SilentlyContinue
      if ($updaterBundles) {
        foreach ($bundle in $updaterBundles) {
          Copy-Item $bundle.FullName $output -Force
        }
      } else {
        Write-Host "       警告：未找到 .nsis.zip，可能 Tauri 未生成该文件（仅复制 .sig）" -ForegroundColor Yellow
      }
    }

    $count = (Get-ChildItem $output -File -ErrorAction SilentlyContinue | Measure-Object).Count
    Write-Host "       已整理 $count 个文件" -ForegroundColor DarkGray
  }

  Invoke-PackageStep "检查单文件 WebView2 依赖" {
    if (-not (Test-Path $binary)) {
      throw "无法检查，缺少：$binary"
    }
    $bytes = [System.IO.File]::ReadAllBytes($binary)
    $ascii = [System.Text.Encoding]::ASCII.GetString($bytes)
    if ($ascii.Contains("WebView2Loader.dll")) {
      Write-Warning "exe 引用了外部 WebView2Loader.dll；请确认使用 MSVC 工具链。"
    } else {
      Write-Host "       OK：WebView2Loader 已静态链接，无外部 DLL 依赖。" -ForegroundColor Green
    }
  }

  Invoke-PackageStep "核对最终产物路径" {
    $runExe = Join-Path $output "桌上英雄联盟.exe"
    if (-not (Test-Path $runExe)) { throw "缺少可直接运行的 EXE：$runExe" }
    $staleInstallers = Get-ChildItem -LiteralPath $output -File -ErrorAction SilentlyContinue |
      Where-Object { $_.Name -match "_(\d+\.\d+\.\d+)_" -and $Matches[1] -ne $appVersion }
    if ($staleInstallers) {
      throw "输出目录仍包含非当前版本安装包：$($staleInstallers.Name -join '、')"
    }
    $productVersion = (Get-Item -LiteralPath $runExe).VersionInfo.ProductVersion
    if ($productVersion -and -not $productVersion.StartsWith($appVersion)) {
      throw "EXE 产品版本为 $productVersion，与配置版本 $appVersion 不一致。"
    }
    Write-Host "       版本：$appVersion" -ForegroundColor DarkGray
    Write-Host "       可直接测试：$runExe" -ForegroundColor White
    Get-ChildItem $output -File | ForEach-Object {
      Write-Host ("       {0,-28} {1,8:N1} KB" -f $_.Name, ($_.Length / 1KB)) -ForegroundColor DarkGray
    }
  }

  Write-Host ""
  Write-Host "打包完成。可直接运行的单文件 EXE 已放在：" -ForegroundColor Green
  Write-Host ("  {0}" -f (Join-Path $output "桌上英雄联盟.exe")) -ForegroundColor White
} finally {
  Pop-Location
}
