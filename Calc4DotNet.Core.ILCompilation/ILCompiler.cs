using System.Collections.Immutable;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using Calc4DotNet.Core.Evaluation;
using Calc4DotNet.Core.Execution;

namespace Calc4DotNet.Core.ILCompilation;

public static class ILCompiler
{
    private static readonly AssemblyName AsmName = new AssemblyName("Calc4Assembly");
    private const string ClassName = "<Calc4Implement>";
    private const string RunMethodName = nameof(ICompiledModule<int>.Run);

    public static ICompiledModule<TNumber> Compile<TNumber>(LowLevelModule<TNumber> module)
        where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
    {
        // RunAndCollect prevents dynamic PGO and can introduce an extra jump
        // when calling compiled operators, so we use Run instead.
        //
        // TODO: With Run, each compilation creates an assembly that cannot be
        // garbage-collected even after the compiled module is no longer used.
        // This can cause memory usage to grow in long-running REPL sessions.
        AssemblyBuilder assemblyBuilder = AssemblyBuilder.DefineDynamicAssembly(AsmName, AssemblyBuilderAccess.Run);
        var (_, typeBuilder) = CompileToAssembly(module, assemblyBuilder);
        Type type = typeBuilder.CreateType()!;
        return (ICompiledModule<TNumber>)Activator.CreateInstance(type)!;
    }

    public static (ModuleBuilder ModuleBuilder, TypeBuilder TypeBuilder) CompileToAssembly<TNumber>(LowLevelModule<TNumber> module, AssemblyBuilder assemblyBuilder)
        where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
    {
        ModuleBuilder moduleBuilder
            = assemblyBuilder.DefineDynamicModule(AsmName.Name!);
        TypeBuilder typeBuilder
            = moduleBuilder.DefineType(ClassName,
                                       TypeAttributes.Public | TypeAttributes.Class,
                                       typeof(object),
                                       [typeof(ICompiledModule<TNumber>)]);

        // Define one static field per shared variable for compilation before execution.
        FieldBuilder[] fieldBuilders = new FieldBuilder[module.Variables.Length];
        for (int i = 0; i < fieldBuilders.Length; i++)
        {
            fieldBuilders[i] = typeBuilder.DefineField(GetVariableIlName(module.Variables[i], i), typeof(TNumber), FieldAttributes.Private | FieldAttributes.Static);
        }

        // Create shared resources only when at least one body uses them.
        FieldBuilder? arrayField =
            module.UsesArray ? typeBuilder.DefineField("Array", typeof(DefaultArraySource<TNumber>), FieldAttributes.Private | FieldAttributes.Static)
                             : null;
        FieldBuilder? ioServiceField =
            module.UsesIOService ? typeBuilder.DefineField("IOService", typeof(IIOService), FieldAttributes.Private | FieldAttributes.Static)
                                 : null;

        // Define Run Method
        MethodBuilder runMethod
            = typeBuilder.DefineMethod(nameof(ICompiledModule<TNumber>.Run),
                                       MethodAttributes.Public | MethodAttributes.Virtual,
                                       typeof(TNumber),
                                       [typeof(IEvaluationState<TNumber>)]);
        typeBuilder.DefineMethodOverride(runMethod,
                                         typeof(ICompiledModule<TNumber>).GetMethod(nameof(ICompiledModule<TNumber>.Run))!);

        // Declare all operator methods before emitting bodies to support mutual recursion.
        MethodBuilder[] methods = new MethodBuilder[module.UserDefinedOperators.Length];
        for (int i = 0; i < module.UserDefinedOperators.Length; i++)
        {
            var op = module.UserDefinedOperators[i];
            methods[i] = typeBuilder.DefineMethod(op.Definition.Name,
                                                  MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                                                  typeof(TNumber),
                                                  Enumerable.Repeat(typeof(TNumber), op.Definition.NumOperands).ToArray());
        }

        EmitIL(module, fieldBuilders, runMethod, methods, arrayField, ioServiceField);
        return (moduleBuilder, typeBuilder);
    }

