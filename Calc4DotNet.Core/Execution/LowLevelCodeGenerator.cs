using System.Collections.Immutable;
using System.Diagnostics;
using System.Numerics;
using Calc4DotNet.Core.Operators;

namespace Calc4DotNet.Core.Execution;

public static class LowLevelCodeGenerator
{
    public static LowLevelModule<TNumber> Generate<TNumber>(IOperator op, CompilationContext context, LowLevelCodeGenerationOption option)
        where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
    {
        // Generate one module containing the entry point and all user-defined operators.
        // All bodies use the same constant table and variable indices.
        List<TNumber> constTable = [];
        Dictionary<ValueBox<string>, int> variableIndices = [];
        var userDefinedOperators = GenerateUserDefinedOperators<TNumber>(context.OperatorImplements.ToArray(),
                                                                         option,
                                                                         constTable,
                                                                         variableIndices,
                                                                         out bool usesArray,
                                                                         out bool usesIOService,
                                                                         out var operatorLabels);

        // Generate the top-level expression as the module's entry point.
        var visitor = new Visitor<TNumber>(option, constTable, operatorLabels, null, variableIndices);
        visitor.Generate(op);

        return new LowLevelModule<TNumber>(visitor.Operations.ToImmutableArray(),
                                           visitor.LocalCount,
                                           visitor.MaxStackSize,
                                           constTable.ToImmutableArray(),
                                           userDefinedOperators,
                                           CreateVariableNamesByIndex(variableIndices),
                                           usesArray || visitor.UsesArray,
                                           usesIOService || visitor.UsesIOService);
    }

    // Generate new low-level instructions from the user-defined operator bodies in context.
    // Return a new module containing those instructions and the original entry point.
    // Preserve existing constant, variable, and operator indices so suspended execution can resume.
    // New constants are appended, and no new shared variables may be introduced.
    public static LowLevelModule<TNumber> RegenerateUserDefinedOperators<TNumber>(LowLevelModule<TNumber> originalModule,
                                                                                  CompilationContext context,
                                                                                  LowLevelCodeGenerationOption option)
        where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
    {
        // Active frames still use the original constant and variable indices.
        List<TNumber> constTable = new(originalModule.ConstTable);
        var variableIndices = originalModule.Variables.Select((name, index) => (Name: ValueBox.Create(name), Index: index))
                                                      .ToDictionary(pair => pair.Name, pair => pair.Index);

        // Match updated operator definitions to their original indices.
        var implements = originalModule.UserDefinedOperators.Select(op => context.LookupOperatorImplement(op.Definition.Name)).ToArray();
        var userDefinedOperators = GenerateUserDefinedOperators<TNumber>(implements,
                                                                         option,
                                                                         constTable,
                                                                         variableIndices,
                                                                         out bool usesArray,
                                                                         out bool usesIOService,
                                                                         out _);

        // Optimization must not introduce new shared variables.
        Debug.Assert(variableIndices.Count == originalModule.Variables.Length);

        // The entry point and active operator frames may still use the original resources.
        return new LowLevelModule<TNumber>(originalModule.EntryPoint,
                                           originalModule.EntryPointLocalCount,
                                           originalModule.EntryPointMaxStackSize,
                                           constTable.ToImmutableArray(),
                                           userDefinedOperators,
                                           originalModule.Variables,
                                           originalModule.UsesArray || usesArray,
                                           originalModule.UsesIOService || usesIOService);
    }

    private static ImmutableArray<LowLevelUserDefinedOperator> GenerateUserDefinedOperators<TNumber>(IReadOnlyList<OperatorImplement> implements,
                                                                                                     LowLevelCodeGenerationOption option,
                                                                                                     List<TNumber> constTable,
                                                                                                     Dictionary<ValueBox<string>, int> variableIndices,
                                                                                                     out bool usesArray,
                                                                                                     out bool usesIOService,
                                                                                                     out Dictionary<OperatorDefinition, int> operatorLabels)
        where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
    {
        // Assign all operator indices before generating bodies to support mutual recursion.
        operatorLabels = implements.Select((implement, index) => (implement.Definition, Index: index))
                                   .ToDictionary(pair => pair.Definition, pair => pair.Index);
        var userDefinedOperators = ImmutableArray.CreateBuilder<LowLevelUserDefinedOperator>(implements.Count);
        usesArray = false;
        usesIOService = false;

        // Emit bodies in the same order as their assigned indices.
        foreach (var implement in implements)
        {
            var visitor = new Visitor<TNumber>(option, constTable, operatorLabels, implement.Definition, variableIndices);

            var resolved = implement as ResolvedOperatorImplement;
            Debug.Assert(resolved is not null);
            visitor.Generate(resolved.Body);
            if (visitor.StackSize != 0)
            {
                throw new InvalidOperationException($"Stacksize is not zero: {visitor.StackSize}");
            }
            userDefinedOperators.Add(new LowLevelUserDefinedOperator(implement.Definition,
                                                                     visitor.Operations.ToImmutableArray(),
                                                                     visitor.MaxStackSize,
                                                                     visitor.LocalCount));
            usesArray |= visitor.UsesArray;
            usesIOService |= visitor.UsesIOService;
        }

        return userDefinedOperators.DrainToImmutable();
    }

