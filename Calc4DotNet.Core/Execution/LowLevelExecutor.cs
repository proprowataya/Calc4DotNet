using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Calc4DotNet.Core.Evaluation;

namespace Calc4DotNet.Core.Execution;

public static class LowLevelExecutor
{
    private const int InitialPtrStackCapacity = 16;
    private const int MaxStackCapacity = 1 << 20;

    // Interpret the program and optionally optimize and compile user-defined operators
    // when execution reaches the configured instruction thresholds.
    // The entry point remains interpreted, and active operator frames can continue executing.
    //
    // Execution stages:
    //
    //   Interpretation
    //       | TieredOptimizationOption<TNumber>.StepThreshold
    //       v
    //   Interpretation with optimized operator calls
    //       | TieredCompilationOption<TNumber>.StepThreshold
    //       v
    //   Interpretation with compiled operator calls
    //
    // Both thresholds use the instruction count from the start of execution.
    // Passing null for optimization skips the optimization stage.
    // Passing null for compilation skips the compilation stage.

    public static TNumber Execute<TNumber>(LowLevelModule<TNumber> module,
                                           IEvaluationState<TNumber> state,
                                           TieredOptimizationOption<TNumber>? optimization = null,
                                           TieredCompilationOption<TNumber>? compilation = null)
        where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
    {
        // Validate options and ensure optimization runs before compilation.
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(state);
        if (optimization is not null)
        {
            ArgumentNullException.ThrowIfNull(optimization.OptimizeModule);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(optimization.StepThreshold);
        }
        if (compilation is not null)
        {
            ArgumentNullException.ThrowIfNull(compilation.Compiler);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(compilation.StepThreshold);
            if (optimization is not null && compilation.StepThreshold < optimization.StepThreshold)
            {
                throw new ArgumentException("Compilation cannot precede optimization.", nameof(compilation));
            }
        }

        // Load variable values from IEvaluationState.
        TNumber[] variables = new TNumber[module.Variables.Length];
        for (int i = 0; i < variables.Length; i++)
        {
            variables[i] = state.Variables[module.Variables[i]];
        }

        if (state.GlobalArray is not DefaultArraySource<TNumber> array)
        {
            throw new InvalidOperationException($"LowLevelExecutor only supports {nameof(DefaultArraySource<TNumber>)}, but {state.GlobalArray.GetType()} was given.");
        }

        TNumber result = ExecuteCore(module, variables, array, state.IOService, optimization, compilation);

        // Store variable values in IEvaluationState.
        for (int i = 0; i < variables.Length; i++)
        {
            state.Variables[module.Variables[i]] = variables[i];
        }

        return result;
    }

    private static TNumber ExecuteCore<TNumber>(LowLevelModule<TNumber> module,
                                                TNumber[] variables,
                                                DefaultArraySource<TNumber> array,
                                                IIOService ioService,
                                                TieredOptimizationOption<TNumber>? optimization,
                                                TieredCompilationOption<TNumber>? compilation)
        where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
    {
        var execution = new InterpreterState<TNumber>(module, variables, array, ioService);

        if (optimization is not null)
        {
            // Interpret until the optimization threshold.
            if (optimization.StepThreshold > 1)
            {
                TNumber result = Run<TNumber, WithStepLimit, WithoutCompiledCalls>(ref execution, optimization.StepThreshold - 1, null);
                if (execution.Completed)
                {
                    return result;
                }
            }

            // Apply optimization while preserving active interpreter frames.
            OptimizeAndAppendOperators(ref execution.Module,
                                       ref execution.Operations,
                                       out execution.MaxStackSizes,
                                       out execution.LocalFrameSizes,
                                       optimization.OptimizeModule);
        }

        if (compilation is not null)
        {
            // Interpret the remaining instructions before the compilation threshold.
            long remainingSteps = optimization is null ? compilation.StepThreshold - 1
                                                       : compilation.StepThreshold - optimization.StepThreshold;

            if (remainingSteps > 0)
            {
                TNumber result = Run<TNumber, WithStepLimit, WithoutCompiledCalls>(ref execution, remainingSteps, null);
                if (execution.Completed)
                {
                    return result;
                }
            }

            // Compile operators and continue with compiled calls to completion.
            var compiledOperators = CompileOperators(execution.Module, execution.Operations, compilation);
            return Run<TNumber, WithoutStepLimit, WithCompiledCalls>(ref execution, 0, compiledOperators);
        }
        else
        {
            // Continue interpreting to completion.
            return Run<TNumber, WithoutStepLimit, WithoutCompiledCalls>(ref execution, 0, null);
        }
    }

