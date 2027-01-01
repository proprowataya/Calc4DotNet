using Xunit;
using CompilerArgsParseException = Calc4DotNet.Compiler.CommandLineArgsParseException;
using CompilerArgsParser = Calc4DotNet.Compiler.CommandLineArgsParser;

namespace Calc4DotNet.Test;

public class CompilerCommandLineArgsTest
{
    [Theory]
    [InlineData("", true)]
    [InlineData("-O0", false)]
    [InlineData("-O2", true)]
    public static void CompilerAcceptsOnlySupportedOptimizationModes(string option, bool expectedOptimization)
    {
        string[] arguments = option.Length == 0 ? ["source.txt"] : [option, "source.txt"];
        var result = CompilerArgsParser.Parse(arguments);

        Assert.Equal(expectedOptimization, result.Setting.Optimize);
        Assert.Equal("source.txt", result.SourcePath);
    }

    [Fact]
    public static void CompilerRejectsTieredOptimization()
    {
        Assert.Throws<CompilerArgsParseException>(() => CompilerArgsParser.Parse(["-O1", "source.txt"]));
    }
}