    private static ImmutableArray<string?> CreateVariableNamesByIndex(IReadOnlyDictionary<ValueBox<string>, int> variableIndices)
    {
        // Assert all variable indices are consecutive.
        Debug.Assert(variableIndices.Select(pair => pair.Value).Order().SequenceEqual(Enumerable.Range(0, variableIndices.Count)));

        return variableIndices.OrderBy(pair => pair.Value).Select(pair => pair.Key.Value).ToImmutableArray();
    }

    private sealed class Visitor<TNumber> : IOperatorVisitor
        where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
    {
        private readonly LowLevelCodeGenerationOption option;
        private readonly List<TNumber> constTable;
        private readonly Dictionary<OperatorDefinition, int> operatorLabels;
        private readonly OperatorDefinition? definition;
        private readonly Dictionary<ValueBox<string>, int> variableIndices;
        private readonly Dictionary<int, int> localIndices = [];

        private List<LowLevelOperation> list = [];
        private int nextLabel = 0;
        private int stackSize = 0;
        private int maxStackSize = 0;
        private bool usesArray = false;
        private bool usesIOService = false;

        public List<LowLevelOperation> Operations => list;

        public int StackSize
        {
            get => stackSize;

            set
            {
                if (value < 0)
                {
                    throw new InvalidOperationException($"Stacksize is negative: {value}");
                }
                stackSize = value;
                maxStackSize = Math.Max(maxStackSize, value);
            }
        }

        public int MaxStackSize => maxStackSize;

        public int LocalCount => localIndices.Count;

        public bool UsesArray => usesArray;

        public bool UsesIOService => usesIOService;

        public Visitor(LowLevelCodeGenerationOption option,
                       List<TNumber> constTable,
                       Dictionary<OperatorDefinition, int> operatorLabels,
                       OperatorDefinition? definition,
                       Dictionary<ValueBox<string>, int> variableIndices)
        {
            this.option = option ?? throw new ArgumentNullException(nameof(option));
            this.constTable = constTable ?? throw new ArgumentNullException(nameof(constTable));
            this.operatorLabels = operatorLabels ?? throw new ArgumentNullException(nameof(operatorLabels));
            this.definition = definition;
            this.variableIndices = variableIndices ?? throw new ArgumentNullException(nameof(variableIndices));
        }

        public void Generate(IOperator op)
        {
            if (definition == null)
            {
                // Generate Main code
                op.Accept(this);
                AddOperation(new LowLevelOperation(Opcode.Halt));
            }
            else
            {
                // Generate user-defined operators' codes
                op.Accept(this);
                AddOperation(new LowLevelOperation(Opcode.Return, definition.NumOperands));
            }

            ResolveLavels();
        }

        private void ResolveLavels()
        {
            List<LowLevelOperation> newList = [];
            Dictionary<int, int> labelMap = [];

            // First pass removes label operations and records their address.
            foreach (var op in list)
            {
                switch (op.Opcode)
                {
                    case Opcode.Lavel:
                        labelMap[op.Value] = newList.Count;
                        break;
                    default:
                        newList.Add(op);
                        break;
                }
            }

            // Second pass resolves label operands to absolute indices.
            for (int i = 0; i < newList.Count; i++)
            {
                LowLevelOperation op = newList[i];

                switch (op.Opcode)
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
                        // The destination address in LowLevelOperation should be just before it,
                        // because program counter will be incremented after execution of this operation.
                        newList[i] = new LowLevelOperation(op.Opcode, labelMap[op.Value] - 1);
                        break;
                    default:
                        // Do nothing
                        break;
                }
            }

            // Third pass compresses Goto chains and replaces Goto with Return when the target is Return.
            // visitId is a marker for the current walk.
            // visited stores the last visit id for each index.
            if (newList.Count > 0)
            {
                int[] visited = new int[newList.Count];
                int visitId = 1;
                for (int i = 0; i < newList.Count; i++)
                {
                    LowLevelOperation operation = newList[i];

                    if (operation.Opcode != Opcode.Goto)
                    {
                        continue;
                    }

                    // Get a new visit id for this walk.
                    visitId++;
                    if (visitId == 0)
                    {
                        // visitId overflowed to zero so we reset markers to avoid false matches.
                        Array.Clear(visited, 0, visited.Length);
                        visitId = 1;
                    }

                    int target = operation.Value + 1;
                    while (true)
                    {
                        if (visited[target] == visitId)
                        {
                            // Cycle detected so we keep the original Goto.
                            break;
                        }
                        visited[target] = visitId;

                        LowLevelOperation targetOperation = newList[target];
                        if (targetOperation.Opcode == Opcode.Goto)
                        {
                            // Follow the next Goto in the chain.
                            target = targetOperation.Value + 1;
                        }
                        else if (targetOperation.Opcode == Opcode.Return)
                        {
                            // Replace Goto with Return to skip the jump.
                            newList[i] = targetOperation;
                            break;
                        }
                        else
                        {
                            // Replace Goto with the final target.
                            newList[i] = new LowLevelOperation(operation.Opcode, target - 1);
                            break;
                        }
                    }
                }
            }

            list = newList;
        }