    // With a step limit, the return value is valid only when execution.Completed is true.
    // Without a step limit, Run returns the final result.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static TNumber Run<TNumber, TStepLimit, TCompiledCalls>(ref InterpreterState<TNumber> execution,
                                                                    long remainingSteps,
                                                                    CompiledOperator<TNumber>[]? compiledOperators)
        where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
        where TStepLimit : struct
        where TCompiledCalls : struct
    {
        if (typeof(TStepLimit) == typeof(WithStepLimit) && remainingSteps == 0)
        {
            return TNumber.Zero;
        }

        // Load the instruction data and shared evaluation resources.
        LowLevelModule<TNumber> module = execution.Module;
        LowLevelOperation[] operations = execution.Operations;
        int[] maxStackSizes = execution.MaxStackSizes;
        int[] localFrameSizes = execution.LocalFrameSizes;
        TNumber[] variables = execution.Variables;
        DefaultArraySource<TNumber> array = execution.Array;
        IIOService ioService = execution.IOService;
        ref LowLevelOperation firstOperation = ref MemoryMarshal.GetArrayDataReference(operations);
        ref int firstStackSizes = ref MemoryMarshal.GetArrayDataReference(maxStackSizes);
        ref int firstLocalFrameSizes = ref MemoryMarshal.GetArrayDataReference(localFrameSizes);

        // Set up stack references and the instruction position from execution indices.
        TNumber[] stack = execution.Stack;
        int[] ptrStack = execution.PtrStack;
        ref TNumber stackBegin = ref MemoryMarshal.GetArrayDataReference(stack);
        ref TNumber stackEnd = ref Unsafe.Add(ref stackBegin, stack.Length - 1);
        ref TNumber top = ref Unsafe.Add(ref stackBegin, execution.TopIndex);
        ref TNumber bottom = ref Unsafe.Add(ref stackBegin, execution.BottomIndex);
        ref int ptrStackBegin = ref MemoryMarshal.GetArrayDataReference(ptrStack);
        ref int ptrTop = ref Unsafe.Add(ref ptrStackBegin, execution.PtrTopIndex);
        ref int ptrStackEnd = ref Unsafe.Add(ref ptrStackBegin, ptrStack.Length - 1);
        ref TNumber firstVariable = ref MemoryMarshal.GetArrayDataReference(variables);
        ref LowLevelOperation op = ref Unsafe.Add(ref firstOperation, execution.OperationIndex);

        // Shared call and return temporaries for CallJit, TailCallJit, and Return.
        // TailCallJit passes these values to the ReturnFromOperator label in Return.
        TNumber returnValue;
        int numOperands;

        while (true)
        {
            VerifyRange(operations, ref op);

            if (typeof(TStepLimit) == typeof(WithStepLimit) && remainingSteps-- == 0)
            {
                break;
            }

            switch (op.Opcode)
            {
                case Opcode.Push:
                    VerifyRange(stack, ref top);
                    top = TNumber.Zero;
                    top = ref Unsafe.Add(ref top, 1);
                    break;
                case Opcode.Pop:
                    top = ref Unsafe.Add(ref top, -1);
                    break;
                case Opcode.LoadConst:
                    VerifyRange(stack, ref top);
                    top = TNumber.CreateTruncating(op.Value);
                    top = ref Unsafe.Add(ref top, 1);
                    break;
                case Opcode.LoadConstTable:
                    VerifyRange(stack, ref top);
                    top = module.ConstTable[op.Value];
                    top = ref Unsafe.Add(ref top, 1);
                    break;
                case Opcode.LoadArg:
                    VerifyRange(stack, ref top);
                    top = Unsafe.Add(ref bottom, -op.Value);
                    top = ref Unsafe.Add(ref top, 1);
                    break;
                case Opcode.StoreArg:
                    top = ref Unsafe.Add(ref top, -1);
                    VerifyRange(stack, ref top);
                    VerifyRange(stack, ref Unsafe.Add(ref bottom, -op.Value));
                    Unsafe.Add(ref bottom, -op.Value) = top;
                    break;
                case Opcode.LoadLocal:
                    VerifyRange(stack, ref Unsafe.Add(ref bottom, op.Value));
                    VerifyRange(stack, ref top);
                    top = Unsafe.Add(ref bottom, op.Value);
                    top = ref Unsafe.Add(ref top, 1);
                    break;
                case Opcode.StoreLocal:
                    top = ref Unsafe.Add(ref top, -1);
                    VerifyRange(stack, ref top);
                    VerifyRange(stack, ref Unsafe.Add(ref bottom, op.Value));
                    Unsafe.Add(ref bottom, op.Value) = top;
                    break;
                case Opcode.LoadVariable:
                    VerifyRange(variables, ref Unsafe.Add(ref firstVariable, op.Value));
                    top = Unsafe.Add(ref firstVariable, op.Value);
                    top = ref Unsafe.Add(ref top, 1);
                    break;
                case Opcode.StoreVariable:
                    VerifyRange(stack, ref Unsafe.Add(ref top, -1));
                    VerifyRange(variables, ref Unsafe.Add(ref firstVariable, op.Value));
                    Unsafe.Add(ref firstVariable, op.Value) = Unsafe.Add(ref top, -1);
                    break;
                case Opcode.LoadArrayElement:
                    VerifyRange(stack, ref Unsafe.Add(ref top, -1));
                    Unsafe.Add(ref top, -1) = array[Unsafe.Add(ref top, -1)];
                    break;
                case Opcode.StoreArrayElement:
                    top = ref Unsafe.Add(ref top, -1);
                    VerifyRange(stack, ref top);
                    VerifyRange(stack, ref Unsafe.Add(ref top, -1));
                    array[top] = Unsafe.Add(ref top, -1);
                    break;
                case Opcode.Input:
                    VerifyRange(stack, ref top);
                    top = TNumber.CreateTruncating(ioService.GetChar());
                    top = ref Unsafe.Add(ref top, 1);
                    break;
                case Opcode.PrintChar:
                    VerifyRange(stack, ref Unsafe.Add(ref top, -1));
                    ioService.PrintChar((char)Int32.CreateTruncating(Unsafe.Add(ref top, -1)));
                    Unsafe.Add(ref top, -1) = TNumber.Zero;
                    break;
                case Opcode.Add:
                    top = ref Unsafe.Add(ref top, -1);
                    VerifyRange(stack, ref top);
                    VerifyRange(stack, ref Unsafe.Add(ref top, -1));
                    Unsafe.Add(ref top, -1) += top;
                    break;
                case Opcode.Sub:
                    top = ref Unsafe.Add(ref top, -1);
                    VerifyRange(stack, ref top);
                    VerifyRange(stack, ref Unsafe.Add(ref top, -1));
                    Unsafe.Add(ref top, -1) -= top;
                    break;
                case Opcode.Mult:
                    top = ref Unsafe.Add(ref top, -1);
                    VerifyRange(stack, ref top);
                    VerifyRange(stack, ref Unsafe.Add(ref top, -1));
                    Unsafe.Add(ref top, -1) *= top;
                    break;
                case Opcode.Div:
                    top = ref Unsafe.Add(ref top, -1);
                    VerifyRange(stack, ref top);
                    VerifyRange(stack, ref Unsafe.Add(ref top, -1));
                    Unsafe.Add(ref top, -1) /= top;
                    break;
                case Opcode.DivChecked:
                    top = ref Unsafe.Add(ref top, -1);
                    VerifyRange(stack, ref top);
                    VerifyRange(stack, ref Unsafe.Add(ref top, -1));
                    if (top == TNumber.Zero)
                    {
                        ThrowZeroDivisionException();
                    }
                    Unsafe.Add(ref top, -1) /= top;
                    break;
                case Opcode.Mod:
                    top = ref Unsafe.Add(ref top, -1);
                    VerifyRange(stack, ref top);
                    VerifyRange(stack, ref Unsafe.Add(ref top, -1));
                    Unsafe.Add(ref top, -1) %= top;
                    break;
                case Opcode.ModChecked:
                    top = ref Unsafe.Add(ref top, -1);
                    VerifyRange(stack, ref top);
                    VerifyRange(stack, ref Unsafe.Add(ref top, -1));
                    if (top == TNumber.Zero)
                    {
                        ThrowZeroDivisionException();
                    }
                    Unsafe.Add(ref top, -1) %= top;
                    break;
                case Opcode.Goto:
                    op = ref Unsafe.Add(ref firstOperation, op.Value);
                    break;
                case Opcode.GotoIfTrue:
                    top = ref Unsafe.Add(ref top, -1);
                    VerifyRange(stack, ref top);
                    if (top != TNumber.Zero)
                    {
                        op = ref Unsafe.Add(ref firstOperation, op.Value);
                    }
                    break;
                case Opcode.GotoIfFalse:
                    top = ref Unsafe.Add(ref top, -1);
                    VerifyRange(stack, ref top);
                    if (top == TNumber.Zero)
                    {
                        op = ref Unsafe.Add(ref firstOperation, op.Value);
                    }
                    break;
                case Opcode.GotoIfEqual:
                    top = ref Unsafe.Add(ref top, -2);
                    VerifyRange(stack, ref top);
                    VerifyRange(stack, ref Unsafe.Add(ref top, 1));
                    if (top == Unsafe.Add(ref top, 1))
                    {
                        op = ref Unsafe.Add(ref firstOperation, op.Value);
                    }
                    break;
                case Opcode.GotoIfNotEqual:
                    top = ref Unsafe.Add(ref top, -2);
                    VerifyRange(stack, ref top);
                    VerifyRange(stack, ref Unsafe.Add(ref top, 1));
                    if (top != Unsafe.Add(ref top, 1))
                    {
                        op = ref Unsafe.Add(ref firstOperation, op.Value);
                    }
                    break;
                case Opcode.GotoIfLessThan:
                    top = ref Unsafe.Add(ref top, -2);
                    VerifyRange(stack, ref top);
                    VerifyRange(stack, ref Unsafe.Add(ref top, 1));
                    if (top < Unsafe.Add(ref top, 1))
                    {
                        op = ref Unsafe.Add(ref firstOperation, op.Value);
                    }
                    break;
                case Opcode.GotoIfLessThanOrEqual:
                    top = ref Unsafe.Add(ref top, -2);
                    VerifyRange(stack, ref top);
                    VerifyRange(stack, ref Unsafe.Add(ref top, 1));
                    if (top <= Unsafe.Add(ref top, 1))
                    {
                        op = ref Unsafe.Add(ref firstOperation, op.Value);
                    }
                    break;
                case Opcode.GotoIfGreaterThan:
                    top = ref Unsafe.Add(ref top, -2);
                    VerifyRange(stack, ref top);
                    VerifyRange(stack, ref Unsafe.Add(ref top, 1));
                    if (top > Unsafe.Add(ref top, 1))
                    {
                        op = ref Unsafe.Add(ref firstOperation, op.Value);
                    }
                    break;
                case Opcode.GotoIfGreaterThanOrEqual:
                    top = ref Unsafe.Add(ref top, -2);
                    VerifyRange(stack, ref top);
                    VerifyRange(stack, ref Unsafe.Add(ref top, 1));
                    if (top >= Unsafe.Add(ref top, 1))
                    {
                        op = ref Unsafe.Add(ref firstOperation, op.Value);
                    }
                    break;
                case Opcode.Call:
                    {
                        // All interpreted calls are rewritten before entering the compiled call stage.
                        if (typeof(TCompiledCalls) != typeof(WithoutCompiledCalls))
                        {
                            throw new InvalidOperationException();
                        }

                        int callTarget = op.Value;

                        // Reserve the entire interpreted frame before entering the operator.
                        VerifyRange(maxStackSizes, ref Unsafe.Add(ref firstStackSizes, callTarget));
                        VerifyRange(localFrameSizes, ref Unsafe.Add(ref firstLocalFrameSizes, callTarget));

                        int frameSize = checked(Unsafe.Add(ref firstLocalFrameSizes, callTarget)
                                              + Unsafe.Add(ref firstStackSizes, callTarget));
                        if (Unsafe.IsAddressGreaterThan(ref Unsafe.Add(ref top, frameSize), ref stackEnd))
                        {
                            int topIndex = (int)(Unsafe.ByteOffset(ref stackBegin, ref top) / Unsafe.SizeOf<TNumber>());
                            int bottomIndex = (int)(Unsafe.ByteOffset(ref stackBegin, ref bottom) / Unsafe.SizeOf<TNumber>());
                            stack = GrowStack(stack, (long)topIndex + frameSize + 1);
                            stackBegin = ref MemoryMarshal.GetArrayDataReference(stack);
                            stackEnd = ref Unsafe.Add(ref stackBegin, stack.Length - 1);
                            top = ref Unsafe.Add(ref stackBegin, topIndex);
                            bottom = ref Unsafe.Add(ref stackBegin, bottomIndex);
                        }

                        // Reserve space for the return address and previous stack bottom.
                        if (Unsafe.IsAddressGreaterThan(ref Unsafe.Add(ref ptrTop, 2), ref ptrStackEnd))
                        {
                            int ptrTopIndex = (int)(Unsafe.ByteOffset(ref ptrStackBegin, ref ptrTop) / Unsafe.SizeOf<int>());
                            ptrStack = GrowStack(ptrStack, (long)ptrTopIndex + 2 + 1);
                            ptrStackBegin = ref MemoryMarshal.GetArrayDataReference(ptrStack);
                            ptrTop = ref Unsafe.Add(ref ptrStackBegin, ptrTopIndex);
                            ptrStackEnd = ref Unsafe.Add(ref ptrStackBegin, ptrStack.Length - 1);
                        }

                        // Push current program counter
                        VerifyRange(ptrStack, ref ptrTop);
                        ptrTop = (int)(Unsafe.ByteOffset(ref firstOperation, ref op) / Unsafe.SizeOf<LowLevelOperation>());
                        ptrTop = ref Unsafe.Add(ref ptrTop, 1);

                        // Push current stack bottom
                        VerifyRange(ptrStack, ref ptrTop);
                        ptrTop = (int)(Unsafe.ByteOffset(ref stackBegin, ref bottom) / Unsafe.SizeOf<TNumber>());
                        ptrTop = ref Unsafe.Add(ref ptrTop, 1);

                        // Create new stack frame
                        bottom = ref top;
                        top = ref Unsafe.Add(ref bottom, Unsafe.Add(ref firstLocalFrameSizes, callTarget));

                        // Branch
                        op = ref Unsafe.Add(ref firstOperation, callTarget);
                        break;
                    }
                case Opcode.CallJit:
                    {
                        // Compiled calls require the compiled execution stage.
                        if (typeof(TCompiledCalls) != typeof(WithCompiledCalls))
                        {
                            throw new InvalidOperationException();
                        }
                        Debug.Assert(compiledOperators is not null);

                        // Find the compiled operator and its argument count.
                        int operatorIndex = op.Value;
                        var compiledOperator = compiledOperators[operatorIndex];
                        numOperands = module.UserDefinedOperators[operatorIndex].Definition.NumOperands;

                        // Call arguments are immediately before the current stack top.
                        int argumentStart = (int)(Unsafe.ByteOffset(ref stackBegin, ref top) / Unsafe.SizeOf<TNumber>()) - numOperands;

                        // Replace the arguments with the compiled result.
                        returnValue = compiledOperator(stack.AsSpan(argumentStart, numOperands), variables, array, ioService);
                        top = ref Unsafe.Add(ref top, -numOperands);
                        VerifyRange(stack, ref top);
                        top = returnValue;
                        top = ref Unsafe.Add(ref top, 1);
                        break;
                    }
                case Opcode.TailCall:
                    // All interpreted calls are rewritten before entering the compiled call stage.
                    if (typeof(TCompiledCalls) != typeof(WithoutCompiledCalls))
                    {
                        throw new InvalidOperationException();
                    }
                    op = ref Unsafe.Add(ref firstOperation, op.Value);
                    break;
                case Opcode.TailCallJit:
                    {
                        // Compiled calls require the compiled execution stage.
                        if (typeof(TCompiledCalls) != typeof(WithCompiledCalls))
                        {
                            throw new InvalidOperationException();
                        }
                        Debug.Assert(compiledOperators is not null);

                        // Find the compiled operator and its argument count.
                        int operatorIndex = op.Value;
                        var compiledOperator = compiledOperators[operatorIndex];
                        numOperands = module.UserDefinedOperators[operatorIndex].Definition.NumOperands;

                        // Tail call arguments are immediately before the current frame bottom.
                        int argumentStart = (int)(Unsafe.ByteOffset(ref stackBegin, ref bottom) / Unsafe.SizeOf<TNumber>()) - numOperands;

                        // Return the compiled result directly to the caller of this frame.
                        returnValue = compiledOperator(stack.AsSpan(argumentStart, numOperands), variables, array, ioService);
                        goto ReturnFromOperator;
                    }
                case Opcode.Return:
                    // Store returning value
                    VerifyRange(stack, ref Unsafe.Add(ref top, -1));
                    returnValue = Unsafe.Add(ref top, -1);
                    numOperands = op.Value;

                ReturnFromOperator:
                    // Restore previous stack top while removing arguments from stack
                    // (We ensure space of returning value)
                    top = ref Unsafe.Add(ref bottom, -numOperands + 1);

                    // Store returning value on stack
                    VerifyRange(stack, ref Unsafe.Add(ref top, -1));
                    Unsafe.Add(ref top, -1) = returnValue;

                    // Pop previous stack bottom
                    ptrTop = ref Unsafe.Add(ref ptrTop, -1);
                    VerifyRange(ptrStack, ref ptrTop);
                    bottom = ref Unsafe.Add(ref stackBegin, ptrTop);

                    // Pop previous program counter
                    ptrTop = ref Unsafe.Add(ref ptrTop, -1);
                    VerifyRange(ptrStack, ref ptrTop);
                    op = ref Unsafe.Add(ref firstOperation, ptrTop);
                    break;
                case Opcode.Halt:
                    VerifyRange(stack, ref Unsafe.Add(ref top, -1));
                    // Only limited runs need to distinguish completion from suspension.
                    if (typeof(TStepLimit) == typeof(WithStepLimit))
                    {
                        execution.Completed = true;
                    }
                    return Unsafe.Add(ref top, -1);
                case Opcode.Lavel:
                case Opcode.CallUnresolved:
                case Opcode.TailCallUnresolved:
                default:
                    throw new InvalidOperationException();
            }

            op = ref Unsafe.Add(ref op, 1);
        }

        // Save the execution state for resumption in the next stage.
        execution.Stack = stack;
        execution.PtrStack = ptrStack;
        execution.OperationIndex = (int)(Unsafe.ByteOffset(ref firstOperation, ref op) / Unsafe.SizeOf<LowLevelOperation>());
        execution.TopIndex = (int)(Unsafe.ByteOffset(ref stackBegin, ref top) / Unsafe.SizeOf<TNumber>());
        execution.BottomIndex = (int)(Unsafe.ByteOffset(ref stackBegin, ref bottom) / Unsafe.SizeOf<TNumber>());
        execution.PtrTopIndex = (int)(Unsafe.ByteOffset(ref ptrStackBegin, ref ptrTop) / Unsafe.SizeOf<int>());
        return TNumber.Zero;
    }

    private static CompiledOperator<TNumber>[] CompileOperators<TNumber>(LowLevelModule<TNumber> module,
                                                                         LowLevelOperation[] operations,
                                                                         TieredCompilationOption<TNumber> compilation)
        where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
    {
        // Compile all user-defined operators.
        var compiledOperators = compilation.Compiler.Compile(module);
        if (compiledOperators.Length != module.UserDefinedOperators.Length)
        {
            throw new InvalidOperationException("The compiler must return one function for each operator.");
        }

        // Map interpreted call targets to compiled operator indices.
        int operatorStartAddress = operations.Length - module.UserDefinedOperationCount;
        var operatorIndices = module.GetOperatorCallTargets(operatorStartAddress)
                                    .Select((target, index) => (Target: target, Index: index))
                                    .ToDictionary(pair => pair.Target, pair => pair.Index);

        // Redirect calls in all existing instructions to compiled operators.
        for (int i = 0; i < operations.Length; i++)
        {
            var operation = operations[i];
            switch (operation.Opcode)
            {
                case Opcode.Call:
                    operations[i] = new LowLevelOperation(Opcode.CallJit, operatorIndices[operation.Value]);
                    break;
                case Opcode.TailCall:
                    operations[i] = new LowLevelOperation(Opcode.TailCallJit, operatorIndices[operation.Value]);
                    break;
            }
        }

        return compiledOperators;
    }

    // Optimize user-defined operators through the callback and obtain regenerated instructions.
    // Append the optimized bodies while retaining existing instruction positions for active frames.
    // Redirect subsequent calls from existing code to the appended bodies.
    // Active frames continue with their existing instructions and local variables.
    private static void OptimizeAndAppendOperators<TNumber>(ref LowLevelModule<TNumber> module,
                                                            ref LowLevelOperation[] operations,
                                                            out int[] maxStackSizes,
                                                            out int[] localFrameSizes,
                                                            Func<LowLevelModule<TNumber>, LowLevelModule<TNumber>> optimizeModule)
        where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
    {
        // Optimize user-defined operators and regenerate their instructions.
        var optimizedModule = optimizeModule(module);
        int operatorStartAddress = operations.Length;
        int operationCount = checked(operatorStartAddress + optimizedModule.UserDefinedOperationCount);

        // Keep existing instructions so active frames can resume.
        // Append optimized operator bodies after them.
        LowLevelOperation[] newOperations = GC.AllocateUninitializedArray<LowLevelOperation>(operationCount);
        int[] newMaxStackSizes = GC.AllocateUninitializedArray<int>(operationCount);
        int[] newLocalFrameSizes = GC.AllocateUninitializedArray<int>(operationCount);
        int[] newTargets = optimizedModule.GetOperatorCallTargets(operatorStartAddress);
        operations.AsSpan().CopyTo(newOperations.AsSpan());
        optimizedModule.WriteUserDefinedOperators(newOperations, newMaxStackSizes, newLocalFrameSizes, newTargets);

        // Map original operator addresses to their optimized replacements.
        int[] originalTargets = module.GetOperatorCallTargets(module.EntryPoint.Length);
        Dictionary<int, int> replacementTargets = [];

        for (int i = 0; i < originalTargets.Length; i++)
        {
            replacementTargets.Add(originalTargets[i], newTargets[i]);
        }

        // Redirect future calls from existing code to the optimized bodies.
        for (int i = 0; i < operatorStartAddress; i++)
        {
            var operation = newOperations[i];
            if (operation.Opcode is Opcode.Call or Opcode.TailCall)
            {
                newOperations[i] = new LowLevelOperation(operation.Opcode, replacementTargets[operation.Value]);
            }
        }

        // Use the updated instructions and frame metadata for subsequent execution.
        module = optimizedModule;
        operations = newOperations;
        maxStackSizes = newMaxStackSizes;
        localFrameSizes = newLocalFrameSizes;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static T[] GrowStack<T>(T[] stack, long requiredCapacity)
    {
        if (requiredCapacity > MaxStackCapacity)
        {
            ThrowStackOverflowException();
        }

        int capacity = (int)Math.Min(Math.Max(requiredCapacity, (long)stack.Length * 2), MaxStackCapacity);
        T[] result = GC.AllocateUninitializedArray<T>(capacity);
        stack.AsSpan().CopyTo(result);
        return result;
    }

    private static void ThrowStackOverflowException()
    {
        throw new Calc4DotNet.Core.Exceptions.StackOverflowException();
    }

    private static void ThrowZeroDivisionException()
    {
        throw new Calc4DotNet.Core.Exceptions.ZeroDivisionException();
    }

    [Conditional("DEBUG")]
    private static void VerifyRange<T>(Span<T> array, ref T ptr)
    {
        nuint index = (nuint)Unsafe.ByteOffset(ref MemoryMarshal.GetReference(array), ref ptr) / (nuint)Unsafe.SizeOf<T>();

        if (index >= (nuint)array.Length)
        {
            throw new IndexOutOfRangeException();
        }
    }

    // Holds interpreter resources and execution positions for resumption across stages.
    private struct InterpreterState<TNumber>
        where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
    {
        public LowLevelModule<TNumber> Module;
        public LowLevelOperation[] Operations;
        public int[] MaxStackSizes;
        public int[] LocalFrameSizes;
        public TNumber[] Stack;
        public int[] PtrStack;
        public TNumber[] Variables;
        public DefaultArraySource<TNumber> Array;
        public IIOService IOService;
        public int OperationIndex;
        public int TopIndex;
        public int BottomIndex;
        public int PtrTopIndex;
        public bool Completed;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public InterpreterState(LowLevelModule<TNumber> module,
                                TNumber[] variables,
                                DefaultArraySource<TNumber> array,
                                IIOService ioService)
        {
            // Flatten entry point and operator instructions into one instruction array.
            var (operations, maxStackSizes, localFrameSizes) = module.CreateFlattenedOperations();

            // Allocate stacks for the entry point and grow them on later calls as needed.
            long stackCapacity = (long)module.EntryPointLocalCount + module.EntryPointMaxStackSize + 1;
            if (stackCapacity > MaxStackCapacity)
            {
                ThrowStackOverflowException();
            }
            TNumber[] stack = GC.AllocateUninitializedArray<TNumber>(checked((int)stackCapacity));
            int[] ptrStack = GC.AllocateUninitializedArray<int>(InitialPtrStackCapacity);

            Module = module;
            Operations = operations;
            MaxStackSizes = maxStackSizes;
            LocalFrameSizes = localFrameSizes;
            Stack = stack;
            PtrStack = ptrStack;
            Variables = variables;
            Array = array;
            IOService = ioService;
            OperationIndex = 0;
            TopIndex = module.EntryPointLocalCount;
            BottomIndex = 0;
            PtrTopIndex = 0;
            Completed = false;
        }
    }

    // These marker types let the runtime compiler specialize Run for each execution stage.
    // Specialization allows unused instruction counting and compiled call branches to be removed.
    private readonly struct WithoutStepLimit
    { }

    private readonly struct WithStepLimit
    { }

    private readonly struct WithoutCompiledCalls
    { }

    private readonly struct WithCompiledCalls
    { }
}
