; Shipped analyzer releases
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

## Release 1.0.0

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
ACTA0101 | Acta | Error | Duplicate [Job] name within the manifest
ACTA0102 | Acta | Error | Invalid [Job] name (kebab-case, max 128, sys. prefix reserved for system)
ACTA0103 | Acta | Error | Invalid handler signature (per-variant message)
ACTA0104 | Acta | Warning | Duplicate input type; typed enqueue cannot route uniquely
ACTA0105 | Acta | Error | Invalid [Job] policy value (duration, bounds, undefined code)
ACTA0106 | Acta | Warning | Duplicate contract member name; colliding members are omitted
ACTA0108 | Acta | Warning | A schedule faster than once a minute on a job that states no EventRecording (and, per occurrence, no Retention)
ACTA0121 | Acta | Error | Invalid [Schedule] declaration
ACTA0122 | Acta | Error | Invalid schedule expression (cron, or a positive interval of days or less)
ACTA0123 | Acta | Error | Scheduled input has no accessible parameterless constructor
ACTA0124 | Acta | Error | Invalid [Schedule] policy value (MaxOutstanding below 1, undefined FullBehavior or MisfireStrategy, or non-IANA TimeZoneId)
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
ACTA0157 | Acta | Warning | An awaited or unawaited wait, child, or map call whose outcome is discarded without checking or throwing
ACTA0158 | Acta | Warning | A step, a sleep or a signal wait in a loop or an iteration's lambda whose name is the same on every pass
ACTA0159 | Acta | Error | A type the project declares in its root namespace under a generated manifest's name

## Release 1.0.1

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
ACTA0160 | Acta | Warning | A step of one name that reads its idempotency key in a permanent job that resets its state
ACTA0161 | Acta | Warning | A new GUID, the clock, a random number, the execution number or the worker id written into a durable name or a key discriminator

## Release 1.0.2

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
ACTA0162 | Acta | Warning | A durable wait of a job's context handed to Task.WhenAny

## Release 1.1.0

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
ACTA0163 | Acta | Error | A step's result or a get-or-set variable whose type is object, dynamic or a job handle

## Release 1.2.0

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
ACTA0164 | Acta | Error | A using or await using on the connection, the transaction or a context a step answers
ACTA0165 | Acta | Error | An asynchronous enqueue options builder
