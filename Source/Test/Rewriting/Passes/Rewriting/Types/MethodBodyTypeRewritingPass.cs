// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Coyote.Logging;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Collections.Generic;

namespace Microsoft.Coyote.Rewriting
{
    internal sealed class MethodBodyTypeRewritingPass : TypeRewritingPass
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="MethodBodyTypeRewritingPass"/> class.
        /// </summary>
        internal MethodBodyTypeRewritingPass(RewritingOptions options, IEnumerable<AssemblyInfo> visitedAssemblies, LogWriter logWriter)
            : base(options, visitedAssemblies, logWriter)
        {
        }

        /// <inheritdoc/>
        protected override void VisitVariable(VariableDefinition variable)
        {
            if (this.Method is null)
            {
                return;
            }

            if (this.TryRewriteType(variable.VariableType, out TypeReference newVariableType) &&
                this.TryResolve(newVariableType, out TypeDefinition _))
            {
                this.LogWriter.LogDebug("............. [-] variable '{0}'", variable.VariableType);
                variable.VariableType = newVariableType;
                this.LogWriter.LogDebug("............. [+] variable '{0}'", variable.VariableType);
            }
        }

        /// <inheritdoc/>
        protected override Instruction VisitInstruction(Instruction instruction)
        {
            if (this.Method is null)
            {
                return instruction;
            }

            // Note that the C# compiler is not generating `OpCodes.Calli` instructions:
            // https://docs.microsoft.com/en-us/archive/blogs/shawnfa/calli-is-not-verifiable.
            if (instruction.Operand is FieldReference field)
            {
#if NET10_0_OR_GREATER
                if (ContainsLockScope(field.FieldType) &&
                    field.DeclaringType.Resolve() is TypeDefinition declaringType &&
                    this.IsExternalLockScopeContract(declaringType))
                {
                    throw new InvalidOperationException(
                        $"Cannot rewrite method '{this.Method.FullName}' because its reference to unrewritten " +
                        $"field '{field.FullName}' would change the Lock.Scope signature. " +
                        $"Include assembly '{declaringType.Module.Assembly.Name.Name}' in rewriting, " +
                        "and ensure the declaring type is not marked with SkipRewriting.");
                }
#endif
                if (this.TryRewriteType(field.FieldType, out TypeReference newFieldType) &&
                    this.TryResolve(newFieldType, out TypeDefinition _))
                {
                    this.LogWriter.LogDebug("............. [-] {0}", instruction);
                    field.FieldType = newFieldType;
                    this.IsMethodBodyModified = true;
                    this.LogWriter.LogDebug("............. [+] {0}", instruction);
                }

                if (this.TryRewriteType(field.DeclaringType, out TypeReference newDeclaringType) &&
                    this.TryResolve(newDeclaringType, out TypeDefinition _))
                {
                    this.LogWriter.LogDebug("............. [-] {0}", instruction);
                    field.DeclaringType = newDeclaringType;
                    this.IsMethodBodyModified = true;
                    this.LogWriter.LogDebug("............. [+] {0}", instruction);
                }
            }
            else if (instruction.Operand is TypeReference)
            {
                instruction = this.VisitTypeInstruction(instruction);
            }
            else if (instruction.Operand is MethodReference arrayMethod && arrayMethod.DeclaringType is ArrayType)
            {
                instruction = this.VisitArrayMethodInstruction(instruction, arrayMethod);
            }
            else if (instruction.OpCode == OpCodes.Newobj)
            {
                instruction = this.VisitNewobjInstruction(instruction);
            }
            else if ((instruction.OpCode == OpCodes.Call || instruction.OpCode == OpCodes.Callvirt ||
                instruction.OpCode == OpCodes.Ldftn || instruction.OpCode == OpCodes.Ldvirtftn ||
                instruction.OpCode == OpCodes.Ldtoken) &&
                instruction.Operand is MethodReference methodReference)
            {
                instruction = this.VisitMethodInstruction(instruction, methodReference);
            }

            return instruction;
        }

