# 对照正式工程入口盘点设计清单。清单中的“待验”不代表窗口已经通过视觉验收。
param([switch]$List)
$ErrorActionPreference='Stop'
Push-Location (Join-Path $PSScriptRoot '..')
try {
    $files=@(git ls-files --cached --others --exclude-standard -- 'src/*.xaml' 'src/*.cs')
    if ($LASTEXITCODE -or !$files.Count) { throw '无法获取正式工程的源文件清单。' }
    $detected=foreach ($file in $files) {
        if ($file -match '\.xaml$' -or
            ($file -notmatch '\.xaml\.cs$' -and
             $file -match '^src/(Desktop|PluginHost|Plugins)/' -and
             (Select-String -Quiet -LiteralPath $file -Encoding utf8 -Pattern `
             'class\s+\w+(?:\([^{}\r\n]*\))?\s*:\s*(?:System\.Windows\.|Wpf\.Ui\.Controls\.)?(?:Window|FluentWindow|Page|UserControl|ContentDialog|WatchEditor|WatchSettingsForm|DirectoryPanel)\b|new\s+(?:System\.Windows\.|Wpf\.Ui\.Controls\.)?(?:Window|FluentWindow|ContentDialog)\b'))) {
            $file
        }
    }
    if ($List) { $detected; return }
    $doc=Get-Content 'docs/architecture/WPF_DESIGN_COVERAGE.md' -Encoding utf8 -Raw
    $listed=@([regex]::Matches($doc,'(?m)^\| [^|\r\n]+ \| [^|\r\n]+ \| `(src/[^|`\r\n]+\.(?:cs|xaml))` \|') | ForEach-Object {$_.Groups[1].Value})
    if (!$listed.Count) { throw '缺少界面清单。' }
    $diff=Compare-Object -ReferenceObject $detected -DifferenceObject $listed -CaseSensitive
    if ($diff) { $diff | Format-Table; throw '请核对新增、移除或重复的界面源文件并更新设计清单。' }
    "PASS WPF scope: $($listed.Count) source files. Visual acceptance is tracked separately."
} finally { Pop-Location }
