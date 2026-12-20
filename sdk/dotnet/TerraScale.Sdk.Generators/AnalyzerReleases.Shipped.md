; Shipped analyzer releases
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

## Release 0.2.0

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
TSDK001 | TerraScale.Sdk | Warning | Open generic document type cannot be discovered automatically
TSDK002 | TerraScale.Sdk | Warning | Document type is not accessible to generated codec
TSDK003 | TerraScale.Sdk | Warning | Document type shape is not supported by generated codec
TSDK004 | TerraScale.Sdk | Warning | Duplicate JSON property name on document type