        /// <summary>
        /// Rewrites a type operand while preserving its instruction opcode.
        /// </summary>
        /// <returns>The unmodified instruction, or the newly replaced instruction.</returns>
        private Instruction VisitTypeInstruction(Instruction instruction)
        {
            TypeReference type = instruction.Operand as TypeReference;
            if (this.TryRewriteType(type, out TypeReference newType) &&
                this.TryResolve(newType, out TypeDefinition _))
            {
                var newInstruction = Instruction.Create(instruction.OpCode, newType);
                newInstruction.Offset = instruction.Offset;

                this.LogWriter.LogDebug("............. [-] {0}", instruction);
                this.Replace(instruction, newInstruction);
                this.LogWriter.LogDebug("............. [+] {0}", newInstruction);

                instruction = newInstruction;
            }

            return instruction;
        }

        /// <summary>
        /// Rewrites synthetic array methods, which have no method definitions to resolve.
        /// </summary>
        /// <returns>The unmodified instruction, or the newly replaced instruction.</returns>
        private Instruction VisitArrayMethodInstruction(Instruction instruction, MethodReference method)
        {
            if (this.TryRewriteType(method.DeclaringType, out TypeReference newDeclaringType))
            {
                var newMethod = new MethodReference(method.Name,
                    this.RewriteType(method.ReturnType, Options.None), newDeclaringType)
                {
                    HasThis = method.HasThis,
                    ExplicitThis = method.ExplicitThis,
                    CallingConvention = method.CallingConvention
                };
                foreach (var parameter in method.Parameters)
                {
                    newMethod.Parameters.Add(new ParameterDefinition(parameter.Name, parameter.Attributes,
                        this.RewriteType(parameter.ParameterType, Options.None)));
                }

                var newInstruction = Instruction.Create(instruction.OpCode, this.Module.ImportReference(newMethod));
                newInstruction.Offset = instruction.Offset;
                this.LogWriter.LogDebug("............. [-] {0}", instruction);
                this.Replace(instruction, newInstruction);
                this.LogWriter.LogDebug("............. [+] {0}", newInstruction);
                instruction = newInstruction;
            }

            return instruction;
        }

        /// <summary>
        /// Rewrites the specified <see cref="OpCodes.Newobj"/> instruction.
        /// </summary>
        /// <returns>The unmodified instruction, or the newly replaced instruction.</returns>
        private Instruction VisitNewobjInstruction(Instruction instruction)
        {
            MethodReference constructor = instruction.Operand as MethodReference;
#if NET10_0_OR_GREATER
            this.ValidateExternalLockScopeInstruction(instruction, constructor);
#endif
            if (this.TryRewriteMethodReference(constructor, "Create", out MethodReference newMethod) &&
                this.TryResolve(newMethod, out MethodDefinition resolvedMethod))
            {
                // Only constructor-to-factory rewrites replace allocation with a static call.
                Instruction newInstruction = Instruction.Create(resolvedMethod.IsConstructor ?
                    OpCodes.Newobj : OpCodes.Call, newMethod);
                newInstruction.Offset = instruction.Offset;

                this.LogWriter.LogDebug("............. [-] {0}", instruction);
                this.Replace(instruction, newInstruction);
                this.LogWriter.LogDebug("............. [+] {0}", newInstruction);

                instruction = newInstruction;
            }

            return instruction;
        }