        private void AddOperation(LowLevelOperation operation)
        {
            list.Add(operation);

            // Change stacksize
            switch (operation.Opcode)
            {
                case Opcode.Push:
                case Opcode.LoadConst:
                case Opcode.LoadConstTable:
                case Opcode.LoadArg:
                case Opcode.LoadLocal:
                case Opcode.LoadVariable:
                    StackSize++;
                    break;
                case Opcode.Pop:
                case Opcode.StoreArg:
                case Opcode.StoreLocal:
                case Opcode.Add:
                case Opcode.Sub:
                case Opcode.Mult:
                case Opcode.Div:
                case Opcode.DivChecked:
                case Opcode.Mod:
                case Opcode.ModChecked:
                case Opcode.GotoIfTrue:
                case Opcode.GotoIfFalse:
                case Opcode.Return:
                case Opcode.Halt:
                    StackSize--;
                    break;
                case Opcode.StoreVariable:
                case Opcode.Goto:
                case Opcode.TailCallUnresolved:
                    // Stacksize will not change
                    break;
                case Opcode.LoadArrayElement:
                    // Stacksize will not change
                    usesArray = true;
                    break;
                case Opcode.StoreArrayElement:
                    StackSize--;
                    usesArray = true;
                    break;
                case Opcode.Input:
                    StackSize++;
                    usesIOService = true;
                    break;
                case Opcode.PrintChar:
                    // Stacksize will not change
                    usesIOService = true;
                    break;
                case Opcode.GotoIfEqual:
                case Opcode.GotoIfNotEqual:
                case Opcode.GotoIfLessThan:
                case Opcode.GotoIfLessThanOrEqual:
                case Opcode.GotoIfGreaterThan:
                case Opcode.GotoIfGreaterThanOrEqual:
                    StackSize -= 2;
                    break;
                case Opcode.Lavel:
                    // Do nothing
                    break;
                case Opcode.CallUnresolved:
                    // The call visitor updates the stack size using the operator definition.
                    break;
                case Opcode.Call:
                case Opcode.CallJit:
                case Opcode.TailCall:
                case Opcode.TailCallJit:
                default:
                    Debug.Assert(false);
                    break;
            }
        }

        /* ******************** */

        public void Visit(ZeroOperator op)
        {
            AddOperation(new LowLevelOperation(Opcode.LoadConst, 0));
        }

        public void Visit(PreComputedOperator op)
        {
            try
            {
                short value = short.CreateChecked<TNumber>((TNumber)op.Value);
                AddOperation(new LowLevelOperation(Opcode.LoadConst, value));
            }
            catch (OverflowException)
            {
                // We cannot emit Opcode.LoadConst,
                // because the constant value exceeds limit of 16-bit integer.
                // So we use constTable.
                int no = constTable.Count;
                constTable.Add((TNumber)op.Value);
                AddOperation(new LowLevelOperation(Opcode.LoadConstTable, no));
            }
        }

