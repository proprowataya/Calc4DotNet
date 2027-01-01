using System.Collections.Immutable;
using System.Diagnostics;
using System.Numerics;
using Calc4DotNet.Core;
using Calc4DotNet.Core.Evaluation;
using Calc4DotNet.Core.Exceptions;
using Calc4DotNet.Core.Execution;
#if !NO_JIT_COMPILER
using Calc4DotNet.Core.ILCompilation;
#endif
using Calc4DotNet.Core.Operators;
using Calc4DotNet.Core.Optimization;
using Calc4DotNet.Core.SyntaxAnalysis;

namespace Calc4DotNet;

internal abstract class Calc4Base<TNumber>
    where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
{
    protected const int Indent = 4;

    protected Setting setting;
    protected CompilationContext context = CompilationContext.Empty;
    protected IEvaluationState<TNumber> state = CreateEvaluationState();

    protected Calc4Base(Setting setting)
    {
        this.setting = setting;
    }

    public abstract void Run();

    protected void Execute(string text)
    {
        try
        {
            // Create a Stopwatch instance
            Stopwatch sw = Stopwatch.StartNew();

            // Compile
            List<IToken> tokens = Lexer.Lex(text, ref context);
            IOperator op = Parser.Parse(tokens, ref context);

            // Optimize
            if (setting.OptimizationMode == OptimizationMode.Eager)
            {
                Optimizer.Optimize<TNumber>(ref op, ref context, OptimizeTarget.All, state.Variables, state.GlobalArray);
            }

            // Generate the low-level module.
            LowLevelModule<TNumber> module = LowLevelCodeGenerator.Generate<TNumber>(op, context, LowLevelCodeGenerationOption.Default);

            // Print detail information of operators and low-level module
            if (setting.Dump)
            {
                PrintDetailInformation(op, context, module);
            }

            // Execute
            TNumber result;
            switch (setting.CompilationMode)
            {
                case CompilationMode.Disabled:
#if !NO_JIT_COMPILER
                case CompilationMode.Tiered:
#endif
                    {
                        // Skip optimization when no user-defined operator needs it.
                        TieredOptimizationOption<TNumber>? optimization = null;
                        if (setting.OptimizationMode == OptimizationMode.Tiered && context.HasUnoptimizedOperators)
                        {
                            optimization = new TieredOptimizationOption<TNumber>(currentModule =>
                            {
                                // Optimize and regenerate operators without restarting the entry point.
                                Optimizer.Optimize<TNumber>(ref op, ref context, OptimizeTarget.UserDefinedOperators);
                                var optimizedModule = LowLevelCodeGenerator.RegenerateUserDefinedOperators(currentModule, context, LowLevelCodeGenerationOption.Default);
                                if (setting.Dump)
                                {
                                    Console.WriteLine("Tiered optimization has been applied to the module.");
                                    PrintDetailInformation(op, context, optimizedModule);
                                }
                                return optimizedModule;
                            });
                        }

                        TieredCompilationOption<TNumber>? compilation = null;
#if !NO_JIT_COMPILER
                        // Skip compilation when there are no user-defined operators.
                        if (setting.CompilationMode == CompilationMode.Tiered && !module.UserDefinedOperators.IsEmpty)
                        {
                            compilation = new TieredCompilationOption<TNumber>(new OperatorCompiler<TNumber>());
                        }
#endif

                        result = LowLevelExecutor.Execute(module, state, optimization, compilation);
                        break;
                    }
#if !NO_JIT_COMPILER
                case CompilationMode.Eager:
                    {
                        ICompiledModule<TNumber> ilModule = ILCompiler.Compile(module);
                        result = ilModule.Run(state);
                        break;
                    }
#endif
                default:
                    throw new InvalidOperationException();
            }

            TimeSpan elapsed = sw.Elapsed;

            // Print
            Console.WriteLine(result);
            Console.WriteLine($"Elapsed: {elapsed}");
            Console.WriteLine();
        }
        catch (Calc4Exception e)
        {
            Console.WriteLine($"Error: {e.Message}");
            Console.WriteLine();
        }
    }

    protected static SimpleEvaluationState<TNumber> CreateEvaluationState()
    {
        return new SimpleEvaluationState<TNumber>(new DefaultVariableSource<TNumber>(),
                                                  new DefaultArraySource<TNumber>(),
                                                  new TextReaderWriterIOService(Console.In, Console.Out));
    }

    private static void PrintDetailInformation(IOperator op, CompilationContext context, LowLevelModule<TNumber> module)
    {
        // Print input and user-defined operators as trees
        Console.WriteLine("Main");
        Console.WriteLine("{");
        PrintTree(op, 1);
        Console.WriteLine("}");
        Console.WriteLine();
        foreach (var implement in context.OperatorImplements)
        {
            Console.WriteLine($"Operator \"{implement.Definition.Name}\"");
            Console.WriteLine("{");
            var resolved = implement as ResolvedOperatorImplement;
            Debug.Assert(resolved is not null);
            PrintTree(resolved.Body, 1);
            Console.WriteLine("}");
            Console.WriteLine();
        }

        // Print low-level operations
        Console.WriteLine("Low-level operation codes");
        Console.WriteLine("{");
        PrintLowLevelOperations(module);
        if (!module.ConstTable.IsDefaultOrEmpty)
        {
            Console.WriteLine("Constants: " + string.Join(", ", module.ConstTable.Select((num, i) => $"[{i}] = {num}")));
        }
        Console.WriteLine("}");
        Console.WriteLine();
    }

    private static void PrintTree(IOperator op, int depth = 0)
    {
        Console.WriteLine(new string(' ', Indent * depth) + op.ToString());
        foreach (var item in op is ParenthesisOperator parenthesis ? (IEnumerable<IOperator>)parenthesis.Operators : op.GetOperands())
        {
            PrintTree(item, depth + 1);
        }
    }

    private static void PrintLowLevelOperations(LowLevelModule<TNumber> module)
    {
        static void Print(ImmutableArray<LowLevelOperation> operations, string name, int maxStackSize, int? operatorIndex = null)
        {
            string header = $"Operator \"{name}\"";
            if (operatorIndex is not null)
            {
                header += $" ({operatorIndex})";
            }

            Console.WriteLine(header);
            Console.WriteLine($"MaxStack: {maxStackSize}");

            for (int i = 0; i < operations.Length; i++)
            {
                LowLevelOperation operation = operations[i];
                Opcode displayOpcode = operation.Opcode switch
                {
                    Opcode.CallUnresolved => Opcode.Call,
                    Opcode.TailCallUnresolved => Opcode.TailCall,
                    _ => operation.Opcode,
                };
                Console.WriteLine($"    {i,-4}: {new LowLevelOperation(displayOpcode, operation.Value)}");
            }
        }

        Print(module.EntryPoint, "Main", module.EntryPointMaxStackSize);
        for (int i = 0; i < module.UserDefinedOperators.Length; i++)
        {
            var userDefinedOperator = module.UserDefinedOperators[i];
            Print(userDefinedOperator.Operations, userDefinedOperator.Definition.Name, userDefinedOperator.MaxStackSize, i);
        }
    }
}