        /// <summary>
        /// Rewrites a call, function-pointer or method-token instruction.
        /// </summary>
        /// <returns>The unmodified instruction, or the newly replaced instruction.</returns>
        private Instruction VisitMethodInstruction(Instruction instruction, MethodReference method)
        {
#if NET10_0_OR_GREATER
            this.ValidateExternalLockScopeInstruction(instruction, method);
            if ((instruction.OpCode == OpCodes.Call || instruction.OpCode == OpCodes.Callvirt) &&
                method.ReturnType.FullName == Types.NameCache.LockScope &&
                this.IsExternalLockScopeContract(method.DeclaringType.Resolve()))
            {
                return this.VisitExternalLockScopeInstruction(instruction, method);
            }
#endif

            bool preserveBinding = instruction.OpCode == OpCodes.Ldftn || instruction.OpCode == OpCodes.Ldvirtftn ||
                instruction.OpCode == OpCodes.Ldtoken;
            bool isClosedLockDelegate = false;
#if NET10_0_OR_GREATER
            // A closed static delegate binds the original lock to the forwarding method's
            // first parameter, so it shares ownership with rewritten direct calls.
            isClosedLockDelegate = instruction.OpCode == OpCodes.Ldftn &&
                method.DeclaringType.FullName == Types.NameCache.Lock && method.HasThis;
#endif
            if (this.TryRewriteMethodReference(method, out MethodReference newMethod, preserveBinding && !isClosedLockDelegate,
                isMethodToken: instruction.OpCode == OpCodes.Ldtoken,
                isNonvirtualCall: instruction.OpCode == OpCodes.Call) &&
                this.TryResolve(newMethod, out MethodDefinition resolvedMethod) &&
                (!preserveBinding || isClosedLockDelegate || method.HasThis == newMethod.HasThis))
            {
                // Create and return the new instruction.
                Instruction newInstruction = Instruction.Create(preserveBinding || !resolvedMethod.IsStatic ?
                    instruction.OpCode : OpCodes.Call, newMethod);

                newInstruction.Offset = instruction.Offset;
                this.LogWriter.LogDebug("............. [-] {0}", instruction);
#if NET10_0_OR_GREATER
                if (isClosedLockDelegate && resolvedMethod.IsStatic)
                {
                    // Closed static delegates accept null targets, unlike the original instance delegates.
                    var checkTarget = Instruction.Create(OpCodes.Call, this.Module.ImportReference(
                        typeof(Types.Threading.Lock).GetMethod(nameof(Types.Threading.Lock.CheckDelegateTarget))));
                    this.Replace(instruction, checkTarget);
                    this.Processor.InsertAfter(checkTarget, newInstruction);
                }
                else
#endif
                {
                    this.Replace(instruction, newInstruction);
                }

                this.LogWriter.LogDebug("............. [+] {0}", newInstruction);

                instruction = newInstruction;
            }

            return instruction;
        }

#if NET10_0_OR_GREATER
        /// <summary>
        /// Rejects native scope boundaries for which there is no ownership-safe adapter.
        /// </summary>
        private void ValidateExternalLockScopeInstruction(Instruction instruction, MethodReference method)
        {
            if (instruction.OpCode == OpCodes.Ldtoken)
            {
                return;
            }

            bool hasScopeParameter = method.Parameters.Any(parameter => ContainsLockScope(parameter.ParameterType));
            bool hasScopeReturn = ContainsLockScope(method.ReturnType);
            if (!hasScopeParameter && !hasScopeReturn)
            {
                return;
            }

            TypeDefinition declaringType = method.DeclaringType.Resolve();
            if (!this.IsExternalLockScopeContract(declaringType))
            {
                return;
            }

            bool isScopeDelegate = (instruction.OpCode == OpCodes.Ldftn || instruction.OpCode == OpCodes.Ldvirtftn) &&
                (hasScopeParameter || hasScopeReturn);
            bool hasUnsupportedReturn = hasScopeReturn &&
                method.ReturnType.FullName != Types.NameCache.LockScope;
            if (hasScopeParameter || isScopeDelegate || hasUnsupportedReturn)
            {
                string boundary = isScopeDelegate ? "delegate binding" :
                    hasScopeParameter ? "parameter boundary" : "return boundary";
                throw new InvalidOperationException(
                    $"Cannot rewrite method '{this.Method.FullName}' because its {boundary} with " +
                    $"unrewritten method '{method.FullName}' would change the Lock.Scope signature. " +
                    $"Include assembly '{declaringType.Module.Assembly.Name.Name}' in rewriting, and ensure the " +
                    "declaring type is not marked with SkipRewriting.");
            }
        }

        /// <summary>
        /// Guards native lock acquisition and adapts its scope to the rewritten caller.
        /// </summary>
        private Instruction VisitExternalLockScopeInstruction(Instruction instruction, MethodReference method)
        {
            var loadName = Instruction.Create(OpCodes.Ldstr, GetFullyQualifiedMethodName(method));
            var check = Instruction.Create(OpCodes.Call, this.Module.ImportReference(
                typeof(Types.Threading.Lock).GetMethod(nameof(Types.Threading.Lock.CheckUncontrolledScopeInvocation))));
            var wrap = Instruction.Create(OpCodes.Call, this.Module.ImportReference(
                typeof(Types.Threading.Lock).GetMethod(nameof(Types.Threading.Lock.Wrap))));

            Instruction entry = instruction;
            while (entry.Previous != null && entry.Previous.OpCode.OpCodeType == OpCodeType.Prefix)
            {
                entry = entry.Previous;
            }

            // Redirect branches and exception regions to the guard, then restore the complete
            // prefix chain immediately before its original call.
            this.Replace(entry, loadName);
            this.Processor.InsertAfter(loadName, check);
            this.Processor.InsertAfter(check, entry);
            this.Processor.InsertAfter(instruction, wrap);
            this.LogWriter.LogDebug("............. [+] uncontrolled lock scope guard and adapter for '{0}'", method);
            return wrap;
        }
#endif

