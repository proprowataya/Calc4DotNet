extern alias Native;
using Xunit;
using NativeApp = Native::Calc4DotNet;

namespace Calc4DotNet.Test;

public class NativeCommandLineArgsTest
{
    [Theory]
    [InlineData("", NativeApp.OptimizationMode.Tiered)]
    [InlineData("-O0", NativeApp.OptimizationMode.Disabled)]
    [InlineData("-O1", NativeApp.OptimizationMode.Tiered)]
    [InlineData("-O2", NativeApp.OptimizationMode.Eager)]
    private static void ParsesOptimizationWithoutCompilation(string arguments, NativeApp.OptimizationMode optimization)
    {
        var result = NativeApp.CommandLineArgsParser.Parse(arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries));

        Assert.Equal(optimization, result.Setting.OptimizationMode);
        Assert.Equal(NativeApp.CompilationMode.Disabled, result.Setting.CompilationMode);
    }

    [Theory]
    [InlineData("-J0")]
    [InlineData("-J1")]
    [InlineData("-J2")]
    public static void RejectsCompilationOptions(string option)
    {
        Assert.Throws<NativeApp.CommandLineArgsParseException>(() => NativeApp.CommandLineArgsParser.Parse([option]));
    }
}
