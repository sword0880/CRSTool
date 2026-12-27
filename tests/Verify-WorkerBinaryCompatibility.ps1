param([Parameter(Mandatory)][string]$PreviousDirectory,[Parameter(Mandatory)][string]$CandidateDirectory,
    [string]$OutputPath='artifacts/pipe-eof-binary-api.json')
$ErrorActionPreference='Stop'
# PowerShell 切换工作树后，进程工作目录可能仍指向另一份源码。
$PreviousDirectory = (Resolve-Path -LiteralPath $PreviousDirectory).Path
$CandidateDirectory = (Resolve-Path -LiteralPath $CandidateDirectory).Path
# 旧版 ExecutionRecord 的签名仍指向 Common。用未经重编译的旧程序集实际解析并调用。
$contractFile = Join-Path $CandidateDirectory 'CRS.Maintenance.Contracts.dll'
if(Test-Path -LiteralPath $contractFile){
    $bridge=[Runtime.Loader.AssemblyLoadContext]::new(('CRS.LegacyCleanup.'+[Guid]::NewGuid().ToString('N')),$true)
    try {
        $contracts=$bridge.LoadFromAssemblyPath([IO.Path]::GetFullPath($contractFile))
        $timingHelpersPath=Join-Path $CandidateDirectory 'CRS.Timing.dll'
        if(Test-Path -LiteralPath $timingHelpersPath){$timingHelpers=$bridge.LoadFromAssemblyPath([IO.Path]::GetFullPath($timingHelpersPath))}
        $serializationHelpersPath=Join-Path $CandidateDirectory 'CRS.Serialization.dll'
        if(Test-Path -LiteralPath $serializationHelpersPath){$serializationHelpers=$bridge.LoadFromAssemblyPath([IO.Path]::GetFullPath($serializationHelpersPath))}
        $textHelpersPath=Join-Path $CandidateDirectory 'CRS.Text.dll'
        if(Test-Path -LiteralPath $textHelpersPath){$textHelpers=$bridge.LoadFromAssemblyPath([IO.Path]::GetFullPath($textHelpersPath))}
        $httpHelpersPath=Join-Path $CandidateDirectory 'CRS.Net.Http.dll'
        if(Test-Path -LiteralPath $httpHelpersPath){$httpHelpers=$bridge.LoadFromAssemblyPath([IO.Path]::GetFullPath($httpHelpersPath))}
        $concurrencyPath=Join-Path $CandidateDirectory 'CRS.Concurrency.dll'
        if(Test-Path -LiteralPath $concurrencyPath){$concurrency=$bridge.LoadFromAssemblyPath([IO.Path]::GetFullPath($concurrencyPath))}
        $filePath=Join-Path $CandidateDirectory 'CRS.Storage.Files.dll'
        if(Test-Path -LiteralPath $filePath){$storage=$bridge.LoadFromAssemblyPath([IO.Path]::GetFullPath($filePath))}
        $financialPath=Join-Path $CandidateDirectory 'CRS.FinancialData.Contracts.dll'
        if(Test-Path -LiteralPath $financialPath){$financial=$bridge.LoadFromAssemblyPath([IO.Path]::GetFullPath($financialPath))}
        $commonBridge=$bridge.LoadFromAssemblyPath([IO.Path]::GetFullPath((Join-Path $CandidateDirectory 'CRS.Common.dll')))
        if(Test-Path -LiteralPath $timingHelpersPath){
            $legacyDate=$commonBridge.GetType('CRS.Common.Net.HithinkFinanceClient',$true)
            $day=[DateOnly]::new(2026,8,25)
            $midnight=[DateTimeOffset]::new(2026,8,25,0,0,0,[TimeSpan]::FromHours(8)).ToUnixTimeMilliseconds()
            if($legacyDate.GetMethod('BeijingMilliseconds').Invoke($null,@($day)) -ne $midnight -or
               $legacyDate.GetMethod('BeijingDate').Invoke($null,@($midnight)) -ne $day -or
               $legacyDate.GetMethod('BeijingDate').Invoke($null,@([long]($midnight-1))) -ne $day.AddDays(-1)){
                throw 'Common 旧插件日期入口跨北京时间零点不兼容。'
            }
            Write-Output 'PASS Common 旧插件日期入口及北京时间零点'
        }
        if(Test-Path -LiteralPath $timingHelpersPath){
            foreach($type in $timingHelpers.GetExportedTypes()){
                if($commonBridge.GetType($type.FullName,$true) -ne $type){throw "文本类型转发不一致：$($type.FullName)"}
            }
            Write-Output "PASS Timing $($timingHelpers.GetExportedTypes().Count) 个历史类型转发。"
        }
        if(Test-Path -LiteralPath $serializationHelpersPath){
            foreach($type in $serializationHelpers.GetExportedTypes()){
                if($commonBridge.GetType($type.FullName,$true) -ne $type){throw "文本类型转发不一致：$($type.FullName)"}
            }
            Write-Output "PASS Serialization $($serializationHelpers.GetExportedTypes().Count) 个历史类型转发。"
        }
        if(Test-Path -LiteralPath $textHelpersPath){
            foreach($type in $textHelpers.GetExportedTypes()){
                if($commonBridge.GetType($type.FullName,$true) -ne $type){throw "文本类型转发不一致：$($type.FullName)"}
            }
            Write-Output "PASS 文本处理 $($textHelpers.GetExportedTypes().Count) 个历史类型转发。"
        }
        if(Test-Path -LiteralPath $httpHelpersPath){
            foreach($type in $httpHelpers.GetExportedTypes()){
                if($commonBridge.GetType($type.FullName,$true) -ne $type){throw "HTTP 类型转发不一致：$($type.FullName)"}
            }
            Write-Output "PASS HTTP 机制 $($httpHelpers.GetExportedTypes().Count) 个历史类型转发。"
        }
        if(Test-Path -LiteralPath $concurrencyPath){
            foreach($type in $concurrency.GetExportedTypes()){
                if($commonBridge.GetType($type.FullName,$true) -ne $type){throw "并发类型转发不一致：$($type.FullName)"}
            }
            Write-Output "PASS 并发控制 $($concurrency.GetExportedTypes().Count) 个历史类型转发。"
        }
        if(Test-Path -LiteralPath $filePath){
            foreach($type in $storage.GetExportedTypes()){
                if($commonBridge.GetType($type.FullName,$true) -ne $type){throw "文件存储类型转发不一致：$($type.FullName)"}
            }
            Write-Output "PASS 文件存储 $($storage.GetExportedTypes().Count) 个历史类型转发。"
        }
        $legacy=$bridge.LoadFromAssemblyPath([IO.Path]::GetFullPath((Join-Path $PreviousDirectory 'CRS.Worker.Abstractions.dll')))
        if(Test-Path -LiteralPath $financialPath){
            foreach($name in 'FinancialDataSettings','FinancialDataRequest','FinancialDataReply','IFinancialDataGateway'){
                if($commonBridge.GetType("CRS.Common.Net.$name",$true) -ne $financial.GetType("CRS.Common.Net.$name",$true)){
                    throw "金融数据类型没有转发到唯一程序集：$name"
                }
            }
            $context=$legacy.GetType('CRS.Worker.Abstractions.IBackgroundFinancialDataContext')
            if($context){
                $fetch=$context.GetMethod('FetchFinancialDataAsync')
                if($fetch.GetParameters()[0].ParameterType -ne $financial.GetType('CRS.Common.Net.FinancialDataRequest',$true) -or
                    $fetch.ReturnType.GetGenericArguments()[0] -ne $financial.GetType('CRS.Common.Net.FinancialDataReply',$true)){
                    throw '旧版金融数据上下文请求或返回类型失配。'
                }
                Write-Output 'PASS 4 个金融数据类型转发，旧版金融数据接口解析成功。'
            }
        }
        foreach($name in 'DataCleanupOptions','DataCleanupEntry','DataCleanupProgress','DataCleanupStatus','DataCleanupTask',
            'DataCleanupAutomaticPlan','DataCleanupTaskOverview','WorkerLogSettings','NationalTeamRawRetention'){
            if($commonBridge.GetType("CRS.Maintenance.$name",$true) -ne $contracts.GetType("CRS.Maintenance.$name",$true)){
                throw "维护类型没有转发到唯一的契约程序集：$name"
            }
        }
        $method=$legacy.GetType('CRS.Worker.Abstractions.ExecutionRecord',$true).GetMethod('FromDataCleanupTask')
        if ($method) {
            $taskType=$contracts.GetType('CRS.Maintenance.DataCleanupTask',$true)
            if ($method.GetParameters()[0].ParameterType -ne $taskType) { throw '旧清理任务签名解析失败。' }
            $task=[Text.Json.JsonSerializer]::Deserialize('{"Origin":"Manual","State":"Completed","Message":"fixture","CountsComplete":true}', $taskType, [Text.Json.JsonSerializerOptions]::Default)
            $result=$method.Invoke($null, [object[]]@($task))
            if($result.JobId -ne 'data-cleanup' -or $result.Result -ne 'Succeeded'){throw '旧清理历史映射失败。'}
            Write-Output 'PASS 9 个维护类型转发，旧 Worker 程序集调用清理历史映射成功。'
        }
    } finally { $bridge.Unload() }
}
$contexts=@();$apis=@()
try{
    foreach($root in @($PreviousDirectory,$CandidateDirectory)){
        $context=[Runtime.Loader.AssemblyLoadContext]::new(('CRS.ApiAudit.'+[Guid]::NewGuid().ToString('N')),$true)
        $contexts+=,$context;$types=@{}
        # 公开接口引用Common的共享并发类型；在各自隔离上下文加载同代依赖，不能混用候选与旧发行。
        $timingHelpersPath=Join-Path $root 'CRS.Timing.dll'
        if(Test-Path -LiteralPath $timingHelpersPath){$null=$context.LoadFromAssemblyPath([IO.Path]::GetFullPath($timingHelpersPath))}
        $serializationHelpersPath=Join-Path $root 'CRS.Serialization.dll'
        if(Test-Path -LiteralPath $serializationHelpersPath){$null=$context.LoadFromAssemblyPath([IO.Path]::GetFullPath($serializationHelpersPath))}
        $textHelpersPath=Join-Path $root 'CRS.Text.dll'
        if(Test-Path -LiteralPath $textHelpersPath){$null=$context.LoadFromAssemblyPath([IO.Path]::GetFullPath($textHelpersPath))}
        $httpHelpersPath=Join-Path $root 'CRS.Net.Http.dll'
        if(Test-Path -LiteralPath $httpHelpersPath){$null=$context.LoadFromAssemblyPath([IO.Path]::GetFullPath($httpHelpersPath))}
        $concurrencyPath=Join-Path $root 'CRS.Concurrency.dll'
        if(Test-Path -LiteralPath $concurrencyPath){$null=$context.LoadFromAssemblyPath([IO.Path]::GetFullPath($concurrencyPath))}
        $storagePath=Join-Path $root 'CRS.Storage.Files.dll'
        if(Test-Path -LiteralPath $storagePath){$null=$context.LoadFromAssemblyPath([IO.Path]::GetFullPath($storagePath))}
        $finance=Join-Path $root 'CRS.FinancialData.Contracts.dll'
        if(Test-Path -LiteralPath $finance){$null=$context.LoadFromAssemblyPath([IO.Path]::GetFullPath($finance))}
        $maintenance=Join-Path $root 'CRS.Maintenance.Contracts.dll'
        if(Test-Path -LiteralPath $maintenance){$null=$context.LoadFromAssemblyPath([IO.Path]::GetFullPath($maintenance))}
        $common=Join-Path $root 'CRS.Common.dll'
        if(Test-Path -LiteralPath $common){$null=$context.LoadFromAssemblyPath([IO.Path]::GetFullPath($common))}
        foreach($name in @('CRS.Worker.Abstractions.dll','CRS.Worker.Ipc.dll')){
            $assembly=$context.LoadFromAssemblyPath([IO.Path]::GetFullPath((Join-Path $root $name)))
            foreach($type in $assembly.GetExportedTypes()){
                $methods=@($type.GetMethods([Reflection.BindingFlags]'Public,Instance,Static,DeclaredOnly'))
                $members=@($type.GetConstructors() | ForEach-Object {$_.ToString()})+@($methods | ForEach-Object {$_.ToString()})
                $constants=@{};foreach($field in $type.GetFields([Reflection.BindingFlags]'Public,Static,DeclaredOnly') | Where-Object IsLiteral){$constants[$field.Name]=$field.GetRawConstantValue()}
                $types[$type.FullName]=@{Members=$members;Abstract=@($methods | Where-Object IsAbstract | ForEach-Object {$_.ToString()});Constants=$constants;
                    Kind=($type.IsValueType.ToString()+'/'+$type.IsEnum+'/'+$type.IsInterface+'/'+$type.BaseType.FullName)}
            }
        }
        $apis+=,$types
    }
    $failures=@()
    foreach($name in $apis[0].Keys){
        $old=$apis[0][$name];$current=$apis[1][$name]
        if(-not $current){$failures+=$name+': removed type';continue}
        if($old.Kind -ne $current.Kind){$failures+=$name+': changed kind/base'}
        foreach($member in $old.Members){if($member -notin $current.Members){$failures+=$name+' :: removed '+$member}}
        foreach($member in $current.Abstract){if($member -notin $old.Abstract){$failures+=$name+' :: new abstract '+$member}}
        foreach($constant in $old.Constants.Keys){if(-not $current.Constants.ContainsKey($constant) -or $current.Constants[$constant] -ne $old.Constants[$constant]){$failures+=$name+' :: changed '+$constant}}
    }
    @{Previous=[IO.Path]::GetFullPath($PreviousDirectory);Candidate=[IO.Path]::GetFullPath($CandidateDirectory);PreviousTypes=$apis[0].Count;Failures=$failures} |
        ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $OutputPath
    if($failures.Count -gt 0){throw ($failures -join [Environment]::NewLine)}
    Write-Output "PASS 已安装Worker契约和IPC的 $($apis[0].Count) 个公开类型：原构造器/方法/常量保留，无新增抽象实现要求。"
}finally{foreach($context in $contexts){$context.Unload()}}