        /// <summary>
        /// Tries to rewrite the specified <see cref="MethodReference"/>.
        /// </summary>
        private bool TryRewriteMethodReference(MethodReference method, out MethodReference result,
            bool preserveInstanceBinding = false, bool isMethodToken = false, bool isNonvirtualCall = false) =>
            this.TryRewriteMethodReference(method, null, out result, preserveInstanceBinding, isMethodToken,
                isNonvirtualCall);

        /// <summary>
        /// Tries to rewrite the specified <see cref="MethodReference"/>.
        /// </summary>
        private bool TryRewriteMethodReference(MethodReference method, string matchName, out MethodReference result,
            bool preserveInstanceBinding = false, bool isMethodToken = false, bool isNonvirtualCall = false)
        {
            result = method;
            TypeDefinition resolvedDeclaringType = method.DeclaringType.Resolve();
            if (!this.IsRewritableType(resolvedDeclaringType))
            {
                // External concrete signatures stay native, but generic arguments belong to the caller.
                bool areArgumentsRewritten = false;
                TypeReference externalDeclaringType = this.RewriteType(method.DeclaringType,
                    Options.None, ref areArgumentsRewritten);
                MethodReference externalMethod = (method as GenericInstanceMethod)?.ElementMethod ?? method;
                if (areArgumentsRewritten)
                {
                    var newExternalMethod = new MethodReference(externalMethod.Name,
                        externalMethod.ReturnType, externalDeclaringType)
                    {
                        HasThis = externalMethod.HasThis,
                        ExplicitThis = externalMethod.ExplicitThis,
                        CallingConvention = externalMethod.CallingConvention
                    };
                    foreach (var parameter in externalMethod.GenericParameters)
                    {
                        newExternalMethod.GenericParameters.Add(new GenericParameter(parameter.Name, newExternalMethod));
                    }

                    foreach (var parameter in externalMethod.Parameters)
                    {
                        newExternalMethod.Parameters.Add(new ParameterDefinition(parameter.Name,
                            parameter.Attributes, parameter.ParameterType));
                    }

                    externalMethod = newExternalMethod;
                }

                if (method is GenericInstanceMethod genericMethod)
                {
                    var newGenericMethod = new GenericInstanceMethod(externalMethod);
                    foreach (var argument in genericMethod.GenericArguments)
                    {
                        newGenericMethod.GenericArguments.Add(
                            this.RewriteType(argument, Options.None, ref areArgumentsRewritten));
                    }

                    externalMethod = newGenericMethod;
                }

                if (areArgumentsRewritten)
                {
                    result = this.Module.ImportReference(externalMethod);
                }

                return areArgumentsRewritten;
            }

            // Variable that is passed by reference to rewriting methods keeping
            // track if any type in the method was rewritten.
            bool isRewritten = false;
            if (!this.TryResolve(method, out MethodDefinition resolvedMethod, false))
            {
                // Check if this method signature has been rewritten in the dependency assembly and,
                // if it has, find the rewritten method. The signature does not include the return
                // type according to C# rules, so we do not take it into account.
                List<TypeReference> paramTypes = new List<TypeReference>();
                for (int i = 0; i < method.Parameters.Count; ++i)
                {
                    var p = method.Parameters[i];
                    paramTypes.Add(this.RewriteType(p.ParameterType, Options.None));
                }

                MethodDefinition match = FindMethod(method.Name, resolvedDeclaringType, paramTypes.ToArray());
                if (!this.TryResolve(match, out resolvedMethod))
                {
                    // Unable to resolve the method or a rewritten version of this method.
                    return false;
                }

                isRewritten = true;
            }

            // Preserve nonvirtual calls to overridable instance methods, because a static replacement can
            // dispatch virtually back into the override.
            preserveInstanceBinding |= isNonvirtualCall && resolvedMethod.IsVirtual && !resolvedMethod.IsFinal;

            // Method handles, bound delegates and base-constructor calls must retain instance binding.
            // Generic method tokens must also agree with their separately emitted type handles.
            Options declaringTypeOptions = (preserveInstanceBinding && method.HasThis) ||
                (isMethodToken && method.DeclaringType.IsGenericInstance) ||
                (resolvedMethod.IsConstructor && matchName is null) ?
                Options.None : Options.AllowStaticRewrittenType;
            TypeReference newDeclaringType = this.RewriteType(method.DeclaringType,
                declaringTypeOptions, ref isRewritten);
            if (!this.TryResolve(newDeclaringType, out TypeDefinition resolvedNewDeclaringType))
            {
                // Unable to resolve the declaring type of the method.
                return false;
            }

            bool isDeclaringTypeRewritten = IsRuntimeType(resolvedNewDeclaringType);
            if (isDeclaringTypeRewritten)
            {
                // The declaring type is being rewritten, so only rewrite the return and
                // parameter types if they are generic.
                // resolvedMethod = FindMatchingMethodInDeclaringType(resolvedNewDeclaringType, resolvedMethod, matchName);
                if (!TryFindMethod(resolvedNewDeclaringType, resolvedMethod, matchName, out resolvedMethod))
                {
                    // No matching method found.
                    return false;
                }

                result = resolvedMethod;
            }

            if (!result.HasThis && !newDeclaringType.IsGenericInstance &&
                method.HasThis && method.DeclaringType.IsGenericInstance)
            {
                // TODO: is this needed?

                // We are converting from a generic type to a non generic static type, and from a non-generic
                // method to a generic method, so we need to instantiate the generic method.
                GenericInstanceMethod genericInstanceMethod = new GenericInstanceMethod(result);

                var genericArgs = new List<TypeReference>();
                if (method.DeclaringType is GenericInstanceType genericDeclaringType)
                {
                    // Populate the generic arguments with the generic declaring type arguments.
                    genericArgs.AddRange(genericDeclaringType.GenericArguments);
                    foreach (var genericArg in genericArgs)
                    {
                        genericInstanceMethod.GenericArguments.Add(genericArg);
                    }
                }

                result = genericInstanceMethod;
            }
            else
            {
                // Try rewrite the return only if the declaring type is a non-runtime type,
                // else assign the generic arguments if the parameter is generic.
                TypeReference newReturnType = this.RewriteType(resolvedMethod.ReturnType,
                    isDeclaringTypeRewritten ? Options.SkipRootType : Options.None, ref isRewritten);

                // Instantiate the method reference to set its generic arguments and parameters, if any.
                result = new MethodReference(result.Name, newReturnType, newDeclaringType)
                {
                    HasThis = result.HasThis,
                    ExplicitThis = result.ExplicitThis,
                    CallingConvention = result.CallingConvention
                };

                if (resolvedMethod.HasGenericParameters && method is GenericInstanceMethod genericInstanceMethod)
                {
                    // Need to rewrite the generic method to instantiate the correct generic parameter types.
                    result = this.RewriteGenericArguments(result, resolvedMethod.GenericParameters,
                        genericInstanceMethod.GenericArguments, ref isRewritten);
                }

                // Rewrite the parameters of the method, if any.
                result = this.RewriteParameters(result, resolvedMethod.Parameters, ref isRewritten);
            }

            result = this.Module.ImportReference(result);
            return isRewritten;
        }

