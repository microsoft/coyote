// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.Coyote.Logging;
using Microsoft.Coyote.Rewriting.Types;
using Microsoft.Coyote.Runtime;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SystemCompiler = System.Runtime.CompilerServices;

namespace Microsoft.Coyote.Rewriting
{
    /// <summary>
    /// Rewriting pass that ensures user defined try/catch blocks do not consume runtime exceptions.
    /// </summary>
    internal class ExceptionFilterRewritingPass : RewritingPass
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="ExceptionFilterRewritingPass"/> class.
        /// </summary>
        internal ExceptionFilterRewritingPass(IEnumerable<AssemblyInfo> visitedAssemblies, LogWriter logWriter)
            : base(visitedAssemblies, logWriter)
        {
        }

        /// <inheritdoc/>
        protected internal override void VisitMethod(MethodDefinition method)
        {
            base.VisitMethod(method);

            if (method.Body.HasExceptionHandlers)
            {
                foreach (var handler in method.Body.ExceptionHandlers)
                {
                    this.VisitExceptionHandler(handler);
                }
            }
        }

        /// <summary>
        /// Visits the specified <see cref="ExceptionHandler"/> inside the body of the currently
        /// visited <see cref="MethodDefinition"/>.
        /// </summary>
        /// <remarks>
        /// In the case of nested try/catch blocks the inner block is visited first before the outer block.
        /// </remarks>
        internal void VisitExceptionHandler(ExceptionHandler handler)
        {
            if ((this.IsAsyncStateMachineType &&
                (IsAsyncStateMachineExceptionHandler(handler) || this.IsFSharpStateMachineExceptionHandler(handler))) ||
                IsRethrowHandler(handler))
            {
                // Do not instrument the compiler generated catch block of an async state machine,
                // or an exception handler that is just a rethrow.
                return;
            }

            if (handler.FilterStart is null)
            {
                if (handler.CatchType is null)
                {
                    // This is a finally block, which we can skip.
                    return;
                }

                var name = handler.CatchType.FullName;
                if (name == typeof(object).FullName ||
                    name == typeof(System.Exception).FullName ||
                    name == typeof(RuntimeException).FullName)
                {
                    this.AddThrowIfExecutionCanceledException(handler);
                }
            }
            else
            {
                // If there is an existing filter, then just insert a check.
                this.AddThrowIfExecutionCanceledException(handler);
            }
        }

        private void AddThrowIfExecutionCanceledException(ExceptionHandler handler)
        {
            if (!this.IsMethodBodyModified)
            {
                // A previous transform may have replaced some instructions, and if so, we need to recompute
                // the instruction indexes before we operate on the try catch.
                FixInstructionOffsets(this.Method);
                this.IsMethodBodyModified = true;
            }

            this.LogWriter.LogDebug("............. [+] rewriting catch block to rethrow a {0}",
                nameof(ThreadInterruptedException));

            var providerType = this.Method.Module.ImportReference(typeof(ExceptionProvider)).Resolve();
            MethodReference providerMethod = providerType.Methods.FirstOrDefault(
                m => m.Name is nameof(ExceptionProvider.ThrowIfThreadInterruptedException));
            providerMethod = this.Method.Module.ImportReference(providerMethod);

            var processor = this.Method.Body.GetILProcessor();
            var newStart = Instruction.Create(OpCodes.Dup);
            var previousStart = handler.HandlerStart;
            processor.InsertBefore(handler.HandlerStart, newStart);
            processor.InsertBefore(handler.HandlerStart, Instruction.Create(OpCodes.Call, providerMethod));
            handler.HandlerStart = newStart;

            // Fix up any other handler end position that points to previousStart instruction.
            foreach (var other in this.Method.Body.ExceptionHandlers)
            {
                // The first (or most nested) try/catch block.
                if (other.TryEnd == previousStart)
                {
                    other.TryEnd = newStart;
                }

                if (other.HandlerEnd == previousStart)
                {
                    other.HandlerEnd = newStart;
                }
            }
        }

