using Xunit;

namespace Calc4DotNet.Test;

public class CommandLineArgsTest
{
    [Fact]
    public static void ParsesDefaultSettings()
    {
        var result = CommandLineArgsParser.Parse([]);

        Assert.Equal(new Setting(typeof(Int64), CompilationMode.Tiered, OptimizationMode.Tiered, false), result.Setting);
        Assert.Empty(result.SourcePaths);
        Assert.False(result.PrintHelp);
    }

    [Theory]
    [InlineData("-O0", OptimizationMode.Disabled, CompilationMode.Tiered)]
    [InlineData("-O1", OptimizationMode.Tiered, CompilationMode.Tiered)]
    [InlineData("-O2", OptimizationMode.Eager, CompilationMode.Tiered)]
    [InlineData("-J0", OptimizationMode.Tiered, CompilationMode.Disabled)]
    [InlineData("-J1", OptimizationMode.Tiered, CompilationMode.Tiered)]
    [InlineData("-O0 -J0", OptimizationMode.Disabled, CompilationMode.Disabled)]
    [InlineData("-O0 -J2", OptimizationMode.Disabled, CompilationMode.Eager)]
    [InlineData("-O2 -J0", OptimizationMode.Eager, CompilationMode.Disabled)]
    [InlineData("-O2 -J2", OptimizationMode.Eager, CompilationMode.Eager)]
    [InlineData("-J2 -O2", OptimizationMode.Eager, CompilationMode.Eager)]
    [InlineData("-J2 -J1", OptimizationMode.Tiered, CompilationMode.Tiered)]
    [InlineData("-J2 -O2 -O0", OptimizationMode.Disabled, CompilationMode.Eager)]
    private static void ParsesIndependentModesAndResolvesRepeatedOptions(string arguments,
                                                                         OptimizationMode optimization,
                                                                         CompilationMode compilation)
    {
        var result = CommandLineArgsParser.Parse(arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries));

        Assert.Equal(optimization, result.Setting.OptimizationMode);
        Assert.Equal(compilation, result.Setting.CompilationMode);
    }

    [Theory]
    [InlineData("-J2")]
    [InlineData("-O1 -J2")]
    [InlineData("-O2 -J2 -O1")]
    public static void RejectsEagerCompilationWithTieredOptimization(string arguments)
    {
        Assert.Throws<CommandLineArgsParseException>(() => CommandLineArgsParser.Parse(arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
    }

    [Fact]
    public static void RejectsUnknownOption()
    {
        Assert.Throws<CommandLineArgsParseException>(() => CommandLineArgsParser.Parse(["--unknown"]));
    }

    [Fact]
    public static void ParsesInputFilesAndDisplayOptions()
    {
        var result = CommandLineArgsParser.Parse(["--dump", "--help", "first.calc", "second.calc"]);

        Assert.True(result.Setting.Dump);
        Assert.True(result.PrintHelp);
        Assert.Equal(["first.calc", "second.calc"], result.SourcePaths);
    }
}