        public void Visit(ArgumentOperator op)
        {
            Debug.Assert(definition is not null);
            AddOperation(new LowLevelOperation(Opcode.LoadArg, GetArgumentAddress(definition.NumOperands, op.Index)));
        }

        public void Visit(LetVariableOperator op)
        {
            AddOperation(new LowLevelOperation(Opcode.LoadLocal, GetOrCreateLocalIndex(op.LocalIndex)));
        }

        public void Visit(DefineOperator op)
        {
            AddOperation(new LowLevelOperation(Opcode.LoadConst, 0));
        }

        public void Visit(LoadVariableOperator op)
        {
            AddOperation(new LowLevelOperation(Opcode.LoadVariable, GetOrCreateVariableIndex(op.VariableName)));
        }

        public void Visit(InputOperator op)
        {
            AddOperation(new LowLevelOperation(Opcode.Input));
        }

        public void Visit(LoadArrayOperator op)
        {
            op.Index.Accept(this);
            AddOperation(new LowLevelOperation(Opcode.LoadArrayElement));
        }

        public void Visit(PrintCharOperator op)
        {
            op.Character.Accept(this);
            AddOperation(new LowLevelOperation(Opcode.PrintChar));
        }

        public void Visit(ParenthesisOperator op)
        {
            ImmutableArray<IOperator> operators = op.Operators;
            for (int i = 0; i < operators.Length; i++)
            {
                operators[i].Accept(this);
                if (i < operators.Length - 1)
                    AddOperation(new LowLevelOperation(Opcode.Pop));
            }
        }

        public void Visit(DecimalOperator op)
        {
            op.Operand.Accept(this);
            AddOperation(new LowLevelOperation(Opcode.LoadConst, 10));
            AddOperation(new LowLevelOperation(Opcode.Mult));
            AddOperation(new LowLevelOperation(Opcode.LoadConst, op.Value));
            AddOperation(new LowLevelOperation(Opcode.Add));
        }

        public void Visit(StoreVariableOperator op)
        {
            op.Operand.Accept(this);
            AddOperation(new LowLevelOperation(Opcode.StoreVariable, GetOrCreateVariableIndex(op.VariableName)));
        }

        public void Visit(StoreArrayOperator op)
        {
            op.Value.Accept(this);
            op.Index.Accept(this);
            AddOperation(new LowLevelOperation(Opcode.StoreArrayElement));
        }

        public void Visit(BinaryOperator op)
        {
            switch (op.Type)
            {
                case BinaryType.Add:
                    op.Left.Accept(this);
                    op.Right.Accept(this);
                    AddOperation(new LowLevelOperation(Opcode.Add));
                    return;
                case BinaryType.Sub:
                    op.Left.Accept(this);
                    op.Right.Accept(this);
                    AddOperation(new LowLevelOperation(Opcode.Sub));
                    return;
                case BinaryType.Mult:
                    op.Left.Accept(this);
                    op.Right.Accept(this);
                    AddOperation(new LowLevelOperation(Opcode.Mult));
                    return;
                case BinaryType.Div:
                    op.Left.Accept(this);
                    op.Right.Accept(this);
                    AddOperation(new LowLevelOperation(option.CheckZeroDivision ? Opcode.DivChecked : Opcode.Div));
                    return;
                case BinaryType.Mod:
                    op.Left.Accept(this);
                    op.Right.Accept(this);
                    AddOperation(new LowLevelOperation(option.CheckZeroDivision ? Opcode.ModChecked : Opcode.Mod));
                    return;
                case BinaryType.Equal:
                case BinaryType.NotEqual:
                case BinaryType.LessThan:
                case BinaryType.LessThanOrEqual:
                case BinaryType.GreaterThanOrEqual:
                case BinaryType.GreaterThan:
                case BinaryType.LogicalAnd:
                case BinaryType.LogicalOr:
                    {
                        int ifTrueLabel = nextLabel++, endLabel = nextLabel++;

                        EmitConditionGotoIfTrue(op, ifTrueLabel);
                        AddOperation(new LowLevelOperation(Opcode.LoadConst, 0));
                        AddOperation(new LowLevelOperation(Opcode.Goto, endLabel));
                        AddOperation(new LowLevelOperation(Opcode.Lavel, ifTrueLabel));
                        AddOperation(new LowLevelOperation(Opcode.LoadConst, 1));
                        AddOperation(new LowLevelOperation(Opcode.Lavel, endLabel));

                        // StackSize increased by two due to two LoadConst operations.
                        // However, only one of them will be executed.
                        // We modify StackSize here.
                        StackSize--;
                        return;
                    }
                default:
                    throw new InvalidOperationException();
            }
        }

