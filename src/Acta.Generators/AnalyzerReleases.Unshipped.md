; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
ACTA0160 | Acta | Warning | A step of one name that reads its idempotency key in a permanent job that resets its state
ACTA0161 | Acta | Warning | A new GUID, the clock, a random number, the execution number or the worker id written into a durable name or a key discriminator