    private static void EmitIL<TNumber>(LowLevelModule<TNumber> module,
                                        FieldBuilder[] fieldBuilders,
                                        MethodBuilder runMethod,
                                        MethodBuilder[] methods,
                                        FieldBuilder? arrayField,
                                        FieldBuilder? ioServiceField)
        where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
    {
        // Emit Main(Run) operator
        EmitILCore(module, module.EntryPoint, module.EntryPointLocalCount, fieldBuilders, runMethod, 0, methods, arrayField, ioServiceField, isMain: true);

        // Emit user-defined operators
        for (int i = 0; i < module.UserDefinedOperators.Length; i++)
        {
            EmitILCore(module,
                       module.UserDefinedOperators[i].Operations,
                       module.UserDefinedOperators[i].LocalCount,
                       fieldBuilders,
                       methods[i],
                       module.UserDefinedOperators[i].Definition.NumOperands,
                       methods,
                       arrayField,
                       ioServiceField,
                       isMain: false);
        }
    }

    internal static void EmitILCore<TNumber>(LowLevelModule<TNumber> module,
                                             ImmutableArray<LowLevelOperation> operations,
                                             int localCount,
                                             FieldBuilder[] fieldBuilders,
                                             MethodBuilder method,
                                             int numOperands,
                                             MethodBuilder[] methods,
                                             FieldBuilder? arrayField,
                                             FieldBuilder? ioServiceField,
                                             bool isMain,
                                             FieldBuilder? variablesField = null)
        where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
    {
        // Run is an instance method, so argument zero is this.
        const int MainStateArgumentIndex = 1;

        /* Locals */
        ILGenerator il = method.GetILGenerator();
        Label[] labels = new Label[operations.Length];
        Label methodEnd = il.DefineLabel();
        LocalBuilder[] letLocals = new LocalBuilder[localCount];
        bool clearResources = isMain && (arrayField is not null || ioServiceField is not null);
        LocalBuilder? value = null, index = null, character = null;
        LocalBuilder? checkedLeft = null, checkedRight = null;

        /* Local method */
        int RestoreMethodParameterIndex(int value) => numOperands - value;

        /* Start emit code */

        for (int i = 0; i < labels.Length; i++)
        {
            labels[i] = il.DefineLabel();
        }

        for (int i = 0; i < letLocals.Length; i++)
        {
            letLocals[i] = il.DeclareLocal(typeof(TNumber));
        }

        if (clearResources)
        {
            il.BeginExceptionBlock();
        }

        if (isMain)
        {
            if (arrayField is not null)
            {
                // Share a supported array with all generated operators.
                il.EmitLdarg(MainStateArgumentIndex);
                il.Emit(OpCodes.Callvirt, typeof(IEvaluationState<TNumber>).GetProperty(nameof(IEvaluationState<TNumber>.GlobalArray))!.GetGetMethod()!);
                il.Emit(OpCodes.Isinst, typeof(DefaultArraySource<TNumber>));
                il.Emit(OpCodes.Dup);
                Label supportedArray = il.DefineLabel();
                il.Emit(OpCodes.Brtrue, supportedArray);
                il.Emit(OpCodes.Pop);
                il.Emit(OpCodes.Ldstr, $"Compiled execution only supports {nameof(DefaultArraySource<TNumber>)}.");
                il.Emit(OpCodes.Newobj, typeof(InvalidOperationException).GetConstructor([typeof(string)])!);
                il.Emit(OpCodes.Throw);
                il.MarkLabel(supportedArray);
                il.Emit(OpCodes.Stsfld, arrayField);
            }

            if (ioServiceField is not null)
            {
                // Share the input/output service with all generated operators.
                il.EmitLdarg(MainStateArgumentIndex);
                il.Emit(OpCodes.Callvirt, typeof(IEvaluationState<TNumber>).GetProperty(nameof(IEvaluationState<TNumber>.IOService))!.GetGetMethod()!);
                il.Emit(OpCodes.Stsfld, ioServiceField);
            }

            if (module.Variables.Length > 0)
            {
                // Load variable values from the evaluation state into static fields.
                il.EmitLdarg(MainStateArgumentIndex);
                il.Emit(OpCodes.Callvirt, typeof(IEvaluationState<TNumber>).GetProperty(nameof(IEvaluationState<TNumber>.Variables))!.GetGetMethod()!);

                for (int i = 0; i < module.Variables.Length; i++)
                {
                    if (i < module.Variables.Length - 1)
                    {
                        il.Emit(OpCodes.Dup);
                    }

                    if (module.Variables[i] is string notnullName)
                    {
                        il.Emit(OpCodes.Ldstr, notnullName);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldnull);
                    }

                    il.Emit(OpCodes.Callvirt, typeof(IVariableSource<TNumber>).GetMethod("get_Item", [typeof(string)])!);
                    il.Emit(OpCodes.Stsfld, fieldBuilders[i]);
                }
            }
        }