        private void EmitConditionGoto(IOperator condition, int label, bool gotoIfTrue)
        {
            if (condition is ParenthesisOperator parenthesis)
            {
                ImmutableArray<IOperator> operators = parenthesis.Operators;
                for (int i = 0; i < operators.Length; i++)
                {
                    if (i < operators.Length - 1)
                    {
                        operators[i].Accept(this);
                        AddOperation(new LowLevelOperation(Opcode.Pop));
                    }
                    else
                    {
                        EmitConditionGoto(operators[i], label, gotoIfTrue);
                    }
                }

                return;
            }

            if (condition is BinaryOperator binary)
            {
                switch (binary.Type)
                {
                    case BinaryType.Equal:
                        if (IsZeroOperatorValue(binary.Left))
                        {
                            binary.Right.Accept(this);
                            AddOperation(new LowLevelOperation(gotoIfTrue ? Opcode.GotoIfFalse : Opcode.GotoIfTrue, label));
                            return;
                        }
                        if (IsZeroOperatorValue(binary.Right))
                        {
                            binary.Left.Accept(this);
                            AddOperation(new LowLevelOperation(gotoIfTrue ? Opcode.GotoIfFalse : Opcode.GotoIfTrue, label));
                            return;
                        }
                        binary.Left.Accept(this);
                        binary.Right.Accept(this);
                        AddOperation(new LowLevelOperation(gotoIfTrue ? Opcode.GotoIfEqual : Opcode.GotoIfNotEqual, label));
                        return;
                    case BinaryType.NotEqual:
                        if (IsZeroOperatorValue(binary.Left))
                        {
                            binary.Right.Accept(this);
                            AddOperation(new LowLevelOperation(gotoIfTrue ? Opcode.GotoIfTrue : Opcode.GotoIfFalse, label));
                            return;
                        }
                        if (IsZeroOperatorValue(binary.Right))
                        {
                            binary.Left.Accept(this);
                            AddOperation(new LowLevelOperation(gotoIfTrue ? Opcode.GotoIfTrue : Opcode.GotoIfFalse, label));
                            return;
                        }
                        binary.Left.Accept(this);
                        binary.Right.Accept(this);
                        AddOperation(new LowLevelOperation(gotoIfTrue ? Opcode.GotoIfNotEqual : Opcode.GotoIfEqual, label));
                        return;
                    case BinaryType.LessThan:
                        binary.Left.Accept(this);
                        binary.Right.Accept(this);
                        AddOperation(new LowLevelOperation(gotoIfTrue ? Opcode.GotoIfLessThan : Opcode.GotoIfGreaterThanOrEqual, label));
                        return;
                    case BinaryType.LessThanOrEqual:
                        binary.Left.Accept(this);
                        binary.Right.Accept(this);
                        AddOperation(new LowLevelOperation(gotoIfTrue ? Opcode.GotoIfLessThanOrEqual : Opcode.GotoIfGreaterThan, label));
                        return;
                    case BinaryType.GreaterThanOrEqual:
                        binary.Left.Accept(this);
                        binary.Right.Accept(this);
                        AddOperation(new LowLevelOperation(gotoIfTrue ? Opcode.GotoIfGreaterThanOrEqual : Opcode.GotoIfLessThan, label));
                        return;
                    case BinaryType.GreaterThan:
                        binary.Left.Accept(this);
                        binary.Right.Accept(this);
                        AddOperation(new LowLevelOperation(gotoIfTrue ? Opcode.GotoIfGreaterThan : Opcode.GotoIfLessThanOrEqual, label));
                        return;
                    case BinaryType.LogicalAnd:
                        if (gotoIfTrue)
                        {
                            int ifFalseLabel = nextLabel++;
                            EmitConditionGoto(binary.Left, ifFalseLabel, false);
                            EmitConditionGoto(binary.Right, label, true);
                            AddOperation(new LowLevelOperation(Opcode.Lavel, ifFalseLabel));
                        }
                        else
                        {
                            EmitConditionGoto(binary.Left, label, false);
                            EmitConditionGoto(binary.Right, label, false);
                        }
                        return;
                    case BinaryType.LogicalOr:
                        if (gotoIfTrue)
                        {
                            EmitConditionGoto(binary.Left, label, true);
                            EmitConditionGoto(binary.Right, label, true);
                        }
                        else
                        {
                            int endLabel = nextLabel++;
                            EmitConditionGoto(binary.Left, endLabel, true);
                            EmitConditionGoto(binary.Right, label, false);
                            AddOperation(new LowLevelOperation(Opcode.Lavel, endLabel));
                        }
                        return;
                    default:
                        break;
                }
            }

            condition.Accept(this);
            AddOperation(new LowLevelOperation(gotoIfTrue ? Opcode.GotoIfTrue : Opcode.GotoIfFalse, label));
        }

