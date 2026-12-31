param([string]$RepositoryRoot = (Split-Path -Parent $PSScriptRoot))
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'Verify-ProjectGraph.ps1') -RepositoryRoot $RepositoryRoot
# 用编译项目和源码验证依赖方向；只检查业务源码，忽略构建缓存。
function Assert-Boundary([bool]$Condition, [string]$Message) { if (-not $Condition) { throw $Message } }
$domain = Join-Path $RepositoryRoot 'src/Core/CRS.Domain'
$app = Join-Path $RepositoryRoot 'src/Core/CRS.Application'
$infra = Join-Path $RepositoryRoot 'src/Core/CRS.Infrastructure'
$wpf = Join-Path $RepositoryRoot 'src/Desktop/CRS.Desktop.Wpf'
$security = Join-Path $RepositoryRoot 'src/Shared/CRS.Security'
[xml]$securityProject=Get-Content -Raw (Join-Path $security 'CRS.Security.csproj')
Assert-Boundary ($securityProject.SelectNodes('//ProjectReference').Count -eq 0) 'Security 不得引用其他生产项目。'
foreach($file in Get-ChildItem $security -Filter '*.cs' -Recurse | Where-Object FullName -NotMatch '[\\/](bin|obj)[\\/]') {
    $source=Get-Content -Raw $file.FullName
    Assert-Boundary (-not ($source -match 'CRS\.(Domain|Application|Infrastructure|Desktop)|Microsoft\.Data\.Sqlite|Dapper|System\.IO|\b(File|Directory|FileStream)\b')) "Security 出现业务、持久化或文件依赖：$($file.Name)"
}
[xml]$domainProject = Get-Content -Raw (Join-Path $domain 'CRS.Domain.csproj')
Assert-Boundary ($domainProject.SelectNodes('//ProjectReference | //PackageReference').Count -eq 0) 'Domain 不得引用外层或 UI 包。'
[xml]$appProject = Get-Content -Raw (Join-Path $app 'CRS.Application.csproj')
$appReferences = @($appProject.SelectNodes('//ProjectReference'))
$financialProject='../../Shared/CRS.FinancialData.Contracts/CRS.FinancialData.Contracts.csproj'
$maintenanceProject='../../Shared/CRS.Maintenance.Contracts/CRS.Maintenance.Contracts.csproj'
Assert-Boundary ($appReferences.Count -eq 3 -and @($appReferences | Where-Object {
    $_.Include -notin '../CRS.Domain/CRS.Domain.csproj','../../Shared/CRS.Common/CRS.Common.csproj',$maintenanceProject
}).Count -eq 0) 'Application 只能引用 Domain、Common、维护与金融数据契约。'
[xml]$infraProject = Get-Content -Raw (Join-Path $infra 'CRS.Infrastructure.csproj')
foreach ($reference in $infraProject.SelectNodes('//ProjectReference')) {
    Assert-Boundary ($reference.Include -match 'CRS\.(Domain|Application|Security|Documents|ExchangeRates|Storage\.Native)/CRS\.\1\.csproj$') 'Infrastructure 出现未登记依赖。'
}
foreach ($root in @($domain,$app)) {
    foreach ($file in Get-ChildItem $root -Filter '*.cs' -Recurse | Where-Object FullName -NotMatch '[\\/](bin|obj)[\\/]') {
        $source = Get-Content -Raw -LiteralPath $file.FullName
        Assert-Boundary (-not ($source -match '(?m)^\s*using\s+(?:CRS\.Infrastructure|CRS\.Desktop|NPOI|Dapper|Serilog|Wpf\.Ui|LiveChartsCore|System\.Windows)\b')) "业务层反向依赖实现：$($file.Name)"
    }
}
foreach ($entry in @(@($wpf,'Views'),@($wpf,'ViewModels'),@($wpf,'Controls'))) {
    foreach ($file in Get-ChildItem (Join-Path $entry[0] $entry[1]) -Filter '*.cs' -Recurse) {
        $source = Get-Content -Raw -LiteralPath $file.FullName
        Assert-Boundary (-not ($source -match '(?m)^\s*using\s+(?:CRS\.Infrastructure|NPOI|Dapper|Serilog|Microsoft\.Data\.Sqlite|System\.Net\.Http)\b')) "前台越过用例边界：$($file.Name)"
        Assert-Boundary ($source -notmatch '\bAccountReports\s*\.|\b(FlexException|FlexFailure)\b') "前台直接依赖券商报表实现：$($file.Name)"
        Assert-Boundary (-not ($source -match '\bIDesktopOperations\b|\bICalculationRepository\b|\bFifoEngine\b|\bTaxEngine\b|File\.(Read|Write)')) "前台出现后台职责：$($file.Name)"
        Assert-Boundary (-not ($source -match '\b(PerformanceCalculator|PerformanceCostCalculator|PerformanceCurveCalculator|XirrSolver)\s*\.')) "前台直接运行绩效算法：$($file.Name)"
    }
}

