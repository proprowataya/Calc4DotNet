using System.Numerics;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Environments;
using BenchmarkDotNet.Filters;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;
using Calc4DotNet.Core;
using Calc4DotNet.Core.Evaluation;
using Calc4DotNet.Core.Execution;
using Calc4DotNet.Core.ILCompilation;
using Calc4DotNet.Core.Operators;
using Calc4DotNet.Core.Optimization;
using Calc4DotNet.Core.SyntaxAnalysis;
using Perfolizer.Horology;

namespace Calc4DotNet.Benchmark;

internal static class Program
{
    static void Main(string[] args)
    {
        // Start with an empty configuration to register custom columns before the defaults.
        // BenchmarkDotNet uses the first registered column with a given identifier.
        var config = ManualConfig.CreateEmpty();
        config.AddColumnProvider(new FixedPrecisionColumnProvider());
        config.Add(DefaultConfig.Instance);
        config.WithSummaryStyle(SummaryStyle.Default.WithTimeUnit(TimeUnit.Microsecond));
        config.AddFilter(new SimpleFilter(benchmark => !ShouldSkip(benchmark)));

        BenchmarkRunner.Run([typeof(JitBenchmark<Int32>), typeof(JitBenchmark<Int64>),
                             typeof(NativeAotBenchmark<Int32>), typeof(NativeAotBenchmark<Int64>)], config, args);

        static bool ShouldSkip(BenchmarkCase benchmark)
        {
            var name = benchmark.Descriptor.WorkloadMethod.Name;
            var parameters = benchmark.Parameters.Items;

            // Skip interpreted execution of the self-hosted program because it takes too long to benchmark.
            return name is nameof(BenchmarkBase<>.RunInterpreted) or nameof(BenchmarkBase<>.RunTieredInterpreted)
                && parameters.Any(p => p.Value is BenchmarkSource { Name: BenchmarkSource.SelfHostedName });
        }
    }
}

public abstract class BenchmarkBase<TNumber>
    where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
{
    protected enum OptimizationMode
    {
        // Optimize user-defined operators when execution reaches the instruction threshold.
        Tiered,

        // Optimize the entry point and user-defined operators before execution.
        Eager,
    }

    protected enum CompilationMode
    {
        // Interpret the program without compiling it.
        Disabled,

        // Compile user-defined operators when execution reaches the instruction threshold.
        Tiered,

        // Compile the entire module before execution.
        Eager,
    }

    public static BenchmarkSource[] Sources =>
    [
        new("Arithmetic", "1+2"),
        new("Identity", "D[id|x|x] 7{id}"),
        new("Fibonacci38", "D[fib|n|n<=1?n?(n-1){fib}+(n-2){fib}] 38{fib}"),
        new("Count1000", "D[count|n,acc|n==0?{acc}?(n-1){count}({acc}+1)] 1000{count}0"),
        new("Count1000000", "D[count|n,acc|n==0?{acc}?(n-1){count}({acc}+1)] 1000000{count}0"),
        new("Tarai18_12_5", "D[tarai|x,y,z|x <= y ? y ? (((x - 1){tarai}y{tarai}z){tarai}((y - 1){tarai}z{tarai}x){tarai}((z - 1){tarai}x{tarai}y))] 18{tarai}12{tarai}5"),
        new(BenchmarkSource.SelfHostedName,
            SelfHostedProgram.Code,
            SelfHostedProgram.Code + "\0" + "D[fib|n|n <= 1 ? n ? (n - 1){fib} + (n - 2){fib}] 20{fib}"),
    ];

    [ParamsSource(nameof(Sources))]
    public BenchmarkSource? Source { get; set; }

    [Benchmark(Baseline = true)]
    public TNumber RunInterpreted()
    {
        return Run(OptimizationMode.Eager, CompilationMode.Disabled);
    }

    [Benchmark]
    public TNumber RunTieredInterpreted()
    {
        return Run(OptimizationMode.Tiered, CompilationMode.Disabled);
    }

    // Measure parsing, state creation, requested optimization and compilation, and execution together.
    // Each invocation starts fresh without reusing modules or compiled code.
    protected TNumber Run(OptimizationMode optimizationMode, CompilationMode compilationMode)
    {
        // Parse
        CompilationContext context = CompilationContext.Empty;
        List<IToken> tokens = Lexer.Lex(Source!.Code, ref context);
        IOperator op = Parser.Parse(tokens, ref context);

        // Create evaluation state
        var state = new SimpleEvaluationState<TNumber>(new DefaultVariableSource<TNumber>(),
                                                       new DefaultArraySource<TNumber>(),
                                                       new MemoryIOService(Source!.StandardInput));

        // Optimize before execution
        if (optimizationMode == OptimizationMode.Eager)
        {
            Optimizer.Optimize<TNumber>(ref op, ref context, OptimizeTarget.All, state.Variables, state.GlobalArray);
        }

        // Generate low-level code
        LowLevelModule<TNumber> module = LowLevelCodeGenerator.Generate<TNumber>(op, context, LowLevelCodeGenerationOption.Default);

        // Run
        if (compilationMode == CompilationMode.Eager)
        {
            return ILCompiler.Compile(module).Run(state);
        }

        // Skip optimization when no user-defined operator needs it.
        TieredOptimizationOption<TNumber>? optimization = null;
        if (optimizationMode == OptimizationMode.Tiered && context.HasUnoptimizedOperators)
        {
            optimization = new TieredOptimizationOption<TNumber>(currentModule =>
            {
                // Optimize and regenerate operators without restarting the entry point.
                Optimizer.Optimize<TNumber>(ref op, ref context, OptimizeTarget.UserDefinedOperators);
                return LowLevelCodeGenerator.RegenerateUserDefinedOperators(currentModule, context, LowLevelCodeGenerationOption.Default);
            });
        }

        // Skip compilation when there are no user-defined operators.
        TieredCompilationOption<TNumber>? compilation = null;
        if (compilationMode == CompilationMode.Tiered && !module.UserDefinedOperators.IsEmpty)
        {
            compilation = new TieredCompilationOption<TNumber>(new OperatorCompiler<TNumber>());
        }

        return LowLevelExecutor.Execute(module, state, optimization, compilation);
    }
}

public class JitBenchmark<TNumber> : BenchmarkBase<TNumber>
    where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
{
    [Benchmark]
    public TNumber RunCompiled()
    {
        return Run(OptimizationMode.Eager, CompilationMode.Eager);
    }

    [Benchmark]
    public TNumber RunTiered()
    {
        return Run(OptimizationMode.Tiered, CompilationMode.Tiered);
    }
}

[NativeAot]
public class NativeAotBenchmark<TNumber> : BenchmarkBase<TNumber>
    where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
{ }

// Apply the runtime to the selected job so command-line options such as --job Short are preserved.
internal sealed class NativeAotAttribute() : JobMutatorConfigBaseAttribute(
    Job.Default.WithRuntime(NativeAotRuntime.From(Environment.Version)))
{ }

public sealed record BenchmarkSource(string Name, string Code, string StandardInput = "")
{
    internal const string SelfHostedName = "SelfHosted";

    public override string ToString() => Name;
}