        private void EmitConditionGotoIfTrue(IOperator condition, int ifTrueLabel)
        {
            EmitConditionGoto(condition, ifTrueLabel, true);
        }

        private void EmitConditionGotoIfFalse(IOperator condition, int ifFalseLabel)
        {
            EmitConditionGoto(condition, ifFalseLabel, false);
        }

        private static bool IsZeroOperatorValue(IOperator op)
        {
            if (op is ZeroOperator)
            {
                return true;
            }

            if (op is PreComputedOperator preComputed && preComputed.Value is TNumber value)
            {
                return TNumber.IsZero(value);
            }

            return false;
        }

        public void Visit(ConditionalOperator op)
        {
            int ifTrueLabel = nextLabel++, endLabel = nextLabel++;
            EmitConditionGotoIfTrue(op.Condition, ifTrueLabel);

            int savedStackSize = StackSize;
            op.IfFalse.Accept(this);
            // Always jump over the true branch after evaluating the false branch.
            // A trailing jump may belong to a nested conditional, so other paths
            // could still fall through into the true branch.
            AddOperation(new LowLevelOperation(Opcode.Goto, endLabel));
            AddOperation(new LowLevelOperation(Opcode.Lavel, ifTrueLabel));
            StackSize = savedStackSize;
            op.IfTrue.Accept(this);
            AddOperation(new LowLevelOperation(Opcode.Lavel, endLabel));
        }

        public void Visit(LetOperator op)
        {
            int localIndex = GetOrCreateLocalIndex(op.LocalIndex);
            op.Value.Accept(this);
            AddOperation(new LowLevelOperation(Opcode.StoreLocal, localIndex));
            op.Body.Accept(this);
        }

        public void Visit(UserDefinedOperator op)
        {
            for (int i = 0; i < op.Operands.Length; i++)
            {
                op.Operands[i].Accept(this);
            }

            if (IsSelfTailCall(op))
            {
                for (int i = op.Operands.Length - 1; i >= 0; i--)
                {
                    Debug.Assert(definition is not null);
                    AddOperation(new LowLevelOperation(Opcode.StoreArg, GetArgumentAddress(definition.NumOperands, i)));
                }

                AddOperation(new LowLevelOperation(Opcode.TailCallUnresolved, operatorLabels[op.Definition]));

                // If we eliminate tail-call, there are no values left in the stack.
                // We treat as if there are one returning value in the stack.
                StackSize++;
            }
            else
            {
                AddOperation(new LowLevelOperation(Opcode.CallUnresolved, operatorLabels[op.Definition]));

                // Normally AddOperation updates the stack size.
                // For calls, do it here because the operator definition is already available.
                StackSize -= op.Definition.NumOperands - 1;
            }
        }

        private bool IsSelfTailCall(UserDefinedOperator op)
        {
            return definition == op.Definition && (op.IsTailCall ?? false);
        }

        /* ******************** */

        private int GetOrCreateVariableIndex(string? variableName)
        {
            if (variableIndices.TryGetValue(ValueBox.Create(variableName), out var index))
            {
                return index;
            }
            else
            {
                index = variableIndices.Count;
                variableIndices[ValueBox.Create(variableName)] = index;
                return index;
            }
        }

        private int GetOrCreateLocalIndex(int localIndex)
        {
            if (localIndices.TryGetValue(localIndex, out var index))
            {
                return index;
            }

            index = localIndices.Count;
            localIndices[localIndex] = index;
            return index;
        }

        private static int GetArgumentAddress(int numOperands, int index) => numOperands - index;
    }
}