# Worker 更新边界：ViewModel 只呈现状态和命令，网络、安装与临时包统一由服务层负责。
$workerUpdateViewModel = Get-Content -Raw (Join-Path $wpf 'ViewModels/TaskCenter/BackgroundServiceViewModel.Updates.cs')
Assert-Boundary (-not ($workerUpdateViewModel -match 'System\.Net|HttpClient|HttpRequestException|HttpStatusCode|WorkerGitHubReleases|WorkerReleaseInstaller|Path\.GetTempPath|File\.(Create|Delete)')) 'Worker 更新 ViewModel 不得直接访问网络、安装器或临时安装包。'
$workerUpdateService = Get-Content -Raw (Join-Path $wpf 'Services/WorkerUpdateService.cs')
Assert-Boundary ($workerUpdateService -match 'WorkerGitHubReleases' -and $workerUpdateService -match 'WorkerReleaseInstaller' -and
    $workerUpdateService -match 'Path\.GetTempPath' -and $workerUpdateService -match 'File\.Delete') 'Worker 更新检查、安装协调和临时包生命周期必须归属 WorkerUpdateService。'
[xml]$packages = Get-Content -Raw (Join-Path $RepositoryRoot 'Directory.Packages.props')
Assert-Boundary ($null -eq $packages.SelectSingleNode("//PackageVersion[@Include='AntdUI']")) '存在已移除前台的 AntdUI 依赖。'
$ui = $packages.SelectSingleNode("//PackageVersion[@Include='WPF-UI']")
Assert-Boundary ($ui.Version -match '^4\.3\.\d+$') 'WPF UI 必须使用 4.3.x。'
foreach ($package in @('CommunityToolkit.Mvvm','DataGridExtensions','LiveChartsCore.SkiaSharpView.WPF')) {
    Assert-Boundary ($null -ne $packages.SelectSingleNode("//PackageVersion[@Include='$package']")) "缺少指定包：$package"
}
foreach ($projectFile in Get-ChildItem (Join-Path $RepositoryRoot 'src'),(Join-Path $RepositoryRoot 'tests') -Filter '*.csproj' -Recurse | Where-Object FullName -NotMatch '[\\/](bin|obj)[\\/]') {
    [xml]$project = Get-Content -Raw -LiteralPath $projectFile.FullName
    foreach ($reference in $project.SelectNodes('//ProjectReference')) {
        $target = [IO.Path]::GetFullPath((Join-Path $projectFile.DirectoryName $reference.Include))
        Assert-Boundary (Test-Path -LiteralPath $target -PathType Leaf) "项目引用失效：$($projectFile.Name) -> $target"
    }
    Assert-Boundary ($project.SelectNodes('//PackageReference[@Version]').Count -eq 0) "包版本未集中管理：$($projectFile.Name)"
}
foreach ($name in @('Dashboard','Import','Trades','Fifo','ExchangeRates','TaxCalculation','Reconciliation','Reports','History','Performance')) {
    Assert-Boundary (Test-Path (Join-Path $wpf "Views/Pages/${name}Page.xaml")) "缺少页面：$name"
}
Assert-Boundary (-not (Test-Path (Join-Path $RepositoryRoot 'CRS.Python'))) 'Python 版本仍存在。'
Assert-Boundary (Test-Path (Join-Path $RepositoryRoot 'CRS.sln')) '缺少统一解决方案。'
$solution = Get-Content -Raw (Join-Path $RepositoryRoot 'CRS.sln')
Assert-Boundary (-not (Test-Path (Join-Path $RepositoryRoot 'src/CRS.Desktop.WinForms'))) 'WinForms 项目仍存在。'
Assert-Boundary (-not (Test-Path (Join-Path $RepositoryRoot 'src/Desktop/CRS.Desktop.WinForms'))) 'WinForms 项目仍存在。'
Assert-Boundary (-not ($solution -match 'CRS\.Desktop\.WinForms')) '解决方案仍引用 WinForms 项目。'
Write-Output 'Domain / Application / Infrastructure / 前台边界、页面、项目引用和包版本检查通过。'
foreach($projection in @('Brokers/IBKR/IbkrXmlParser.cs','Brokers/IBKR/CashBalanceChecker.cs','Performance/IbkrPerformanceAdapter.cs','Performance/PerformanceAccountIdentityReader.cs')) {
    $source=Get-Content -Raw (Join-Path $infra $projection)
    Assert-Boundary (-not ($source -match '\b(ReadXml|XElement|XDocument)\b')) "IBKR投影应只消费不可变来源事实，不得再次解析XML：$projection"
}
$performanceUi=Get-Content -Raw (Join-Path $wpf 'ViewModels/Performance/PerformanceViewModel.cs')
Assert-Boundary (-not ($performanceUi -match 'JsonSerializer|new\s+PerformanceData|new\s+ValuationComponent|SecuritiesValue\s*[<>]|BaseCurrencyConfirmed')) '绩效手工录入构造/业务校验必须由 Application 用例拥有。'
foreach ($projectFile in Get-ChildItem (Join-Path $RepositoryRoot 'src') -Filter '*.csproj' -Recurse | Where-Object FullName -NotMatch '[\\/](bin|obj)[\\/]') {
    [xml]$project = Get-Content -Raw $projectFile.FullName
    foreach ($reference in $project.SelectNodes('//ProjectReference')) {
        if ($projectFile.FullName -notmatch '[\\/]Plugins[\\/]') {
            $developmentBuildOnly = $projectFile.Name -eq 'CRS.Desktop.Wpf.csproj' -and
                $reference.GetAttribute('ReferenceOutputAssembly') -eq 'false' -and
                $reference.GetAttribute('Private') -eq 'false' -and
                $reference.GetAttribute('DevelopmentPlugin') -eq 'true'
            Assert-Boundary ($reference.Include -notmatch 'Plugins|CRS\.Plugins\.' -or $developmentBuildOnly) "宿主/税务静态引用业务插件：$($projectFile.Name)"
        } else {
            $storage = $projectFile.Name -in @('CRS.Plugins.NationalTeam.Jobs.csproj','CRS.Plugins.XueqiuWatch.Jobs.csproj') -and
                $reference.Include -eq '../../../Shared/CRS.Storage.Native/CRS.Storage.Native.csproj'
            $equityCore = $projectFile.Name -ceq 'CRS.Plugins.EquityResearch.Jobs.csproj' -and
                $reference.Include -ceq '../CRS.Plugins.EquityResearch.Core/CRS.Plugins.EquityResearch.Core.csproj'
            Assert-Boundary ($storage -or $equityCore -or $reference.Include -match 'CRS\.Plugin\.(Wpf|Abstractions)/|CRS\.(Common|Documents)/|CRS\.Feed/|CRS\.Worker\.(Abstractions|Ipc)/|CRS\.Plugins\.(NationalTeam|XueqiuWatch)\.Core/') "业务插件反向依赖宿主或税务：$($projectFile.Name)"
        }
    }
}
[xml]$contract = Get-Content -Raw (Join-Path $RepositoryRoot 'src/PluginHost/CRS.Plugin.Abstractions/CRS.Plugin.Abstractions.csproj')
Assert-Boundary ($contract.SelectNodes('//PackageReference').Count -eq 0 -and @($contract.SelectNodes('//ProjectReference') | Where-Object {$_.Include -ne '../../Shared/CRS.Common/CRS.Common.csproj'}).Count -eq 0) 'BCL插件契约只能依赖纯BCL时间策略。'
foreach($sourceDir in @('src/Plugins/NationalTeam/CRS.Plugins.NationalTeamWatch/Presentation','src/Plugins/NationalTeam/CRS.Plugins.NationalTeam.Core/Domain')) {
    foreach($file in Get-ChildItem (Join-Path $RepositoryRoot $sourceDir) -Filter '*.cs' -Recurse) {
        $source=Get-Content -Raw $file.FullName
        Assert-Boundary (-not ($source -match 'Microsoft\.Data\.Sqlite|System\.Net\.Http|new\s+MarketRepository|\.Calculate\(')) "插件展示/领域层越界：$($file.Name)"
    }
}
Write-Output '插件契约、宿主与业务插件依赖门禁通过。'
# 后台链路必须可以脱离 WindowsDesktop/WPF 和个人税务程序集发布。
foreach($name in @('Abstractions','PluginHost','Ipc','Service','PluginRunner')){
    $path=Join-Path $RepositoryRoot "src/Worker/CRS.Worker.$name/CRS.Worker.$name.csproj"
    [xml]$project=Get-Content -Raw $path
    Assert-Boundary ($null -eq $project.SelectSingleNode('//UseWPF | //UseWindowsForms')) "后台项目引用桌面框架：$name"
    foreach($reference in $project.SelectNodes('//ProjectReference')){
        # 公共通知只在服务组合根装配；其它后台层不能反向依赖通知实现。
        $sharedNotification=$name -eq 'Service' -and $reference.Include -eq '../../Shared/CRS.Notifications/CRS.Notifications.csproj'
        $sharedUpdateCore=$name -eq 'Service' -and $reference.Include -eq '../../Update/CRS.Update.Core/CRS.Update.Core.csproj'
        $sharedTime=$name -eq 'Abstractions' -and $reference.Include -in '../../Shared/CRS.Common/CRS.Common.csproj',$maintenanceProject,$financialProject
        $rates=$name -eq 'Service' -and $reference.Include -in '../../Shared/CRS.ExchangeRates/CRS.ExchangeRates.csproj','../../Shared/CRS.Storage.Files/CRS.Storage.Files.csproj'
        Assert-Boundary ($reference.Include -match 'CRS\.Worker\.' -or $sharedNotification -or $sharedUpdateCore -or $sharedTime -or $rates) "后台项目越过服务边界：$name"
    }
}
# Update.Core 是 Desktop、Worker 与安装器共享的纯 BCL 更新规则，不属于 Worker 业务实现。
[xml]$updateCore=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Update/CRS.Update.Core/CRS.Update.Core.csproj')
Assert-Boundary ($updateCore.SelectNodes('//ProjectReference | //PackageReference | //UseWPF | //UseWindowsForms').Count -eq 0) '共享更新核心必须保持纯 BCL，不得依赖宿主、UI 或外部包。'
[xml]$backgroundContract=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Worker/CRS.Worker.Abstractions/CRS.Worker.Abstractions.csproj')
Assert-Boundary ($backgroundContract.SelectNodes('//PackageReference').Count -eq 0 -and @($backgroundContract.SelectNodes('//ProjectReference') | Where-Object {$_.Include -notin '../../Shared/CRS.Common/CRS.Common.csproj',$maintenanceProject,$financialProject}).Count -eq 0) '后台契约只能依赖 Common、维护与金融数据契约。'
# 通知组件保持独立，SMTP依赖只能在这里出现，宿主仅保留契约适配。
[xml]$notificationProject=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Shared/CRS.Notifications/CRS.Notifications.csproj')
Assert-Boundary ($notificationProject.SelectNodes('//UseWPF | //UseWindowsForms').Count -eq 0 -and @($notificationProject.SelectNodes('//ProjectReference') | Where-Object {$_.Include -ne '../CRS.Common/CRS.Common.csproj'}).Count -eq 0) '公共通知组件不得依赖宿主、业务或UI。'
foreach($file in Get-ChildItem (Join-Path $RepositoryRoot 'src/Shared/CRS.Notifications') -Filter '*.cs' -Recurse | Where-Object FullName -NotMatch '[\\/](bin|obj)[\\/]'){
    Assert-Boundary (-not ((Get-Content -Raw $file.FullName) -match 'using CRS\.(Worker|Plugins|Infrastructure|Application)|using System\.Windows')) '公共通知组件反向依赖业务或宿主。'
}
foreach($file in Get-ChildItem (Join-Path $RepositoryRoot 'src/Worker/CRS.Worker.Service') -Filter '*.cs' -Recurse | Where-Object FullName -NotMatch '[\\/](bin|obj)[\\/]'){
    Assert-Boundary (-not ((Get-Content -Raw $file.FullName) -match 'using (MailKit|MimeKit|System\.Net\.Mail)')) 'SMTP实现必须归属公共通知组件。'
}
# Cross-plugin implementation must be BCL-only. Worker and each feature plugin remain downstream dependants.
Assert-Boundary (-not (Test-Path (Join-Path $RepositoryRoot 'src/Shared/CRS.Time/CRS.Time.csproj'))) '未上线工程不保留旧时间兼容壳。'
$workerServiceProject=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Worker/CRS.Worker.Service/CRS.Worker.Service.csproj')
Assert-Boundary ($workerServiceProject -notmatch 'CRS.Time.dll' -and $workerServiceProject -match 'CRS.Common.dll') 'Worker Runner只打包当前公共实现。'
$pluginCommon=Join-Path $RepositoryRoot 'src/Shared/CRS.Common'
[xml]$rateProject=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Shared/CRS.ExchangeRates/CRS.ExchangeRates.csproj')
Assert-Boundary ($rateProject.SelectNodes('//ProjectReference | //PackageReference | //UseWPF | //UseWindowsForms').Count -eq 0) '汇率组件只能使用 BCL。'
[xml]$pluginCommonProject=Get-Content -Raw (Join-Path $pluginCommon 'CRS.Common.csproj')
[xml]$storageFiles=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Shared/CRS.Storage.Files/CRS.Storage.Files.csproj')
Assert-Boundary ($storageFiles.SelectNodes('//ProjectReference | //PackageReference | //UseWPF | //UseWindowsForms').Count -eq 0) '文件存储机制不依赖具体数据库、业务或宿主。'
[xml]$financial=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Shared/CRS.FinancialData.Contracts/CRS.FinancialData.Contracts.csproj')
Assert-Boundary ($financial.SelectNodes('//ProjectReference | //PackageReference | //UseWPF | //UseWindowsForms').Count -eq 0) '金融数据契约必须独立且只使用 BCL。'
[xml]$maintenance=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Shared/CRS.Maintenance.Contracts/CRS.Maintenance.Contracts.csproj')
Assert-Boundary ($maintenance.SelectNodes('//ProjectReference | //PackageReference | //UseWPF | //UseWindowsForms').Count -eq 0) '维护契约必须独立且只使用 BCL。'
Assert-Boundary ($pluginCommonProject.SelectNodes("//ProjectReference[not(@Include='../CRS.Timing/CRS.Timing.csproj' or @Include='../CRS.Serialization/CRS.Serialization.csproj' or @Include='../CRS.Text/CRS.Text.csproj' or @Include='../CRS.Net.Http/CRS.Net.Http.csproj' or @Include='../CRS.Concurrency/CRS.Concurrency.csproj' or @Include='../CRS.Storage.Files/CRS.Storage.Files.csproj' or @Include='../CRS.Maintenance.Contracts/CRS.Maintenance.Contracts.csproj' or @Include='../CRS.FinancialData.Contracts/CRS.FinancialData.Contracts.csproj')] | //PackageReference | //UseWPF | //UseWindowsForms").Count -eq 0) '公共基础组件仅允许时间、序列化、文本、HTTP、并发控制、文件存储、维护与金融数据契约转发依赖。'
$allowedCommon = @('Net/HithinkFinanceClient.cs','Time/TypeForwards.cs','Text/TypeForwards.cs',
    'Serialization/TypeForwards.cs','Net/TypeForwards.cs','Maintenance/TypeForwards.cs',
    'IO/TypeForwards.cs','Concurrency/TypeForwards.cs')