        /// <summary>
        /// Rewrites the generic arguments of the specified <see cref="MethodReference"/>.
        /// </summary>
        private MethodReference RewriteGenericArguments(MethodReference method, Collection<GenericParameter> genericParameters,
            Collection<TypeReference> genericArguments, ref bool isRewritten)
        {
            var genericMethod = new GenericInstanceMethod(method);
            for (int i = 0; i < genericArguments.Count; ++i)
            {
                GenericParameter parameter = new GenericParameter(genericParameters[i].Name, genericMethod);
                method.GenericParameters.Add(parameter);
                genericMethod.GenericParameters.Add(parameter);

                TypeReference newArgType = this.RewriteType(genericArguments[i], Options.None, ref isRewritten);
                genericMethod.GenericArguments.Add(newArgType);
            }

            return genericMethod;
        }

        /// <summary>
        /// Rewrites the parameters of the specified <see cref="MethodReference"/>.
        /// </summary>
        private MethodReference RewriteParameters(MethodReference method, Collection<ParameterDefinition> parameters,
            ref bool isRewritten)
        {
            for (int i = 0; i < parameters.Count; ++i)
            {
                // Try rewrite the parameter only if the declaring type is a non-runtime type,
                // else assign the generic arguments if the parameter is generic.
                ParameterDefinition parameter = parameters[i];
                bool isDeclaringTypeRewritten = IsRuntimeType(method.DeclaringType);
                TypeReference newParameterType = this.RewriteType(parameter.ParameterType,
                    IsRuntimeType(method.DeclaringType) ? Options.SkipRootType : Options.None, ref isRewritten);
                ParameterDefinition newParameter = new ParameterDefinition(parameter.Name,
                    parameter.Attributes, newParameterType);
                method.Parameters.Add(newParameter);
            }

            return method;
        }

