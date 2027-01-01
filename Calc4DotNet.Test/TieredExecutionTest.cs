using Calc4DotNet.Core;
using Calc4DotNet.Core.Execution;
using Calc4DotNet.Core.ILCompilation;
using Calc4DotNet.Core.Optimization;
using Xunit;
using static Calc4DotNet.Test.TestCommon;

namespace Calc4DotNet.Test;

public class TieredExecutionTest
{
    [Fact]
    public static void TieredExecutionInvokesOptimizerOnce()
    {
        // Compile and prepare the optimization counter.
        var (op, context, module) = CompileGeneric<Int32>("D[id|x|x] 7{id}", null, default);
        int optimizationCount = 0;

        // Use the smallest valid threshold so the short program triggers optimization.
        int result = LowLevelExecutor.Execute(module, CreateEvaluationState<Int32>(""),
            optimization: new(currentModule =>
            {
                optimizationCount++;
                Optimizer.Optimize<Int32>(ref op, ref context, OptimizeTarget.UserDefinedOperators);
                return LowLevelCodeGenerator.RegenerateUserDefinedOperators(currentModule, context, LowLevelCodeGenerationOption.Default);
            }, 1));

        // Check the result and confirm that optimization ran exactly once.
        Assert.Equal(7, result);
        Assert.Equal(1, optimizationCount);
    }

    [Fact]
    public static void TieredExecutionInvokesCompilerOnce()
    {
        // Compile and prepare the recording compiler.
        var (_, _, module) = CompileGeneric<Int32>("D[id|x|x] 7{id}", null, default);
        var compiler = new RecordingOperatorCompiler();

        // Use the smallest valid threshold so the short program triggers compilation.
        int result = LowLevelExecutor.Execute(module, CreateEvaluationState<Int32>(""), compilation: new(compiler, 1));

        // Check the result and confirm that the generated operator was actually invoked.
        Assert.Equal(7, result);
        Assert.Equal(1, compiler.CompilationCount);
        Assert.Equal(1, compiler.InvocationCount);
    }

    [Fact]
    public static void TieredExecutionCompilesOptimizedModuleAndSharesState()
    {
        // Compile a program that shares variables, an array, and input/output across the call.
        // Subtraction makes the order of the two arguments observable.
        const string source =
            """
            D[update|x,y|
                ((L[value]+x-y)S[value])
                ((2@+L[value])->2)
                (IP)
                (L[value]+2@)
            ]
            (10S[value])
            (20->2)
            ((1{update}2)+L[value]+2@+I)
            """;
        var (op, context, module) = CompileGeneric<Int32>(source, null, default);

        // Prepare shared state and record both optimization and compiled execution.
        var state = CreateEvaluationState<Int32>("AB");
        var compiler = new RecordingOperatorCompiler();
        int optimizationCount = 0;
        LowLevelModule<Int32>? optimizedModule = null;

        // Trigger both stages before the first instruction without relying on instruction counts.
        // This checks stage ordering and shared resources, not suspension of active frames.
        int result = LowLevelExecutor.Execute(module, state,
            optimization: new(currentModule =>
            {
                optimizationCount++;
                Optimizer.Optimize<Int32>(ref op, ref context, OptimizeTarget.UserDefinedOperators);
                optimizedModule = LowLevelCodeGenerator.RegenerateUserDefinedOperators(currentModule, context, LowLevelCodeGenerationOption.Default);
                return optimizedModule;
            }, 1),
            compilation: new(compiler, 1));

        // Confirm that compilation received the optimized module and its operator was invoked.
        Assert.Equal(1, optimizationCount);
        Assert.Equal(1, compiler.CompilationCount);
        Assert.NotNull(optimizedModule);
        Assert.Same(optimizedModule, compiler.CompiledModule);
        Assert.Equal(1, compiler.InvocationCount);

        // The compiled call stores 9 and 29, returns 38, and prints A.
        // The interpreted caller reads the updated values and B, producing 38 + 9 + 29 + 66.
        Assert.Equal(142, result);
        Assert.Equal(9, state.Variables["value"]);
        Assert.Equal(29, state.GlobalArray[2]);
        Assert.Equal("A", ((MemoryIOService)state.IOService).GetHistory());
        Assert.Equal(-1, state.IOService.GetChar());
    }

    private sealed class RecordingOperatorCompiler : IOperatorCompiler<Int32>
    {
        private readonly OperatorCompiler<Int32> compiler = new();

        public int CompilationCount { get; private set; }
        public int InvocationCount { get; private set; }
        public LowLevelModule<Int32>? CompiledModule { get; private set; }

        public CompiledOperator<Int32>[] Compile(LowLevelModule<Int32> module)
        {
            var operators = compiler.Compile(module);
            CompilationCount++;
            CompiledModule = module;

            // Record actual calls so interpretation alone cannot satisfy the assertions.
            for (int i = 0; i < operators.Length; i++)
            {
                var compiledOperator = operators[i];
                operators[i] = (arguments, variables, array, ioService) =>
                {
                    InvocationCount++;
                    return compiledOperator(arguments, variables, array, ioService);
                };
            }

            return operators;
        }
    }
}
