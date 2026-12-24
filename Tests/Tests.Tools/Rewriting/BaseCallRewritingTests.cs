// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#if NET
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Coyote.Logging;
using Microsoft.Coyote.Runtime;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;
using Xunit.Abstractions;
using SystemTaskAwaiter = System.Runtime.CompilerServices.TaskAwaiter;

namespace Microsoft.Coyote.Tools.Tests
{
    public class BaseCallRewritingTests : BaseToolsTest
    {
        private static readonly string AwaiterName = typeof(Runtime.CompilerServices.TaskAwaiter).FullName;

        public BaseCallRewritingTests(ITestOutputHelper output)
            : base(output)
        {
        }

        [Fact(Timeout = 10000)]
        public void TestWaitOneBaseCallsKeepTheirTargets()
        {
            var overloads = typeof(WaitHandle).GetMethods().Where(method => method.Name is "WaitOne").ToArray();
            Rewrite(
                module =>
                {
                    var type = AddType(module, "Forwarding", module.ImportReference(typeof(EventWaitHandle)));
                    foreach (var overload in overloads)
                    {
                        AddForwardingOverride(type, overload);
                    }
                },
                module =>
                {
                    var methods = module.GetType("Regression.Forwarding").Methods;
                    Assert.Equal(overloads.Length, methods.Count);
                    foreach (var method in methods)
                    {
                        var target = GetCalls(method).Single(call => call.Name is "WaitOne");
                        Assert.Equal(typeof(WaitHandle).FullName, target.DeclaringType.FullName);
                        Assert.Equal(method.Parameters.Select(parameter => parameter.ParameterType.FullName),
                            target.Parameters.Select(parameter => parameter.ParameterType.FullName));
                    }
                });
        }

        [Fact(Timeout = 10000)]
        public void TestBaseCallTypeArgumentsAreRewritten()
        {
            Rewrite(
                module =>
                {
                    var type = AddType(module, "Forwarding", module.ImportReference(typeof(HashSet<SystemTaskAwaiter>)));
                    AddForwardingOverride(type, typeof(HashSet<SystemTaskAwaiter>).GetMethod("OnDeserialization"));
                },
                module =>
                {
                    var type = module.GetType("Regression.Forwarding");
                    var target = GetCalls(type.Methods.Single()).Single(call => call.Name is "OnDeserialization");
                    Assert.Contains(AwaiterName, type.BaseType.FullName);
                    Assert.Equal(type.BaseType.FullName, target.DeclaringType.FullName);
                });
        }

        /// <summary>
        /// A static abstract method is virtual and is invoked with a nonvirtual call, like a base call, but it has
        /// no instance to dispatch on.
        /// </summary>
        [Fact(Timeout = 10000)]
        public void TestStaticInterfaceCallIsRewritten()
        {
            Rewrite(
                module =>
                {
                    var consumer = new TypeDefinition("Regression", "IConsumer",
                        TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract);
                    module.Types.Add(consumer);
                    var consume = new MethodDefinition("Consume", MethodAttributes.Public | MethodAttributes.Static |
                        MethodAttributes.Abstract | MethodAttributes.Virtual, module.TypeSystem.Void);
                    consume.GenericParameters.Add(new GenericParameter("TValue", consume));
                    consume.Parameters.Add(new ParameterDefinition(consume.GenericParameters[0]));
                    consumer.Methods.Add(consume);

                    // Calls 'T.Consume(awaiter)', where 'T' implements the interface.
                    var type = AddType(module, "Caller", module.TypeSystem.Object);
                    var caller = new MethodDefinition("Call", MethodAttributes.Public | MethodAttributes.Static,
                        module.TypeSystem.Void);
                    var parameter = new GenericParameter("T", caller);
                    parameter.Constraints.Add(new GenericParameterConstraint(consumer));
                    caller.GenericParameters.Add(parameter);
                    type.Methods.Add(caller);
                    var awaiter = module.ImportReference(typeof(SystemTaskAwaiter));
                    caller.Parameters.Add(new ParameterDefinition(awaiter));
                    var target = new GenericInstanceMethod(consume);
                    target.GenericArguments.Add(awaiter);
                    var processor = caller.Body.GetILProcessor();
                    processor.Emit(OpCodes.Ldarg_0);
                    processor.Emit(OpCodes.Constrained, parameter);
                    processor.Emit(OpCodes.Call, target);
                    processor.Emit(OpCodes.Ret);
                },
                module =>
                {
                    var caller = module.GetType("Regression.Caller").Methods.Single();
                    var target = GetCalls(caller).OfType<GenericInstanceMethod>().Single();
                    Assert.Equal(AwaiterName, caller.Parameters.Single().ParameterType.FullName);
                    Assert.Equal(AwaiterName, target.GenericArguments.Single().FullName);
                });
        }

        private static TypeDefinition AddType(ModuleDefinition module, string name, TypeReference baseType)
        {
            var type = new TypeDefinition("Regression", name, TypeAttributes.Public, baseType);
            module.Types.Add(type);
            return type;
        }

        private static void AddForwardingOverride(TypeDefinition type, System.Reflection.MethodInfo method)
        {
            var target = type.Module.ImportReference(method);
            var forwarding = new MethodDefinition(method.Name, MethodAttributes.Public | MethodAttributes.Virtual |
                MethodAttributes.HideBySig, type.Module.ImportReference(method.ReturnType));
            type.Methods.Add(forwarding);
            var processor = forwarding.Body.GetILProcessor();
            processor.Emit(OpCodes.Ldarg_0);
            foreach (var parameter in method.GetParameters())
            {
                var definition = new ParameterDefinition(type.Module.ImportReference(parameter.ParameterType));
                forwarding.Parameters.Add(definition);
                processor.Emit(OpCodes.Ldarg, definition);
            }

            processor.Emit(OpCodes.Call, target);
            processor.Emit(OpCodes.Ret);
        }

        private static IEnumerable<MethodReference> GetCalls(MethodDefinition method) =>
            method.Body.Instructions.Where(instruction => instruction.OpCode == OpCodes.Call)
                .Select(instruction => (MethodReference)instruction.Operand);

        private static void Rewrite(Action<ModuleDefinition> create, Action<ModuleDefinition> check)
        {
            string directory = Directory.CreateDirectory(Path.Combine(
                Path.GetDirectoryName(typeof(BaseCallRewritingTests).Assembly.Location),
                nameof(BaseCallRewritingTests), Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                string path = Path.Combine(directory, "BaseCall.dll");
                using (var assembly = AssemblyDefinition.CreateAssembly(
                    new AssemblyNameDefinition("BaseCall", new Version(1, 0)), "BaseCall", ModuleKind.Dll))
                {
                    create(assembly.MainModule);
                    assembly.Write(path);
                }

                var options = Rewriting.RewritingOptions.Create();
                options.AssembliesDirectory = directory;
                options.OutputDirectory = directory;
                options.IsDataRaceCheckingEnabled = true;
                options.AssemblyPaths.Add(path);
                var configuration = Configuration.Create();
                using (var logWriter = new LogWriter(configuration))
                {
                    Rewriting.RewritingEngine.Run(options, configuration, logWriter, new Profiler());
                }

                using var rewritten = AssemblyDefinition.ReadAssembly(path);
                check(rewritten.MainModule);
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }
    }
}
#endif
