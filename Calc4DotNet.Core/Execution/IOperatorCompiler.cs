using System.Numerics;

namespace Calc4DotNet.Core.Execution;

// Bridge interpreter calls to compiled user-defined operators.
// The entry point adapts the interpreter's argument span and shared resources
// to a compiled method with individual numeric parameters.
public delegate TNumber CompiledOperator<TNumber>(ReadOnlySpan<TNumber> arguments,
                                                  TNumber[] variables,
                                                  DefaultArraySource<TNumber> array,
                                                  IIOService ioService)
    where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>;

public interface IOperatorCompiler<TNumber>
    where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
{
    // Compile all user-defined operators and return delegates in the module's operator order.
    CompiledOperator<TNumber>[] Compile(LowLevelModule<TNumber> module);
}
