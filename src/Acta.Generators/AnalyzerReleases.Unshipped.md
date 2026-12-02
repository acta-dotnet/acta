; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
ACTA0101 | Acta | Error | Duplicate [Job] name within the manifest
ACTA0102 | Acta | Error | Invalid [Job] name (kebab-case, max 128, sys. prefix reserved for system)
ACTA0103 | Acta | Error | Invalid handler signature (per-variant message)
ACTA0104 | Acta | Warning | Duplicate input type; typed enqueue cannot route uniquely
ACTA0105 | Acta | Error | Invalid [Job] policy value (duration, bounds, undefined code)
ACTA0106 | Acta | Warning | Duplicate contract member name; colliding members are omitted
ACTA0107 | Acta | Error | Several input parameters (a generated JSON input record) where the AOT analyzer runs
ACTA0108 | Acta | Warning | A schedule faster than once a minute on a job that states no EventRecording (and, per occurrence, no JobRetention)
ACTA0121 | Acta | Error | Invalid [Schedule] declaration
ACTA0122 | Acta | Error | Invalid schedule expression (cron, or a positive interval of days or less)
ACTA0123 | Acta | Error | Scheduled input has no accessible parameterless constructor
ACTA0124 | Acta | Error | Invalid [Schedule] policy value (MaxOutstanding below 1, undefined FullBehavior or MisfireStrategy)
ACTA0125 | Acta | Error | MaxOutstanding other than 1 on a Permanent definition's schedule
ACTA0126 | Acta | Error | Incomplete [Schedule] expiration (ExpireAfter without ExpireAction or the reverse, zero, undefined action)
ACTA0127 | Acta | Error | Incomplete [Schedule] source (expression and Calendar, neither, blank or invalid calendar name)
ACTA0129 | Acta | Error | Incomplete [Schedule] bounds (a bound that is not a UTC instant, or a start not earlier than the end)
ACTA0131 | Acta | Error | Invalid [JobPayloadFormatDeclaration]
ACTA0132 | Acta | Error | Invalid [Job] payload-format usage (Format vs InputFormat/ResultFormat, ResultFormat on void, unknown name)
ACTA0142 | Acta | Error | Invalid Acta duration unit (uppercase or calendar unit)
ACTA0151 | Acta | Warning | A catch that can take a wait's, sleep's, reschedule's or pause's control flow
ACTA0152 | Acta | Error | A name a handler records (step, variable, signal, timer, child) that can never be valid
ACTA0153 | Acta | Error | Invalid [JobNamespace] name on the assembly or a class (dotted kebab-case, max 64, sys reserved)
ACTA0154 | Acta | Error | A project with [Job] methods and no [JobNamespace] on its assembly or a job's class
ACTA0155 | Acta | Error | A job's class without [JobNamespace] in a project whose assembly declares none, beside classes that do
ACTA0156 | Acta | Error | Two namespaces of one project whose manifest type names differ at most in case
ACTA0201 | ActaCodes | Error | Invalid code-family declaration
ACTA0202 | ActaCodes | Error | Invalid [Code] value (shape or id outside 0..254)
ACTA0203 | ActaCodes | Error | Duplicate [Code] value (code string or numeric value)
ACTA0204 | ActaCodes | Error | Retired or reserved code identity reuse and invalid reserve declarations
ACTA0401 | ActaSchema | Error | Incomplete schema declaration
ACTA0402 | ActaSchema | Error | Column mapping does not match the CLR type
ACTA0403 | ActaSchema | Error | Column DEFAULT incompatible with kind or allocation
ACTA0501 | ActaProjection | Error | Invalid [DbProjection] materializer shape
