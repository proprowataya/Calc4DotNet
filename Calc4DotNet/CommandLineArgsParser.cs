using System.Numerics;

namespace Calc4DotNet;

internal static class CommandLineArgs
{
    public const string Help = "--help";
    public const string IntegerSize = "--size";
    public const string IntegerSizeShort = "-s";
#if !NO_JIT_COMPILER
    public const string DisabledCompilation = "-J0";
    public const string TieredCompilation = "-J1";
    public const string EagerCompilation = "-J2";
#endif
    public const string DisabledOptimization = "-O0";
    public const string TieredOptimization = "-O1";
    public const string EagerOptimization = "-O2";
    public const string DumpProgram = "--dump";
    public const string InfinitePrecisionInteger = "inf";
}

internal static class CommandLineArgsParser
{
    private const string HelpText =
$@"Calc4 REPL

Calc4DotNet [options] [files]

Options:
{CommandLineArgs.IntegerSize}|{CommandLineArgs.IntegerSizeShort} <size>
    Specify the size of integer
    size: 32, 64 (default), 128, inf (meaning infinite-precision or arbitrary-precision)
" +
#if !NO_JIT_COMPILER
$@"{CommandLineArgs.DisabledCompilation}
    Disable JIT compilation
{CommandLineArgs.TieredCompilation}
    Perform JIT compilation during execution as needed (default)
{CommandLineArgs.EagerCompilation}
    Perform JIT compilation before execution
    Requires {CommandLineArgs.DisabledOptimization} or {CommandLineArgs.EagerOptimization}. The default {CommandLineArgs.TieredOptimization} cannot be combined with {CommandLineArgs.EagerCompilation}.
" +
#endif
$@"{CommandLineArgs.DisabledOptimization}
    Disable optimization
{CommandLineArgs.TieredOptimization}
    Optimize during execution as needed (default)
{CommandLineArgs.EagerOptimization}
    Optimize before execution
{CommandLineArgs.DumpProgram}
    Dump the program structures before execution and after tiered optimization

During the Repl mode, the following commands are available:
    {ReplCommand.DumpOff}
    {ReplCommand.DumpOn} (equivalent to {CommandLineArgs.DumpProgram})
" +
#if !NO_JIT_COMPILER
$@"    {ReplCommand.DisabledCompilation} (equivalent to {CommandLineArgs.DisabledCompilation})
    {ReplCommand.TieredCompilation} (equivalent to {CommandLineArgs.TieredCompilation})
    {ReplCommand.EagerCompilation} (equivalent to {CommandLineArgs.EagerCompilation})
        Cannot be combined with {ReplCommand.TieredOptimization}.
" +
#endif
$@"    {ReplCommand.DisabledOptimization} (equivalent to {CommandLineArgs.DisabledOptimization})
    {ReplCommand.TieredOptimization} (equivalent to {CommandLineArgs.TieredOptimization})
" +
#if !NO_JIT_COMPILER
$@"        Cannot be combined with {ReplCommand.EagerCompilation}.
" +
#endif
$@"    {ReplCommand.EagerOptimization} (equivalent to {CommandLineArgs.EagerOptimization})
    {ReplCommand.Reset}";

    public static string GetHelp() => HelpText;

    public static (Setting Setting, string[] SourcePaths, bool PrintHelp) Parse(string[] args)
    {
        Type numberType = typeof(Int64);
        CompilationMode compilationMode =
#if !NO_JIT_COMPILER
            CompilationMode.Tiered;
#else
            CompilationMode.Disabled;
#endif
        OptimizationMode optimizationMode = OptimizationMode.Tiered;
        bool dump = false;
        List<string> sourcePaths = [];
        bool printHelp = false;

        for (int i = 0; i < args.Length; i++)
        {
            string GetNextArgument()
            {
                if (i + 1 >= args.Length)
                {
                    throw new CommandLineArgsParseException($"Option \"{args[i]}\" requires an argument.");
                }

                return args[++i];
            }

            switch (args[i])
            {
                case CommandLineArgs.Help:
                    printHelp = true;
                    break;
                case CommandLineArgs.IntegerSize:
                case CommandLineArgs.IntegerSizeShort:
                    numberType = GetNextArgument() switch
                    {
                        "32" => typeof(Int32),
                        "64" => typeof(Int64),
                        "128" => typeof(Int128),
                        CommandLineArgs.InfinitePrecisionInteger => typeof(BigInteger),
                        var arg => throw new CommandLineArgsParseException($"Type \"{arg}\" is not supported."),
                    };
                    break;
#if !NO_JIT_COMPILER
                case CommandLineArgs.DisabledCompilation:
                    compilationMode = CompilationMode.Disabled;
                    break;
                case CommandLineArgs.TieredCompilation:
                    compilationMode = CompilationMode.Tiered;
                    break;
                case CommandLineArgs.EagerCompilation:
                    compilationMode = CompilationMode.Eager;
                    break;
#endif
                case CommandLineArgs.DisabledOptimization:
                    optimizationMode = OptimizationMode.Disabled;
                    break;
                case CommandLineArgs.TieredOptimization:
                    optimizationMode = OptimizationMode.Tiered;
                    break;
                case CommandLineArgs.EagerOptimization:
                    optimizationMode = OptimizationMode.Eager;
                    break;
                case CommandLineArgs.DumpProgram:
                    dump = true;
                    break;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        throw new CommandLineArgsParseException($"Option \"{args[i]}\" is not supported.");
                    }
                    sourcePaths.Add(args[i]);
                    break;
            }
        }

#if !NO_JIT_COMPILER
        // Validate the final combination after later arguments have overridden earlier settings.
        if (compilationMode == CompilationMode.Eager && optimizationMode == OptimizationMode.Tiered)
        {
            throw new CommandLineArgsParseException($"Options \"{CommandLineArgs.TieredOptimization}\" and \"{CommandLineArgs.EagerCompilation}\" cannot be combined. Use \"{CommandLineArgs.DisabledOptimization}\" or \"{CommandLineArgs.EagerOptimization}\" with \"{CommandLineArgs.EagerCompilation}\".");
        }
#endif

        return (new Setting(numberType, compilationMode, optimizationMode, dump), sourcePaths.ToArray(), printHelp);
    }
}

internal sealed class CommandLineArgsParseException : Exception
{
    public CommandLineArgsParseException(string message) : base(message)
    { }
}
