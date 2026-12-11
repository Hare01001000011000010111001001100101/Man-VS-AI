param([Parameter(Mandatory)][string]$GamePath, [switch]$Release)

$ErrorActionPreference = 'Stop'
$data = Join-Path $GamePath 'data_sts2_windows_x86_64'
$out = Join-Path $PSScriptRoot $(if ($Release) { 'build\release' } else { 'build' })
$dll = Join-Path $out 'SpireDuel.dll'
New-Item -ItemType Directory -Path $out -Force | Out-Null

Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll'), (Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll')
[Microsoft.CodeAnalysis.MetadataReference[]]$refs = foreach ($file in Get-ChildItem -LiteralPath $data -Filter '*.dll' -File) {
    if ($file.Name -match '^(sts2|GodotSharp|0Harmony|mscorlib|netstandard|System\..+)\.dll$' -and $file.Name -notlike '*.Native.dll') {
        [Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($file.FullName)
    }
}
$parse = [Microsoft.CodeAnalysis.CSharp.CSharpParseOptions]::Default
if (!$Release) { $parse = $parse.WithPreprocessorSymbols([string[]]@('SPIREDUEL_TESTS')) }
[Microsoft.CodeAnalysis.SyntaxTree[]]$source = foreach ($file in Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src') -Filter '*.cs' -File) {
    if ($Release -and $file.Name -like '*Check.cs') { continue }
    [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($file.FullName), $parse, $file.FullName)
}
$options = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
$options = $options.WithNullableContextOptions([Microsoft.CodeAnalysis.NullableContextOptions]::Enable)
$compilation = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('SpireDuel', $source, $refs, $options)
$buffer = [IO.MemoryStream]::new()
try {
    $result = $compilation.Emit($buffer)
    if (!$result.Success) {
        $result.Diagnostics | Where-Object Severity -eq 'Error' | ForEach-Object ToString | Write-Host
        throw 'SpireDuel 빌드 실패'
    }
    [IO.File]::WriteAllBytes($dll, $buffer.ToArray())
} finally {
    $buffer.Dispose()
}
