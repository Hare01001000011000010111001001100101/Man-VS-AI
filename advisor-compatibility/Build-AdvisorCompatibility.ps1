param([Parameter(Mandatory)][string]$GamePath,[Parameter(Mandatory)][string]$Repo,
      [Parameter(Mandatory)][string]$CecilPath,[Parameter(Mandatory)][string]$Output)
$ErrorActionPreference='Stop'
Add-Type -Path $CecilPath,(Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll'),(Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll')
$game=Join-Path $GamePath 'data_sts2_windows_x86_64'
$publicized=Join-Path (Split-Path $Output) 'sts2.compile-ref.dll'
$resolver=[Mono.Cecil.DefaultAssemblyResolver]::new()
$resolver.AddSearchDirectory($game)
$params=[Mono.Cecil.ReaderParameters]::new()
$params.AssemblyResolver=$resolver
$reader=[Mono.Cecil.AssemblyDefinition]::ReadAssembly((Join-Path $game 'sts2.dll'),$params)
function Set-GameReferenceVisibility($t) {
 if ($t.IsNested) { $t.IsNestedPublic=$true } else { $t.IsPublic=$true }
 foreach ($f in $t.Fields) { $f.IsPublic=$true }
 foreach ($m in $t.Methods) { $m.IsPublic=$true }
 foreach ($inner in $t.NestedTypes) { Set-GameReferenceVisibility $inner }
}
foreach ($t in $reader.MainModule.Types) { if ($t.Name -ne '<Module>') { Set-GameReferenceVisibility $t } }
$reader.Write($publicized)
$reader.Dispose()
[Microsoft.CodeAnalysis.MetadataReference[]]$references = @(
 [Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($publicized)
 foreach ($f in Get-ChildItem -LiteralPath $game -File -Filter '*.dll') {
   if ($f.Name -match '^(GodotSharp|0Harmony|mscorlib|netstandard|Microsoft\.Win32\.Primitives|System\..+)\.dll$' -and $f.Name -notlike '*.Native.dll') {
     [Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($f.FullName)
   }
 }
)
$roots='HostSrc','Shim','src' | ForEach-Object { Join-Path $Repo "mod/$_" }
[Microsoft.CodeAnalysis.SyntaxTree[]]$sources = foreach ($f in Get-ChildItem -LiteralPath $roots -Recurse -File -Filter '*.cs') {
 [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($f.FullName),
  [Microsoft.CodeAnalysis.CSharp.CSharpParseOptions]::Default, $f.FullName)
}
$options=[Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
$options=$options.WithAllowUnsafe($true).WithOptimizationLevel([Microsoft.CodeAnalysis.OptimizationLevel]::Release)
$c=[Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('SpireAdvisor',$sources,$references,$options)
$stream=[IO.MemoryStream]::new()
try {
 $r=$c.Emit($stream)
 if (!$r.Success) {
  $r.Diagnostics | Where-Object Severity -eq Error | ForEach-Object ToString
  throw 'Compatibility adapter failed to build.'
 }
 [IO.File]::WriteAllBytes($Output,$stream.ToArray())
} finally { $stream.Dispose() }
