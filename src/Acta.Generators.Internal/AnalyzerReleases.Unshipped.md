; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
ACTA0201 | ActaCodes | Error | Invalid code-family declaration
ACTA0202 | ActaCodes | Error | Invalid [Code] value (shape or id outside 0..254)
ACTA0203 | ActaCodes | Error | Duplicate [Code] value (code string or numeric value)
ACTA0204 | ActaCodes | Error | Retired or reserved code identity reuse and invalid reserve declarations
ACTA0401 | ActaSchema | Error | Incomplete schema declaration
ACTA0402 | ActaSchema | Error | Column mapping does not match the CLR type
ACTA0403 | ActaSchema | Error | Column DEFAULT incompatible with kind or allocation
ACTA0501 | ActaProjection | Error | Invalid [DbProjection] materializer shape
