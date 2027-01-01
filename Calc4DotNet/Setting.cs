namespace Calc4DotNet;

internal enum CompilationMode
{
    // Interpret the program without compiling it.
    Disabled,

#if !NO_JIT_COMPILER
    // Compile user-defined operators when execution reaches the instruction threshold.
    Tiered,

    // Compile the entire module before execution.
    Eager,
#endif
}

internal enum OptimizationMode
{
    // Execute without optimization.
    Disabled,

    // Optimize user-defined operators when execution reaches the instruction threshold.
    Tiered,

    // Optimize the entry point and user-defined operators before execution.
    Eager,
}

internal sealed record Setting(Type NumberType, CompilationMode CompilationMode, OptimizationMode OptimizationMode, bool Dump);
