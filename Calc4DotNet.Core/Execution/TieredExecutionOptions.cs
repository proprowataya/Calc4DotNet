using System.Numerics;

namespace Calc4DotNet.Core.Execution;

// Configure optimization of user-defined operators during execution.
public sealed record TieredOptimizationOption<TNumber>
    where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
{
    public const int DefaultStepThreshold = 10000;

    // Optimize user-defined operators in the current module and return a replacement module.
    // The delegate must preserve the entry point, existing constant and variable indices, and operator order.
    public Func<LowLevelModule<TNumber>, LowLevelModule<TNumber>> OptimizeModule { get; init; }

    // Apply optimization immediately before executing the instruction with this number.
    // Instructions are numbered from one at the start of execution.
    public int StepThreshold { get; init; }

    public TieredOptimizationOption(Func<LowLevelModule<TNumber>, LowLevelModule<TNumber>> optimizeModule,
                                    int stepThreshold = DefaultStepThreshold)
    {
        OptimizeModule = optimizeModule;
        StepThreshold = stepThreshold;
    }
}

// Configure compilation of user-defined operators during execution.
public sealed record TieredCompilationOption<TNumber>
    where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
{
    // This threshold must be greater than the default optimization threshold
    // so the interpreter can run optimized operators before compilation.
    public const int DefaultStepThreshold = 20000;

    // Compile the current module's user-defined operators when execution reaches the compilation threshold.
    public IOperatorCompiler<TNumber> Compiler { get; init; }

    // Apply compilation immediately before executing the instruction with this number.
    // Instructions are numbered from one at the start of execution.
    // When optimization is enabled, this threshold must be at least its threshold.
    public int StepThreshold { get; init; }

    public TieredCompilationOption(IOperatorCompiler<TNumber> compiler,
                                   int stepThreshold = DefaultStepThreshold)
    {
        Compiler = compiler;
        StepThreshold = stepThreshold;
    }
}
