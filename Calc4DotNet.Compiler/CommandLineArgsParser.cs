using System.Numerics;

namespace Calc4DotNet.Compiler;

internal static class CommandLineArgs
{
    public const string Help = "--help";
    public const string IntegerSize = "--size";
    public const string IntegerSizeShort = "-s";
    public const string DisabledOptimization = "-O0";
    // Tiered optimization is unsupported. This option is used only to report an error.
    public const string TieredOptimization = "-O1";
    public const string EagerOptimization = "-O2";
    public const string InfinitePrecisionInteger = "inf";
}

internal static class CommandLineArgsParser
{
    private const string HelpText =
$@"Calc4 Compiler

Calc4DotNet.Compiler [options] [files]

Options:
{CommandLineArgs.IntegerSize}|{CommandLineArgs.IntegerSizeShort} <size>
    Specify the size of integer
    size: 32, 64 (default), 128, inf (meaning infinite-precision or arbitrary-precision)
{CommandLineArgs.DisabledOptimization}
    Disable optimization
{CommandLineArgs.EagerOptimization}
    Enable optimization (default)

Tiered optimization ({CommandLineArgs.TieredOptimization}) is not supported by this compiler.";

    public static string GetHelp() => HelpText;

    public static (Setting Setting, string? SourcePath, bool PrintHelp) Parse(string[] args)
    {
        Type numberType = typeof(Int64);
        bool optimize = true;
        string? sourcePath = null;
        bool printHelp = false;

        for (var i = 0; i < args.Length; i++)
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
                case CommandLineArgs.DisabledOptimization:
                    optimize = false;
                    break;
                case CommandLineArgs.TieredOptimization:
                    throw new CommandLineArgsParseException($"Option \"{args[i]}\" is not supported by this compiler.");
                case CommandLineArgs.EagerOptimization:
                    optimize = true;
                    break;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        throw new CommandLineArgsParseException($"Option \"{args[i]}\" is not supported.");
                    }
                    if (sourcePath is not null)
                    {
                        throw new CommandLineArgsParseException("Multiple source files are not allowed.");
                    }
                    sourcePath = args[i];
                    break;
            }
        }

        if (sourcePath is null && !printHelp)
        {
            throw new CommandLineArgsParseException("Specify a source code file to be compiled.");
        }

        return (new Setting(numberType, optimize), sourcePath, printHelp);
    }
}

internal sealed class CommandLineArgsParseException : Exception
{
    public CommandLineArgsParseException(string message) : base(message)
    { }
}
