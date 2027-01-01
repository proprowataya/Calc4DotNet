using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Calc4DotNet.Core.Execution;

public sealed class LowLevelModule<TNumber>
    where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
{
    public ImmutableArray<LowLevelOperation> EntryPoint { get; }
    public int EntryPointLocalCount { get; }
    public int EntryPointMaxStackSize { get; }
    public ImmutableArray<TNumber> ConstTable { get; }
    public ImmutableArray<LowLevelUserDefinedOperator> UserDefinedOperators { get; }
    public ImmutableArray<string?> Variables { get; }
    public bool UsesArray { get; }
    public bool UsesIOService { get; }
    public int OperationCount => EntryPoint.Length + UserDefinedOperationCount;
    public int UserDefinedOperationCount => UserDefinedOperators.Sum(op => op.Operations.Length);

    public LowLevelModule(ImmutableArray<LowLevelOperation> entryPoint,
                          int entryPointLocalCount,
                          int entryPointMaxStackSize,
                          ImmutableArray<TNumber> constTable,
                          ImmutableArray<LowLevelUserDefinedOperator> userDefinedOperators,
                          ImmutableArray<string?> variables,
                          bool usesArray,
                          bool usesIOService)
    {
        EntryPoint = entryPoint;
        EntryPointLocalCount = entryPointLocalCount;
        EntryPointMaxStackSize = entryPointMaxStackSize;
        ConstTable = constTable;
        UserDefinedOperators = userDefinedOperators;
        Variables = variables;
        UsesArray = usesArray;
        UsesIOService = usesIOService;
    }

    // Flattened layout:
    //   [EntryPoint][Operator_0][Operator_1]...
    public (LowLevelOperation[] Operations, int[] MaxStackSizes, int[] LocalFrameSizes) CreateFlattenedOperations()
    {
        int totalNumOperations = OperationCount;
        LowLevelOperation[] operations = new LowLevelOperation[totalNumOperations];
        int[] maxStackSizes = new int[totalNumOperations];
        int[] localFrameSizes = new int[totalNumOperations];
        int[] operatorCallTargets = GetOperatorCallTargets(EntryPoint.Length);
        CopyAndResolveOperations(EntryPoint, operations, operatorCallTargets, 0);
        WriteUserDefinedOperators(operations, maxStackSizes, localFrameSizes, operatorCallTargets);
        return (operations, maxStackSizes, localFrameSizes);
    }

    // operatorStartAddress is the first instruction of the operator region.
    // Targets point one instruction before each body because the interpreter advances after dispatch.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int[] GetOperatorCallTargets(int operatorStartAddress)
    {
        int[] result = new int[UserDefinedOperators.Length];
        int startAddress = operatorStartAddress;
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = startAddress - 1;
            startAddress = checked(startAddress + UserDefinedOperators[i].Operations.Length);
        }
        return result;
    }

    // Pass the full instruction and metadata arrays, including any existing instructions.
    // Call targets and metadata indices are relative to these full arrays.
    public void WriteUserDefinedOperators(Span<LowLevelOperation> destination,
                                          Span<int> maxStackSizes,
                                          Span<int> localFrameSizes,
                                          ReadOnlySpan<int> operatorCallTargets)
    {
        // Register every operator because active frames can call outside the new call graph.
        for (int i = 0; i < UserDefinedOperators.Length; i++)
        {
            var op = UserDefinedOperators[i];
            int callTarget = operatorCallTargets[i];
            CopyAndResolveOperations(op.Operations, destination, operatorCallTargets, callTarget + 1);
            // Index frame metadata by the call target, one position before the body.
            maxStackSizes[callTarget] = op.MaxStackSize;
            localFrameSizes[callTarget] = op.LocalCount;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyAndResolveOperations(ImmutableArray<LowLevelOperation> operations,
                                                 Span<LowLevelOperation> destination,
                                                 ReadOnlySpan<int> operatorCallTargets,
                                                 int startAddress)
    {
        for (int i = 0; i < operations.Length; i++)
        {
            LowLevelOperation operation = operations[i];
            switch (operation.Opcode)
            {
                case Opcode.Goto:
                case Opcode.GotoIfTrue:
                case Opcode.GotoIfFalse:
                case Opcode.GotoIfEqual:
                case Opcode.GotoIfNotEqual:
                case Opcode.GotoIfLessThan:
                case Opcode.GotoIfLessThanOrEqual:
                case Opcode.GotoIfGreaterThan:
                case Opcode.GotoIfGreaterThanOrEqual:
                    // Relocate branch targets from body offsets to full instruction array positions.
                    operation = new LowLevelOperation(operation.Opcode, checked(operation.Value + startAddress));
                    break;
                case Opcode.CallUnresolved:
                case Opcode.TailCallUnresolved:
                    // Resolve module operator indices to interpreter call targets.
                    int operatorNo = operation.Value;
                    int target = operatorCallTargets[operatorNo];
                    operation = new LowLevelOperation(operation.Opcode == Opcode.CallUnresolved ? Opcode.Call : Opcode.TailCall,
                                                      target);
                    break;
                case Opcode.Call:
                case Opcode.CallJit:
                case Opcode.TailCall:
                case Opcode.TailCallJit:
                    throw new InvalidOperationException("Module call operations must use unresolved operator indices.");
            }
            destination[startAddress + i] = operation;
        }
    }

    public void Serialize(Stream stream)
    {
        LowLevelOperation[] operations = CreateFlattenedOperations().Operations;
        stream.Write(MemoryMarshal.AsBytes(operations.AsSpan()));
    }
}