foreach($file in Get-ChildItem $pluginCommon -Filter '*.cs' -Recurse | Where-Object FullName -NotMatch '[\\/](bin|obj)[\\/]'){
    $relative = [IO.Path]::GetRelativePath($pluginCommon,$file.FullName).Replace('\','/')
    Assert-Boundary ($relative -in $allowedCommon) "Common 仅保留兼容入口，新增实现应放入独立组件：$relative"
    if($file.Name -eq 'TypeForwards.cs'){
        Assert-Boundary ((Get-Content -Raw $file.FullName) -notmatch '\b(class|struct|record|interface|enum|delegate)\b') "转发文件不能定义类型：$relative"
    }
    $source=Get-Content -Raw -LiteralPath $file.FullName
    if ($file.Name -ne 'TypeForwards.cs') {
        Assert-Boundary ($source -notmatch '\b(FinancialDataSettings|FinancialDataRequest|FinancialDataReply|IFinancialDataGateway)\b') "Common 仅能转发旧金融数据类型：$($file.Name)"
        Assert-Boundary ($source -notmatch 'CRS\.Maintenance|\b(DataCleanup\w+|WorkerLogSettings|NationalTeamRawRetention)\b') "Common 仅能转发旧维护类型：$($file.Name)"
    }
    Assert-Boundary ($source -notmatch 'CRS\.ExchangeRates|CentralParity(Snapshot|Quote)|safe\.gov\.cn') "Common 混入汇率业务：$($file.Name)"
    Assert-Boundary ($source -notmatch 'fuyao\.aicubes\.cn|webapi\.futunn\.com|\b(HithinkHttpClient|HithinkFinanceException|FutuQuoteClient|FinancialDataEdit|FutuEdit|FutuSettings|FutuSnapshot|FutuResult)\b') "Common 混入金融供应商网络实现或管理消息：$($file.Name)"
    Assert-Boundary (-not ($source -match 'using CRS\.(Worker|Plugins|Infrastructure|Application|Desktop)|using Microsoft\.Data\.Sqlite|using System\.Windows')) "公共基础组件存在越界依赖：$($file.Name)"
}
# 已发布二进制仍可解析兼容入口，源码统一调用独立时间组件。
foreach($folder in 'src','tests'){
    $calls = Get-ChildItem (Join-Path $RepositoryRoot $folder) -Filter '*.cs' -Recurse |
        Where-Object FullName -NotMatch '[\\/](obj|bin)[\\/]' |
        Select-String -Pattern '\bHithinkFinanceClient\s*\.\s*Beijing(Date|Milliseconds)\s*\(' -List
    Assert-Boundary (-not $calls) "请直接调用 CRS.Timing.BeijingClock：$calls"
}
$compatibility = Get-Content -Raw (Join-Path $pluginCommon 'Net/HithinkFinanceClient.cs')
Assert-Boundary ($compatibility -notmatch 'HttpClient|GetAsync|X-api-key|/api/' -and
    $compatibility -match 'BeijingDate\(' -and $compatibility -match 'BeijingMilliseconds\(') '旧插件的同花顺兼容类型只保留日期换算。'
Write-Output '后台服务无 WPF/私人税务依赖门禁通过。'
# 有第三方解析依赖的文档机制独立于纯BCL Common及税务基础设施。
[xml]$documentsProject=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Shared/CRS.Documents/CRS.Documents.csproj')
$documentPackages=@($documentsProject.SelectNodes('//PackageReference') | ForEach-Object Include | Sort-Object)
# PDFsharp 仅在公共文档层实现 PDF 文件打开密码，业务层继续只调用 CRS.Documents。
Assert-Boundary ($documentsProject.SelectNodes('//ProjectReference | //UseWPF | //UseWindowsForms').Count -eq 0 -and ($documentPackages -join ',') -eq 'NPOI,PdfPig,PDFsharp,SkiaSharp,System.Security.Cryptography.Xml') '文档机制只可依赖明确登记的文档解析库及其运行依赖，不得依赖宿主、业务或数据库。'
foreach($file in Get-ChildItem (Join-Path $RepositoryRoot 'src/Shared/CRS.Documents') -Filter '*.cs' -Recurse | Where-Object FullName -NotMatch '[\\/](bin|obj)[\\/]'){
    Assert-Boundary (-not ((Get-Content -Raw $file.FullName) -match 'using CRS\.(Domain|Application|Infrastructure|Plugins|Desktop)|Microsoft\.Data\.Sqlite|System\.Windows')) "文档机制出现业务依赖：$($file.Name)"
}
# ETF桌面入口必须只使用管道，后台入口必须保持无界面，主程序会话不能再实例化调度器。
[xml]$etfUi=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Plugins/NationalTeam/CRS.Plugins.NationalTeamWatch/CRS.Plugins.NationalTeamWatch.csproj')
Assert-Boundary ($etfUi.SelectNodes('//PackageReference').Include -notcontains 'Microsoft.Data.Sqlite.Core') 'ETF桌面引用了市场库连接实现。'
Assert-Boundary (-not (($etfUi.SelectNodes('//ProjectReference').Include -join ';') -match 'NationalTeam.Jobs')) 'ETF桌面反向引用了采集作业。'
[xml]$etfJobs=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Plugins/NationalTeam/CRS.Plugins.NationalTeam.Jobs/CRS.Plugins.NationalTeam.Jobs.csproj')
Assert-Boundary ($null -eq $etfJobs.SelectSingleNode('//UseWPF | //UseWindowsForms')) 'ETF作业引用了桌面框架。'
Assert-Boundary (-not (($etfJobs.SelectNodes('//ProjectReference').Include -join ';') -match 'Plugin.Wpf|Worker.Ipc|NationalTeamWatch/')) 'ETF作业反向引用了桌面实现。'
Assert-Boundary ($etfJobs.SelectNodes('//Compile[@Include]').Count -eq 0 -and $etfUi.SelectNodes('//Compile[@Remove]').Count -eq 0) '国家队 Core/Jobs/UI 必须实体拥有源码，不得通过链接/排除维持虚假模块边界。'
[xml]$etfCore=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Plugins/NationalTeam/CRS.Plugins.NationalTeam.Core/CRS.Plugins.NationalTeam.Core.csproj')
Assert-Boundary ($etfCore.SelectNodes('//Compile[@Include]').Count -eq 0) 'ETF Core 不允许跨目录源码链接。'
Assert-Boundary (-not (Test-Path (Join-Path $RepositoryRoot 'src/PluginHost/CRS.PluginHost/QuartzTaskScheduler.cs'))) '桌面宿主仍保留第二套 Quartz 执行实现。'
$uiEntry=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Plugins/NationalTeam/CRS.Plugins.NationalTeamWatch/NationalTeamPluginEntry.cs')
Assert-Boundary (-not ($uiEntry -match 'new\s+(MarketRepository|OfficialShareSources|NationalTeamApplication)|RegisterAsync|\bEtfWorkspace\(')) 'ETF桌面入口仍有本地采集/写入路径。'
$uiHost=Get-Content -Raw (Join-Path $RepositoryRoot 'src/PluginHost/CRS.PluginHost/PluginRuntime.cs')
Assert-Boundary (-not ($uiHost -match 'new\s+QuartzTaskScheduler|scheduler\.Scope')) '桌面插件宿主仍创建第二个调度器。'
Write-Output 'ETF双入口、唯一任务执行者与桌面无写库依赖门禁通过。'
foreach($sourceDir in @('src/Plugins/NationalTeam/CRS.Plugins.NationalTeam.Core/Application','src/Plugins/NationalTeam/CRS.Plugins.NationalTeam.Jobs/Application')) {
foreach($file in Get-ChildItem (Join-Path $RepositoryRoot $sourceDir) -Filter '*.cs' -Recurse) {
    $source=Get-Content -Raw $file.FullName
    Assert-Boundary (-not ($source -match 'CRS\.Plugins\.NationalTeamWatch\.Infrastructure|Microsoft\.Data\.Sqlite|new\s+MarketRepository|\bFile\.(Read|Write)')) "插件用例层引用基础设施实现：$($file.Name)"
}
}
# 先完成 Release 构建；以 SDK Roslyn 语法树检查绩效模块的新方法和已评审复杂度增量。
& dotnet run --project (Join-Path $RepositoryRoot 'tests/CRS.Tests.Domain') -c Release --no-build -- --performance-architecture $RepositoryRoot
Assert-Boundary ($LASTEXITCODE -eq 0) '绩效复杂度/方法规模门禁失败（请先构建当前源码）。'
& dotnet run --project (Join-Path $RepositoryRoot 'tests/CRS.Tests.Domain') -c Release --no-build -- --core-architecture $RepositoryRoot
Assert-Boundary ($LASTEXITCODE -eq 0) '核心业务复杂度、金额类型或依赖方向检查失败。'

# 共享来源规则只能依赖存储端口；数据库装配与方言留在适配器/启动入口。
$budgetPolicy=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Worker/CRS.Worker.Service/Sources/SourceBudgetRegistry.cs')
Assert-Boundary ($budgetPolicy -match 'readonly ISourceBudgetStore store' -and $budgetPolicy -notmatch 'Sqlite|SqlConnection|DbConnection|Dapper|PRAGMA|new\s+\w*SourceBudgetStore') '来源预算规则重新耦合数据库实现。'
$contractsPath=Join-Path $RepositoryRoot 'src/Worker/CRS.Worker.Storage.Contracts'
[xml]$storageContracts=Get-Content -Raw (Join-Path $contractsPath 'CRS.Worker.Storage.Contracts.csproj')
[xml]$storageAdapter=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Worker/CRS.Worker.Storage.SqlCipher/CRS.Worker.Storage.SqlCipher.csproj')
[xml]$textHelpers=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Shared/CRS.Text/CRS.Text.csproj')
Assert-Boundary ($textHelpers.SelectNodes('//ProjectReference | //PackageReference | //UseWPF | //UseWindowsForms').Count -eq 0) '文本处理只能依赖 BCL。'
foreach ($component in 'CRS.Timing','CRS.Serialization') {
    [xml]$helper=Get-Content -Raw (Join-Path $RepositoryRoot "src/Shared/$component/$component.csproj")
    Assert-Boundary ($helper.SelectNodes('//ProjectReference | //PackageReference | //UseWPF | //UseWindowsForms').Count -eq 0) "$component 只能依赖 BCL。"
}
[xml]$relational=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Worker/CRS.Worker.Storage.Relational/CRS.Worker.Storage.Relational.csproj')
Assert-Boundary ($relational.SelectNodes('//ProjectReference').Count -eq 1 -and $relational.SelectSingleNode('//ProjectReference').Include -eq '../CRS.Worker.Storage.Contracts/CRS.Worker.Storage.Contracts.csproj' -and $relational.SelectNodes('//PackageReference').Count -eq 0) '关系型任务仓储仅依赖契约和 BCL。'
$drivers=@{PostgreSql='Npgsql'}
foreach ($adapterName in $drivers.Keys) {
    [xml]$optional=Get-Content -Raw (Join-Path $RepositoryRoot "src/Worker/CRS.Worker.Storage.$adapterName/CRS.Worker.Storage.$adapterName.csproj")
    Assert-Boundary ($optional.SelectNodes('//ProjectReference').Count -eq 1 -and $optional.SelectSingleNode('//ProjectReference').Include -eq '../CRS.Worker.Storage.Relational/CRS.Worker.Storage.Relational.csproj' -and $optional.SelectNodes('//PackageReference').Count -eq 1 -and $optional.SelectSingleNode('//PackageReference').Include -eq $drivers[$adapterName]) "$adapterName 适配器只能依赖共享关系仓储及自身驱动。"
}
foreach ($storageConsumer in Get-ChildItem (Join-Path $RepositoryRoot 'src') -Filter '*.csproj' -Recurse) {
    if ($storageConsumer.Name -eq 'CRS.Worker.Service.csproj') {
        [xml]$hostProject=Get-Content -Raw $storageConsumer.FullName
        $optionalRefs=@($hostProject.SelectNodes('//ProjectReference') | Where-Object Include -Match 'Storage.PostgreSql')
        Assert-Boundary ($optionalRefs.Count -eq 1 -and $optionalRefs[0].Condition -ceq "'`$(EnablePostgreSql)' == 'true'" -and (Get-Content -Raw $storageConsumer.FullName) -notmatch 'Npgsql') '仅显式启用的 Worker 构建可引用外部适配器。'
    } elseif ($storageConsumer.Name -eq 'CRS.Infrastructure.csproj') {
        Assert-Boundary ((Get-Content -Raw $storageConsumer.FullName) -notmatch 'CRS\.Worker\.Storage') '桌面数据层不得依赖 Worker 适配器。'
    } elseif ($storageConsumer.Name -ne 'CRS.Worker.Storage.PostgreSql.csproj') {
        Assert-Boundary ((Get-Content -Raw $storageConsumer.FullName) -notmatch 'Npgsql|CRS\.Worker\.Storage\.PostgreSql') "默认发行项目不得引入外部适配器或驱动：$storageConsumer"
    }
}
[xml]$httpHelpers=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Shared/CRS.Net.Http/CRS.Net.Http.csproj')
Assert-Boundary ($httpHelpers.SelectNodes('//ProjectReference | //PackageReference | //UseWPF | //UseWindowsForms').Count -eq 0) '公共 HTTP 读取只能依赖 BCL。'
[xml]$admission=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Shared/CRS.Concurrency/CRS.Concurrency.csproj')
Assert-Boundary ($admission.SelectNodes('//ProjectReference | //PackageReference | //UseWPF | //UseWindowsForms').Count -eq 0) '并发控制只能依赖 BCL。'
Assert-Boundary ($storageContracts.SelectNodes('//PackageReference').Count -eq 0 -and @($storageContracts.SelectNodes('//ProjectReference') | Where-Object {$_.Include -notin '../CRS.Worker.Ipc/CRS.Worker.Ipc.csproj','../CRS.Worker.Ipc.Linux/CRS.Worker.Ipc.Linux.csproj','../../Shared/CRS.ExchangeRates/CRS.ExchangeRates.csproj'}).Count -eq 0) '存储契约只能引用消息与汇率模型。'
Assert-Boundary ($storageAdapter.SelectNodes('//ProjectReference').Count -eq 1 -and $storageAdapter.SelectSingleNode('//ProjectReference').Include -eq '../CRS.Worker.Storage.Relational/CRS.Worker.Storage.Relational.csproj') 'SQLCipher 适配器只能依赖共享关系仓储。'
foreach ($file in Get-ChildItem $contractsPath -Filter '*.cs') {
    Assert-Boundary ((Get-Content -Raw $file.FullName) -notmatch 'Npgsql|PostgreSql|Microsoft\.Data|System\.Data|Sqlite|SqlCipher|DbConnection|DbTransaction|IQueryable') "存储契约泄漏数据库实现：$file"
}
$budgetPort=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Worker/CRS.Worker.Storage.Contracts/ISourceBudgetStore.cs')
Assert-Boundary ($budgetPort -notmatch 'Microsoft\.Data|System\.Data|DbConnection|DbTransaction|IQueryable') '来源预算端口暴露数据库实现类型。'
Write-Output '来源预算数据库端口边界检查通过。'

foreach($file in Get-ChildItem (Join-Path $RepositoryRoot 'src/Worker/CRS.Worker.Service/Runtime') -Filter 'BackgroundRuntime*.cs') {
    $source=Get-Content -Raw $file.FullName
    Assert-Boundary ($source -notmatch 'Microsoft\.Data\.Sqlite|SqliteException|SqliteConnection|new\s+EncryptedTaskRepository') "后台运行规则耦合SQLite提供方：$($file.Name)"
}
$taskPort=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Worker/CRS.Worker.Storage.Contracts/ITaskRepository.cs')
Assert-Boundary ($taskPort -notmatch 'Microsoft\.Data|System\.Data|DbConnection|DbTransaction|IQueryable') '任务仓储端口暴露数据库实现类型。'
$storagePort=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Worker/CRS.Worker.Storage.Contracts/IWorkerStorageProvider.cs')
Assert-Boundary ($storagePort -notmatch 'Npgsql|PostgreSql|Microsoft\.Data|System\.Data|Sqlite|SqlCipher|DbConnection|DbTransaction|IQueryable') '后台存储工厂暴露具体数据库。'
foreach ($file in 'CRS.Worker.Service/Program.cs','CRS.Worker.Service/ExchangeRates/WorkerAnnualExchangeRates.cs',
        'CRS.Worker.Service/Deployment/RetainedDataRecoveryProbe.cs','CRS.Worker.Service.Linux/LinuxWorkerHost.cs',
        'CRS.Worker.Service.Linux/LinuxFailureNoticeControl.cs') {
    $code=Get-Content -Raw (Join-Path $RepositoryRoot "src/Worker/$file")
    Assert-Boundary ($code -notmatch 'EncryptedTaskRepository|SqliteSourceBudgetStore|Microsoft\.Data\.Sqlite|PRAGMA') "存储调用绕过提供方：$file"
}
Write-Output '后台运行规则与任务仓储提供方边界检查通过。'

$vaultFacade=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Core/CRS.Infrastructure/Security/VaultManager.cs')
Assert-Boundary ($vaultFacade -match 'IVaultStorageBackend backend' -and $vaultFacade -notmatch 'Sqlite|Dapper|PRAGMA|new\s+(LocalStore|PerformanceStore|VaultSession)') '保险库入口重新耦合具体数据库。'
$vaultPort=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Core/CRS.Infrastructure/Storage/IVaultStorageBackend.cs')
Assert-Boundary ($vaultPort -notmatch 'Microsoft\.Data|System\.Data|Sqlite|DbConnection|DbTransaction') '保险库存储端口泄漏数据库实现。'
$jobsEntry=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Plugins/NationalTeam/CRS.Plugins.NationalTeam.Jobs/Background/NationalTeamBackgroundEntry.cs')
Assert-Boundary ($jobsEntry -match 'storage.OpenMarket' -and $jobsEntry -notmatch 'new\s+(MarketRepository|SourceRequestPolicy)') '插件入口绕过存储工厂。'
$officialGateway=Get-Content -Raw (Join-Path $RepositoryRoot 'src/Plugins/NationalTeam/CRS.Plugins.NationalTeam.Jobs/Infrastructure/Sources/OfficialHttpGateway.cs')
Assert-Boundary ($officialGateway -match 'readonly ISourceRequestPolicy policy' -and $officialGateway -notmatch 'new\s+SourceRequestPolicy|Microsoft\.Data|Sqlite') '插件网关耦合具体数据库策略。'
Write-Output '保险库存储族与插件存储工厂边界检查通过。'

# Desktop bootstrapper is a deliberately minimal, standalone consumer of shared installer primitives.
[xml]$desktopInstaller = Get-Content -Raw (Join-Path $RepositoryRoot 'src/Installer/CRS.Desktop.Installer/CRS.Desktop.Installer.csproj')
$desktopInstallerRefs = @($desktopInstaller.SelectNodes('//ProjectReference'))
Assert-Boundary ($desktopInstallerRefs.Count -eq 1 -and $desktopInstallerRefs[0].Include -eq '../CRS.Installer.Core/CRS.Installer.Core.csproj') 'Desktop installer may only reference shared Installer.Core.'
Assert-Boundary ($desktopInstaller.SelectNodes('//PackageReference | //UseWPF | //UseWindowsForms').Count -eq 0) 'Desktop bootstrapper must not pull Worker, UI or external package dependencies.'
$desktopInstallerSource = Get-Content -Raw (Join-Path $RepositoryRoot 'src/Installer/CRS.Desktop.Installer/Installation/DesktopPackageInstaller.cs')
Assert-Boundary ($desktopInstallerSource -match 'JsonInstallationJournal' -and $desktopInstallerSource -match 'InstallerLog') 'Desktop install must use the shared durable journal and structured installer log.'
$pluginUpdateStore = Get-Content -Raw (Join-Path $RepositoryRoot 'src/PluginHost/CRS.PluginHost/DesktopPluginUpdateStore.cs')
Assert-Boundary ($pluginUpdateStore -match 'JsonInstallationJournal' -and $pluginUpdateStore -match 'InstallerLog' -and
    $pluginUpdateStore -match 'RecoverUnselectedTransaction') 'Desktop plugin updates must use shared transaction journal/log and recover interrupted staging.'
$publishPlugins = Get-Content -Raw (Join-Path $RepositoryRoot 'tests/Publish-Plugins.ps1')
Assert-Boundary ($publishPlugins -notmatch 'WorkerInstaller' -and $publishPlugins -match 'DebugType=None' -and $publishPlugins -match 'DebugSymbols=false') 'Desktop publish must exclude Worker installer and debug symbols.'
$desktopSetup = Get-Content -Raw (Join-Path $RepositoryRoot 'tools/desktop/DesktopSetup.iss')
$desktopSources = @([regex]::Matches($desktopSetup,'(?im)^\s*Source\s*:\s*.*$'))
Assert-Boundary ($desktopSources.Count -eq 2 -and $desktopSetup -notmatch '(?i)\.ps1|powershell\.exe|WorkerInstaller') 'Inno Setup may embed only the Desktop archive and minimal C# bootstrapper.'
Write-Output 'Shared Desktop/Worker installer transactions, plugin update recovery and minimal setup package boundaries passed.'
