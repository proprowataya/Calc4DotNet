using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Text;
using Calc4DotNet.Compiler;
using Xunit;
using static Calc4DotNet.Test.TestCommon;
using CompilerSetting = Calc4DotNet.Compiler.Setting;

namespace Calc4DotNet.Test;

public class AotCompilerTest
{
    public static readonly object[][] Source =
        (from testCase in TestCases.Values
         from valueType in ValueTypes
         where !testCase.SkipTypes?.Contains(valueType) ?? true
         from optimize in new bool[] { false, true }
         select new object[] { testCase, valueType, optimize })
        .ToArray();

    private static readonly string ExecutingDirectory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;

    [Theory, MemberData(nameof(Source))]
    private static void TestAotCompilation(TestCase testCase, Type valueType, bool optimize)
    {
        /*
         * Compile
         */
        CompilerSetting setting = new CompilerSetting(valueType, optimize);
        string workingDirectory = Path.Join(ExecutingDirectory, Guid.NewGuid().ToString());
        Directory.CreateDirectory(workingDirectory);
        string sourcePath = Path.Join(workingDirectory, $"{Guid.NewGuid()}.txt");
        File.WriteAllText(sourcePath, testCase.Source);
        RunCompilationGeneric(sourcePath, setting, (dynamic)Activator.CreateInstance(valueType)!);

        /*
         * Validate result
         */
        string dllPath = Path.ChangeExtension(sourcePath, "dll");
        using var process = Process.Start(new ProcessStartInfo("dotnet", dllPath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
        });
        if (process is null)
        {
            Assert.Fail("Could not start dotnet process.");
        }
        process.StandardInput.Write(testCase.StandardInput);
        process.StandardInput.Close();
        string result = process.StandardOutput.ReadToEnd();
        string expected = testCase.ExpectedConsoleOutput + testCase.ExpectedValue.ToString() + Environment.NewLine;
        Assert.Equal(expected, result);
    }

    private static void RunCompilationGeneric<TNumber>(string sourcePath, CompilerSetting setting, TNumber dummy)
        where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
    {
        CompilerImplementation.Run<TNumber>(sourcePath, setting);
    }
}
