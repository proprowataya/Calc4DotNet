using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using Calc4DotNet.Core.Execution;

namespace Calc4DotNet.Core.ILCompilation;

public sealed class OperatorCompiler<TNumber> : IOperatorCompiler<TNumber>
    where TNumber : IBinaryInteger<TNumber>, ISignedNumber<TNumber>
{
    // Generate two static methods for each user-defined operator:
    //   TNumber Invoke_i(ReadOnlySpan<TNumber> arguments, TNumber[] variables,
    //                    DefaultArraySource<TNumber> array, IIOService ioService)
    //   TNumber Operator_i(TNumber argument0, ..., TNumber argumentN)
    //
    // Invoke_i is exposed to the interpreter as a CompiledOperator<TNumber> delegate.
    // It stores the shared interpreter resources in static fields, unpacks the argument span, and calls Operator_i.
    // It releases those resources when the call returns or throws.
    //
    // Operator_i contains the compiled body and takes one numeric parameter per operand.
    // Calls between compiled operators invoke Operator_j directly.
    public CompiledOperator<TNumber>[] Compile(LowLevelModule<TNumber> module)
    {
        const int ArgumentsArgumentIndex = 0;
        const int VariablesArgumentIndex = 1;
        const int ArrayArgumentIndex = 2;
        const int IOServiceArgumentIndex = 3;

        ArgumentNullException.ThrowIfNull(module);

        int operatorCount = module.UserDefinedOperators.Length;
        if (operatorCount == 0)
        {
            return [];
        }

        // Create a generated type with shared execution resources.
        var assemblyName = new AssemblyName($"Calc4OperatorAssembly_{Guid.NewGuid():N}");

        // RunAndCollect can introduce an extra jump when calling compiled operators, so we use Run instead.
        //
        // TODO: With Run, each compilation creates an assembly that cannot be
        // garbage-collected even after the compiled operators are no longer used.
        // This can cause memory usage to grow in long-running REPL sessions.
        AssemblyBuilder assemblyBuilder = AssemblyBuilder.DefineDynamicAssembly(assemblyName, AssemblyBuilderAccess.Run);

        ModuleBuilder moduleBuilder = assemblyBuilder.DefineDynamicModule(assemblyName.Name!);
        TypeBuilder typeBuilder = moduleBuilder.DefineType("<Calc4Implement>", TypeAttributes.Public | TypeAttributes.Class);
        FieldBuilder variablesField = typeBuilder.DefineField("Variables", typeof(TNumber[]), FieldAttributes.Private | FieldAttributes.Static);
        FieldBuilder arrayField = typeBuilder.DefineField("Array", typeof(DefaultArraySource<TNumber>), FieldAttributes.Private | FieldAttributes.Static);
        FieldBuilder ioServiceField = typeBuilder.DefineField("IOService", typeof(IIOService), FieldAttributes.Private | FieldAttributes.Static);
        MethodBuilder[] methods = new MethodBuilder[operatorCount];
        MethodBuilder[] wrappers = new MethodBuilder[operatorCount];

        // Declare every method before emitting bodies to support mutual recursion.
        for (int operatorIndex = 0; operatorIndex < operatorCount; operatorIndex++)
        {
            int numOperands = module.UserDefinedOperators[operatorIndex].Definition.NumOperands;

            methods[operatorIndex] = typeBuilder.DefineMethod($"Operator_{operatorIndex}",
                                                              MethodAttributes.Public | MethodAttributes.Static,
                                                              typeof(TNumber),
                                                              Enumerable.Repeat(typeof(TNumber), numOperands).ToArray());

            // Execution has already reached Calc4's tiered compilation threshold,
            // so treat the generated operator bodies as hot and optimize them on their first call.
            //
            // TODO: This can improve performance on short and medium runs,
            // but disabling dynamic PGO can hurt performance on long runs.
            methods[operatorIndex].SetImplementationFlags(MethodImplAttributes.AggressiveOptimization);

            wrappers[operatorIndex] = typeBuilder.DefineMethod($"Invoke_{operatorIndex}",
                                                               MethodAttributes.Public | MethodAttributes.Static,
                                                               typeof(TNumber),
                                                               [typeof(ReadOnlySpan<TNumber>), typeof(TNumber[]), typeof(DefaultArraySource<TNumber>), typeof(IIOService)]);
        }

        MethodInfo getArgument = typeof(ReadOnlySpan<TNumber>).GetProperty("Item")!.GetMethod!;
        for (int operatorIndex = 0; operatorIndex < operatorCount; operatorIndex++)
        {
            var op = module.UserDefinedOperators[operatorIndex];

            // Emit the operator body with direct calls to other generated operators.
            ILCompiler.EmitILCore(module,
                                  op.Operations,
                                  op.LocalCount,
                                  [],
                                  methods[operatorIndex],
                                  op.Definition.NumOperands,
                                  methods,
                                  arrayField,
                                  ioServiceField,
                                  isMain: false,
                                  variablesField: variablesField);

            // Emit the entry point used by the interpreter.
            ILGenerator il = wrappers[operatorIndex].GetILGenerator();
            LocalBuilder result = il.DeclareLocal(typeof(TNumber));
            il.BeginExceptionBlock();

            // Share the interpreter's variables, array and input/output service.
            il.EmitLdarg(VariablesArgumentIndex);
            il.Emit(OpCodes.Stsfld, variablesField);
            il.EmitLdarg(ArrayArgumentIndex);
            il.Emit(OpCodes.Stsfld, arrayField);
            il.EmitLdarg(IOServiceArgumentIndex);
            il.Emit(OpCodes.Stsfld, ioServiceField);

            // Unpack the argument span into individual numeric method arguments.
            for (int argumentIndex = 0; argumentIndex < op.Definition.NumOperands; argumentIndex++)
            {
                il.Emit(OpCodes.Ldarga_S, (byte)ArgumentsArgumentIndex);
                il.EmitLdc(argumentIndex);
                il.Emit(OpCodes.Call, getArgument);
                il.Emit(OpCodes.Ldobj, typeof(TNumber));
            }

            il.Emit(OpCodes.Call, methods[operatorIndex]);
            il.Emit(OpCodes.Stloc, result);

            // Release resources at the interpreter boundary after all compiled calls finish.
            il.BeginFinallyBlock();
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Stsfld, variablesField);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Stsfld, arrayField);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Stsfld, ioServiceField);
            il.EndExceptionBlock();

            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Ret);
        }

        // Create interpreter call delegates in the module's operator order.
        Type type = typeBuilder.CreateType()!;
        CompiledOperator<TNumber>[] generatedOperators = new CompiledOperator<TNumber>[operatorCount];
        for (int operatorIndex = 0; operatorIndex < operatorCount; operatorIndex++)
        {
            generatedOperators[operatorIndex] = type.GetMethod(wrappers[operatorIndex].Name)!
                                                    .CreateDelegate<CompiledOperator<TNumber>>();
        }

        return generatedOperators;
    }
}
