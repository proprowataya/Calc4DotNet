using System.Numerics;
using Calc4DotNet.Core;

namespace Calc4DotNet;

internal static class ReplCommand
{
    public const string DumpOff = "#dump off";
    public const string DumpOn = "#dump on";
#if !NO_JIT_COMPILER
    public const string DisabledCompilation = "#compile 0";
    public const string TieredCompilation = "#compile 1";
    public const string EagerCompilation = "#compile 2";
#endif
    public const string DisabledOptimization = "#optimize 0";
    public const string TieredOptimization = "#optimize 1";
    public const string EagerOptimization = "#optimize 2";
    public const string Reset = "#reset";
}

internal class Repl<TNumber> : Calc4Base<TNumber>
    where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
{
    public Repl(Setting setting) : base(setting)
    { }

    public override void Run()
    {
        Console.WriteLine("Calc4 REPL");
        Console.WriteLine($"    Integer type: {setting.NumberType}");
        Console.WriteLine($"    Compilation: {setting.CompilationMode}");
        Console.WriteLine($"    Optimization: {setting.OptimizationMode}");
        Console.WriteLine();

        while (true)
        {
            Console.Write("> ");
            string? text = Console.ReadLine();
            if (text is null)
            {
                break;
            }
            Console.WriteLine();

            switch (text)
            {
                case ReplCommand.DumpOff:
                    setting = setting with { Dump = false };
                    break;
                case ReplCommand.DumpOn:
                    setting = setting with { Dump = true };
                    break;
#if !NO_JIT_COMPILER
                case ReplCommand.DisabledCompilation:
                    setting = setting with { CompilationMode = CompilationMode.Disabled };
                    break;
                case ReplCommand.TieredCompilation:
                    setting = setting with { CompilationMode = CompilationMode.Tiered };
                    break;
                case ReplCommand.EagerCompilation:
                    if (setting.OptimizationMode == OptimizationMode.Tiered)
                    {
                        Console.WriteLine($"Error: Command \"{ReplCommand.EagerCompilation}\" cannot be combined with \"{ReplCommand.TieredOptimization}\". Use \"{ReplCommand.DisabledOptimization}\" or \"{ReplCommand.EagerOptimization}\" first. The command was ignored.");
                        Console.WriteLine();
                        break;
                    }
                    setting = setting with { CompilationMode = CompilationMode.Eager };
                    break;
#endif
                case ReplCommand.DisabledOptimization:
                    setting = setting with { OptimizationMode = OptimizationMode.Disabled };
                    break;
                case ReplCommand.TieredOptimization:
#if !NO_JIT_COMPILER
                    if (setting.CompilationMode == CompilationMode.Eager)
                    {
                        Console.WriteLine($"Error: Command \"{ReplCommand.TieredOptimization}\" cannot be combined with \"{ReplCommand.EagerCompilation}\". Use \"{ReplCommand.DisabledCompilation}\" or \"{ReplCommand.TieredCompilation}\" first. The command was ignored.");
                        Console.WriteLine();
                        break;
                    }
#endif
                    setting = setting with { OptimizationMode = OptimizationMode.Tiered };
                    break;
                case ReplCommand.EagerOptimization:
                    setting = setting with { OptimizationMode = OptimizationMode.Eager };
                    break;
                case ReplCommand.Reset:
                    context = CompilationContext.Empty;
                    state = CreateEvaluationState();
                    break;
                default:
                    Execute(text);
                    break;
            }
        }
    }
}