        /// <summary>
        /// Checks if the specified handler is only rethrowing an exception.
        /// </summary>
        private static bool IsRethrowHandler(ExceptionHandler handler)
        {
            Code previousOpCode = Code.Nop;
            bool isRethrowing = false;
            Instruction instruction = handler.HandlerStart;
            while (instruction != handler.HandlerEnd)
            {
                Code opCode = instruction.OpCode.Code;
                if (opCode is Code.Throw || opCode is Code.Rethrow)
                {
                    isRethrowing = true;
                    break;
                }

                if (opCode != Code.Nop && opCode != Code.Pop)
                {
                    // TODO: optimize for generated async state machine cases.
                    if (previousOpCode != Code.Nop && !IsStoreLoadOpCodeMatching(previousOpCode, opCode))
                    {
                        break;
                    }

                    previousOpCode = opCode;
                }

                instruction = instruction.Next;
            }

            return isRethrowing;
        }

        /// <summary>
        /// Checks if the specified store and load op codes are matching.
        /// </summary>
        private static bool IsStoreLoadOpCodeMatching(Code storeCode, Code loadCode) =>
            storeCode is Code.Stloc_0 ? loadCode is Code.Ldloc_0 :
            storeCode is Code.Stloc_1 ? loadCode is Code.Ldloc_1 :
            storeCode is Code.Stloc_2 ? loadCode is Code.Ldloc_2 :
            storeCode is Code.Stloc_3 && loadCode is Code.Ldloc_3;

        /// <summary>
        /// Checks if the specified exception handler is generated for the async state machine.
        /// </summary>
        private static bool IsAsyncStateMachineExceptionHandler(ExceptionHandler handler) =>
            ContainsBuilderSetException(handler.HandlerStart, handler.HandlerEnd);

        /// <summary>
        /// Checks if the handler is the one that completes an F# resumable state machine (the
        /// state machine of an F# <c>task { }</c>) with an exception. Unlike the C# compiler,
        /// F# does not call <c>SetException</c> inside the handler: the outermost handler of
        /// <c>MoveNext</c> catches any exception into a local, and the code after the handler
        /// passes it to the builder's <c>SetException</c>.
        /// </summary>
        /// <remarks>
        /// Only the outermost handler qualifies, so a user's <c>try ... with</c> inside the
        /// <c>task { }</c>, which is nested in it, is still rewritten.
        /// </remarks>
        private bool IsFSharpStateMachineExceptionHandler(ExceptionHandler handler)
        {
            if (handler.HandlerType != ExceptionHandlerType.Catch || handler.CatchType is null ||
                (handler.CatchType.FullName != typeof(object).FullName &&
                handler.CatchType.FullName != typeof(System.Exception).FullName))
            {
                return false;
            }

            var instructions = this.Method.Body.Instructions;
            int tryStart = instructions.IndexOf(handler.TryStart);
            int tryEnd = handler.TryEnd is null ? instructions.Count : instructions.IndexOf(handler.TryEnd);
            foreach (var other in this.Method.Body.ExceptionHandlers)
            {
                if (other != handler)
                {
                    int otherStart = instructions.IndexOf(other.TryStart);
                    int otherEnd = other.TryEnd is null ? instructions.Count : instructions.IndexOf(other.TryEnd);
                    if (otherStart <= tryStart && tryEnd <= otherEnd)
                    {
                        // Another try block encloses this handler: it is not the outermost one.
                        return false;
                    }
                }
            }

            return handler.HandlerEnd != null && ContainsBuilderSetException(handler.HandlerEnd, null);
        }

        /// <summary>
        /// Checks if the instructions from start up to (but excluding) end call the
        /// <c>SetException</c> method of an async method builder.
        /// </summary>
        private static bool ContainsBuilderSetException(Instruction start, Instruction end)
        {
            Instruction instruction = start;
            while (instruction != null && instruction != end)
            {
                if (instruction.Operand is MethodReference method)
                {
                    TypeReference type = method.DeclaringType;
                    if ((type.Namespace == typeof(Types.Runtime.CompilerServices.AsyncTaskMethodBuilder).Namespace ||
                        type.Namespace == NameCache.SystemCompilerNamespace) &&
                        ((type.Name == NameCache.AsyncTaskMethodBuilderName ||
                        type.Name.StartsWith("AsyncTaskMethodBuilder`")) ||
                        (type.Name == NameCache.AsyncValueTaskMethodBuilderName ||
                        type.Name.StartsWith("AsyncValueTaskMethodBuilder`"))) &&
                        (method.Name is nameof(SystemCompiler.AsyncTaskMethodBuilder.SetException) ||
                        method.Name is nameof(SystemCompiler.AsyncValueTaskMethodBuilder.SetException)))
                    {
                        return true;
                    }
                }

                instruction = instruction.Next;
            }

            return false;
        }
    }
}