        for (int i = 0; i < operations.Length; i++)
        {
            il.MarkLabel(labels[i]);
            LowLevelOperation op = operations[i];

            switch (op.Opcode)
            {
                case Opcode.Push:
                    il.Emit(OpCodes.Constrained, typeof(TNumber));
                    il.Emit(OpCodes.Call, typeof(TNumber).GetProperty(nameof(TNumber.Zero))!.GetMethod!);
                    break;
                case Opcode.Pop:
                    il.Emit(OpCodes.Pop);
                    break;
                case Opcode.LoadConst:
                    il.EmitLdc(TNumber.CreateTruncating(op.Value));
                    break;
                case Opcode.LoadConstTable:
                    il.EmitLdc(module.ConstTable[op.Value]);
                    break;
                case Opcode.LoadArg:
                    il.EmitLdarg(RestoreMethodParameterIndex(op.Value));
                    break;
                case Opcode.StoreArg:
                    il.EmitStarg(RestoreMethodParameterIndex(op.Value));
                    break;
                case Opcode.LoadLocal:
                    il.Emit(OpCodes.Ldloc, letLocals[op.Value]);
                    break;
                case Opcode.StoreLocal:
                    il.Emit(OpCodes.Stloc, letLocals[op.Value]);
                    break;
                case Opcode.LoadVariable:
                    // Use variablesField for the interpreter's shared variable array.
                    // Otherwise, use one static field from fieldBuilders for each variable.
                    if (variablesField is not null)
                    {
                        il.Emit(OpCodes.Ldsfld, variablesField);
                        il.EmitLdc((int)op.Value);
                        il.Emit(OpCodes.Ldelem, typeof(TNumber));
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldsfld, fieldBuilders[op.Value]);
                    }
                    break;
                case Opcode.StoreVariable:
                    il.Emit(OpCodes.Dup);
                    if (variablesField is not null)
                    {
                        value ??= il.DeclareLocal(typeof(TNumber));
                        il.Emit(OpCodes.Stloc, value);
                        il.Emit(OpCodes.Ldsfld, variablesField);
                        il.EmitLdc((int)op.Value);
                        il.Emit(OpCodes.Ldloc, value);
                        il.Emit(OpCodes.Stelem, typeof(TNumber));
                    }
                    else
                    {
                        il.Emit(OpCodes.Stsfld, fieldBuilders[op.Value]);
                    }
                    break;
                case Opcode.LoadArrayElement:
                    index ??= il.DeclareLocal(typeof(TNumber));
                    il.Emit(OpCodes.Stloc, index);

                    Debug.Assert(arrayField is not null);
                    il.Emit(OpCodes.Ldsfld, arrayField);
                    il.Emit(OpCodes.Ldloc, index);
                    il.Emit(OpCodes.Call, typeof(DefaultArraySource<TNumber>).GetMethod("get_Item", [typeof(TNumber)])!);
                    break;
                case Opcode.StoreArrayElement:
                    value ??= il.DeclareLocal(typeof(TNumber));
                    index ??= il.DeclareLocal(typeof(TNumber));

                    il.Emit(OpCodes.Stloc, index);
                    il.Emit(OpCodes.Stloc, value);

                    Debug.Assert(arrayField is not null);
                    il.Emit(OpCodes.Ldsfld, arrayField);
                    il.Emit(OpCodes.Ldloc, index);
                    il.Emit(OpCodes.Ldloc, value);
                    il.Emit(OpCodes.Call, typeof(DefaultArraySource<TNumber>).GetMethod("set_Item", [typeof(TNumber), typeof(TNumber)])!);
                    il.Emit(OpCodes.Ldloc, value);
                    break;
                case Opcode.Input:
                    Debug.Assert(ioServiceField is not null);
                    il.Emit(OpCodes.Ldsfld, ioServiceField);
                    il.Emit(OpCodes.Callvirt, typeof(IIOService).GetMethod(nameof(IIOService.GetChar))!);
                    il.EmitConvToINumber<int, TNumber>();
                    break;
                case Opcode.PrintChar:
                    character ??= il.DeclareLocal(typeof(char));
                    il.EmitConvToINumber<TNumber, char>();
                    il.Emit(OpCodes.Stloc, character);

                    Debug.Assert(ioServiceField is not null);
                    il.Emit(OpCodes.Ldsfld, ioServiceField);
                    il.Emit(OpCodes.Ldloc, character);
                    il.Emit(OpCodes.Callvirt, typeof(IIOService).GetMethod(nameof(IIOService.PrintChar))!);
                    il.EmitLdc(TNumber.Zero);
                    break;
                case Opcode.Add:
                    il.Emit(OpCodes.Constrained, typeof(TNumber));
                    il.Emit(OpCodes.Call, GetInterfaceMethod(typeof(IAdditionOperators<TNumber, TNumber, TNumber>), "op_Addition"));
                    break;
                case Opcode.Sub:
                    il.Emit(OpCodes.Constrained, typeof(TNumber));
                    il.Emit(OpCodes.Call, GetInterfaceMethod(typeof(ISubtractionOperators<TNumber, TNumber, TNumber>), "op_Subtraction"));
                    break;
                case Opcode.Mult:
                    il.Emit(OpCodes.Constrained, typeof(TNumber));
                    il.Emit(OpCodes.Call, GetInterfaceMethod(typeof(IMultiplyOperators<TNumber, TNumber, TNumber>), "op_Multiply"));
                    break;
                case Opcode.Div:
                case Opcode.Mod:
                    il.Emit(OpCodes.Constrained, typeof(TNumber));
                    il.Emit(OpCodes.Call,
                            op.Opcode switch
                            {
                                Opcode.Div => GetInterfaceMethod(typeof(IDivisionOperators<TNumber, TNumber, TNumber>), "op_Division"),
                                Opcode.Mod => GetInterfaceMethod(typeof(IModulusOperators<TNumber, TNumber, TNumber>), "op_Modulus"),
                                _ => throw new InvalidOperationException(),
                            });
                    break;
                case Opcode.DivChecked:
                case Opcode.ModChecked:
                    {
                        Label whenNotZero = il.DefineLabel();

                        // Store both operands in locals before the zero check.
                        // The verifier requires a clean stack on the exception path.
                        // Without this, the throw path would keep extra values on the stack.
                        // That can generate invalid IL and the runtime can reject the method.
                        // We reload the operands after the check to perform the operation.
                        checkedLeft ??= il.DeclareLocal(typeof(TNumber));
                        checkedRight ??= il.DeclareLocal(typeof(TNumber));

                        il.Emit(OpCodes.Stloc, checkedRight);
                        il.Emit(OpCodes.Stloc, checkedLeft);
                        il.Emit(OpCodes.Ldloc, checkedRight);
                        il.Emit(OpCodes.Constrained, typeof(TNumber));
                        il.Emit(OpCodes.Call, GetInterfacePropertyGetter(typeof(INumberBase<TNumber>), nameof(TNumber.Zero)));
                        il.Emit(OpCodes.Constrained, typeof(TNumber));
                        il.Emit(OpCodes.Call, GetInterfaceMethod(typeof(IEqualityOperators<TNumber, TNumber, bool>), "op_Equality"));
                        il.Emit(OpCodes.Brfalse_S, whenNotZero);

                        // Throw ZeroDivisionException
                        il.Emit(OpCodes.Newobj, typeof(Calc4DotNet.Core.Exceptions.ZeroDivisionException).GetConstructor([])!);
                        il.Emit(OpCodes.Throw);

                        // Operate
                        il.MarkLabel(whenNotZero);
                        il.Emit(OpCodes.Ldloc, checkedLeft);
                        il.Emit(OpCodes.Ldloc, checkedRight);
                        il.Emit(OpCodes.Constrained, typeof(TNumber));
                        il.Emit(OpCodes.Call,
                                op.Opcode switch
                                {
                                    Opcode.DivChecked => GetInterfaceMethod(typeof(IDivisionOperators<TNumber, TNumber, TNumber>), "op_Division"),
                                    Opcode.ModChecked => GetInterfaceMethod(typeof(IModulusOperators<TNumber, TNumber, TNumber>), "op_Modulus"),
                                    _ => throw new InvalidOperationException(),
                                });
                        break;
                    }
                case Opcode.Goto:
                    il.Emit(OpCodes.Br, labels[op.Value + 1]);
                    break;
                case Opcode.GotoIfTrue:
                    il.Emit(OpCodes.Constrained, typeof(TNumber));
                    il.Emit(OpCodes.Call, GetInterfaceMethod(typeof(INumberBase<TNumber>), nameof(INumberBase<TNumber>.IsZero)));
                    il.Emit(OpCodes.Brfalse, labels[op.Value + 1]);
                    break;
                case Opcode.GotoIfFalse:
                    il.Emit(OpCodes.Constrained, typeof(TNumber));
                    il.Emit(OpCodes.Call, GetInterfaceMethod(typeof(INumberBase<TNumber>), nameof(INumberBase<TNumber>.IsZero)));
                    il.Emit(OpCodes.Brtrue, labels[op.Value + 1]);
                    break;
                case Opcode.GotoIfEqual:
                    il.Emit(OpCodes.Constrained, typeof(TNumber));
                    il.Emit(OpCodes.Call, GetInterfaceMethod(typeof(IEqualityOperators<TNumber, TNumber, bool>), "op_Equality"));
                    il.Emit(OpCodes.Brtrue, labels[op.Value + 1]);
                    break;
                case Opcode.GotoIfNotEqual:
                    il.Emit(OpCodes.Constrained, typeof(TNumber));
                    il.Emit(OpCodes.Call, GetInterfaceMethod(typeof(IEqualityOperators<TNumber, TNumber, bool>), "op_Inequality"));
                    il.Emit(OpCodes.Brtrue, labels[op.Value + 1]);
                    break;
                case Opcode.GotoIfLessThan:
                    il.Emit(OpCodes.Constrained, typeof(TNumber));
                    il.Emit(OpCodes.Call, GetInterfaceMethod(typeof(IComparisonOperators<TNumber, TNumber, bool>), "op_LessThan"));
                    il.Emit(OpCodes.Brtrue, labels[op.Value + 1]);
                    break;
                case Opcode.GotoIfLessThanOrEqual:
                    il.Emit(OpCodes.Constrained, typeof(TNumber));
                    il.Emit(OpCodes.Call, GetInterfaceMethod(typeof(IComparisonOperators<TNumber, TNumber, bool>), "op_LessThanOrEqual"));
                    il.Emit(OpCodes.Brtrue, labels[op.Value + 1]);
                    break;
                case Opcode.GotoIfGreaterThan:
                    il.Emit(OpCodes.Constrained, typeof(TNumber));
                    il.Emit(OpCodes.Call, GetInterfaceMethod(typeof(IComparisonOperators<TNumber, TNumber, bool>), "op_GreaterThan"));
                    il.Emit(OpCodes.Brtrue, labels[op.Value + 1]);
                    break;
                case Opcode.GotoIfGreaterThanOrEqual:
                    il.Emit(OpCodes.Constrained, typeof(TNumber));
                    il.Emit(OpCodes.Call, GetInterfaceMethod(typeof(IComparisonOperators<TNumber, TNumber, bool>), "op_GreaterThanOrEqual"));
                    il.Emit(OpCodes.Brtrue, labels[op.Value + 1]);
                    break;
                case Opcode.Return:
                    il.Emit(OpCodes.Ret);
                    break;
                case Opcode.Halt:
                    if (!isMain)
                    {
                        throw new InvalidOperationException();
                    }
                    il.Emit(OpCodes.Br, methodEnd);
                    break;
                case Opcode.CallUnresolved:
                    il.Emit(OpCodes.Call, methods[op.Value]);
                    break;
                case Opcode.TailCallUnresolved:
                    // Self tail calls reuse the current method after updating its arguments.
                    if (isMain || !ReferenceEquals(methods[op.Value], method))
                    {
                        throw new InvalidOperationException("TailCall only supports self recursion.");
                    }
                    il.Emit(OpCodes.Br, labels[0]);
                    break;
                case Opcode.Call:
                case Opcode.CallJit:
                case Opcode.TailCall:
                case Opcode.TailCallJit:
                case Opcode.Lavel:
                default:
                    throw new InvalidOperationException();
            }
        }

        if (isMain)
        {
            il.MarkLabel(methodEnd);

            if (module.Variables.Length > 0)
            {
                // Store variable values from static fields in the evaluation state.
                il.EmitLdarg(MainStateArgumentIndex);
                il.Emit(OpCodes.Callvirt, typeof(IEvaluationState<TNumber>).GetProperty(nameof(IEvaluationState<TNumber>.Variables))!.GetGetMethod()!);

                for (int i = 0; i < module.Variables.Length; i++)
                {
                    if (i < module.Variables.Length - 1)
                    {
                        il.Emit(OpCodes.Dup);
                    }

                    if (module.Variables[i] is string notnullName)
                    {
                        il.Emit(OpCodes.Ldstr, notnullName);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldnull);
                    }

                    il.Emit(OpCodes.Ldsfld, fieldBuilders[i]);
                    il.Emit(OpCodes.Callvirt, typeof(IVariableSource<TNumber>).GetMethod("set_Item", [typeof(string), typeof(TNumber)])!);
                }
            }

            if (clearResources)
            {
                LocalBuilder result = il.DeclareLocal(typeof(TNumber));
                il.Emit(OpCodes.Stloc, result);

                // Release shared resources on both normal and exceptional completion.
                il.BeginFinallyBlock();
                if (arrayField is not null)
                {
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Stsfld, arrayField);
                }
                if (ioServiceField is not null)
                {
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Stsfld, ioServiceField);
                }
                il.EndExceptionBlock();

                il.Emit(OpCodes.Ldloc, result);
            }

            il.Emit(OpCodes.Ret);
        }

        static MethodInfo GetInterfaceMethod(Type typeOfInterface, string methodName)
        {
            return ReflectionHelper.GetInterfaceMethod(typeOfInterface, methodName);
        }

        static MethodInfo GetInterfacePropertyGetter(Type typeOfInterface, string propertyName)
        {
            return ReflectionHelper.GetInterfacePropertyGetter(typeOfInterface, propertyName);
        }
    }

    private static string GetVariableIlName(string? name, int index)
    {
        return $"Field_{index}_{name ?? "default"}";
    }
}
