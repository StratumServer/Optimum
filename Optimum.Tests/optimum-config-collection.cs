using Xunit;

// Tests in this collection change process-wide OptimumConfig values and reset every OptimumDiagnostics counter,
// so they must not run while any other test class records or reads those values.
[CollectionDefinition("OptimumConfig", DisableParallelization = true)]
public sealed class OptimumConfigCollection { }