        /// <summary>
        /// Finds the matching method in the specified declaring type, if any.
        /// </summary>
        private static bool TryFindMethod(TypeDefinition declaringType, MethodDefinition originalMethod,
            string matchName, out MethodDefinition match)
        {
            match = null;
            foreach (var method in declaringType.Methods)
            {
                if ((method.Name == matchName && CheckMethodParametersMatch(originalMethod, method)) ||
                    CheckMethodSignaturesMatch(originalMethod, method))
                {
                    match = method;
                    break;
                }
            }

            return match != null;
        }

        /// <summary>
        /// Checks if the parameters of the two specified methods match.
        /// </summary>
        private static bool CheckMethodParametersMatch(MethodDefinition left, MethodDefinition right)
        {
            if (left.Parameters.Count != right.Parameters.Count)
            {
                return false;
            }

            for (int idx = 0; idx < right.Parameters.Count; ++idx)
            {
                var leftParam = left.Parameters[idx];
                var rightParam = right.Parameters[idx];
                // TODO: make sure all necessary checks are in place!
                if ((leftParam.ParameterType.FullName != rightParam.ParameterType.FullName) ||
                    (leftParam.Name != rightParam.Name) ||
                    (leftParam.IsIn && !rightParam.IsIn) ||
                    (leftParam.IsOut && !rightParam.IsOut))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Checks if the signatures of the original and the replacement methods match.
        /// </summary>
        /// <remarks>
        /// This method also checks the use case where we are converting an instance method into a static method.
        /// In such a case case, we are inserting a first parameter that has the same type as the declaring type
        /// of the original method.
        /// </remarks>
        private static bool CheckMethodSignaturesMatch(MethodDefinition originalMethod, MethodDefinition newMethod)
        {
            // TODO: make sure all necessary checks are in place!
            // Check if the method properties match. We check 'IsStatic' later as we need to do additional checks
            // in cases where we are replacing an instance method with a static method.
            if (originalMethod.Name != newMethod.Name ||
                originalMethod.IsConstructor != newMethod.IsConstructor ||
                originalMethod.ReturnType.IsGenericInstance != newMethod.ReturnType.IsGenericInstance ||
                originalMethod.IsPublic != newMethod.IsPublic ||
                originalMethod.IsPrivate != newMethod.IsPrivate ||
                originalMethod.IsAssembly != newMethod.IsAssembly ||
                originalMethod.IsFamilyAndAssembly != newMethod.IsFamilyAndAssembly)
            {
                return false;
            }

            // Check if we are converting the original method into a static method.
            bool isConvertedToStatic = !originalMethod.IsStatic && newMethod.IsStatic;
            int parameterCountDiff = newMethod.Parameters.Count - originalMethod.Parameters.Count;
            if (isConvertedToStatic)
            {
                // We are expecting one extra parameter in the static method in index '0', and the type
                // of this parameter must be the same as the declaring type of the original method.
                if (parameterCountDiff != 1 || newMethod.Parameters[0].ParameterType == originalMethod.DeclaringType)
                {
                    return false;
                }
            }
            else if (originalMethod.IsStatic != newMethod.IsStatic || parameterCountDiff != 0)
            {
                // The static properties or the parameter counts do not match.
                return false;
            }

            // Check if the parameters match.
            for (int idx = 0; idx < originalMethod.Parameters.Count; ++idx)
            {
                // If we are converting to static, we have one extra parameter, so skip it.
                var newParameter = newMethod.Parameters[isConvertedToStatic ? idx + 1 : idx];
                var originalParameter = originalMethod.Parameters[idx];

                // TODO: make sure all necessary checks are in place!
                if ((newParameter.ParameterType.FullName != originalParameter.ParameterType.FullName) ||
                    (newParameter.Name != originalParameter.Name) ||
                    (newParameter.IsIn && !originalParameter.IsIn) ||
                    (newParameter.IsOut && !originalParameter.IsOut))
                {
                    return false;
                }
            }

            return true;
        }
    }
}
