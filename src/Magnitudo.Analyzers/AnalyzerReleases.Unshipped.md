; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|--------------------
QNT006 | DimensionalAnalysis | Error | Argument must be dimensionless
QNT007 | DimensionalAnalysis | Disabled | Unchecked quantity
QNT008 | DimensionalAnalysis | Error | Incompatible quantity cast
QNT009 | DimensionalAnalysis | Warning | Public quantity needs an attribute
QNT010 | DimensionalAnalysis | Warning | Quantity differs from base member
