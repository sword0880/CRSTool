# 在一次性目录编译原版和变异版。只认既有 FIFO 半分断言，编译或环境错误一律失败。
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$domain = Join-Path $root 'src/Core/CRS.Domain'
$temp = [System.IO.Directory]::CreateTempSubdirectory('CRS.Rounding.')
try {
    $project = Join-Path $temp.FullName 'RoundingProbe.csproj'
    @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
</Project>
'@ | Set-Content -LiteralPath $project -Encoding utf8
    foreach ($source in Get-ChildItem -LiteralPath $domain -Recurse -Filter '*.cs' -File) {
        $relative = [IO.Path]::GetRelativePath($domain,$source.FullName)
        if (($relative -split '[\\/]') | Where-Object { $_ -in 'bin','obj' }) { continue }
        $target = Join-Path $temp.FullName $relative
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        Copy-Item -LiteralPath $source.FullName -Destination $target
    }
    Copy-Item -LiteralPath "$PSScriptRoot/CRS.Tests.Domain/FifoAllocationChecks.cs" -Destination $temp.FullName
    @'
try { FifoAllocationChecks.Run(); }
catch (Exception e) when (args is ["mutated"] && e.Message.StartsWith("分批 ") &&
                         e.Message.Contains("预期成本 30.01") && e.StackTrace?.Contains("FifoAllocationChecks.CheckHalf") == true)
{
    Console.WriteLine("FIFO 半分断言已拦截变异。");
    return 0;
}
return args.Length==0 ? 0 : 1;
'@ | Set-Content -LiteralPath (Join-Path $temp.FullName 'Program.cs') -Encoding utf8
    dotnet run --project $project -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Original rounding control failed' }
    $file = Join-Path $temp.FullName 'AmountPrecision.cs'
    $original = Get-Content -LiteralPath $file -Raw
    $rule = 'MidpointRounding.AwayFromZero'
    if ([regex]::Matches($original,[regex]::Escape($rule)).Count -ne 1) {
        throw 'Rounding rule has changed. Review the mutation probe.'
    }
    $original.Replace($rule,'MidpointRounding.ToEven') | Set-Content -LiteralPath $file -Encoding utf8
    dotnet run --project $project -c Release --no-restore -- mutated
    if ($LASTEXITCODE -ne 0) { throw 'Rounding mutation did not reach the expected FIFO assertion' }
} finally {
    $parent = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if ($temp.Parent.FullName -eq $parent -and $temp.Name.StartsWith('CRS.Rounding.')) {
        Remove-Item -LiteralPath $temp.FullName -Recurse -Force
    }
}
