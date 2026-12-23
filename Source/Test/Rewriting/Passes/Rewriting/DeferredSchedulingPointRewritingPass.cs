// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Linq;
using Microsoft.Coyote.Logging;
using Microsoft.Coyote.Runtime;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Microsoft.Coyote.Rewriting
{
    /// <summary>
    /// Rewriting pass that resumes a deferred scheduling point on return from a call into code
    /// that is not rewritten.
    /// </summary>
    /// <remarks>
    /// Code that is not rewritten, such as a System.Threading.Channels channel, can post a callback
    /// to the controlled synchronization context while it holds a lock that Coyote does not see.
    /// The scheduling point of that callback is then deferred, and this pass takes it once the call
    /// has returned, so the interleavings between the callback and the code that runs after the
    /// call are still explored. Calls that return a task are already intercepted by
    /// <see cref="InterAssemblyInvocationRewritingPass"/>, which takes the deferred point too.
    /// </remarks>
    internal class DeferredSchedulingPointRewritingPass : RewritingPass
    {
        /// <summary>
        /// Types whose methods never post a callback, skipped to keep the rewritten code small.
        /// </summary>
        private static readonly HashSet<string> SkippedTypes = new HashSet<string>
        {
            "System.Object",
            "System.String",
            "System.Math",
            "System.MathF",
            "System.Array",
            "System.Convert",
            "System.BitConverter",
            "System.Span`1",
            "System.ReadOnlySpan`1",
            "System.MemoryExtensions",
            "System.Threading.Interlocked",
            "System.Threading.Volatile",
            "System.Runtime.CompilerServices.RuntimeHelpers",
        };

        /// <summary>
        /// The method that resumes a deferred scheduling point, imported in the current module.
        /// </summary>
        private MethodReference ResumeMethod;

        internal DeferredSchedulingPointRewritingPass(IEnumerable<AssemblyInfo> visitedAssemblies, LogWriter logWriter)
            : base(visitedAssemblies, logWriter)
        {
        }

        /// <inheritdoc/>
        protected internal override void VisitModule(ModuleDefinition module)
        {
            TypeDefinition providerType = module.ImportReference(typeof(SchedulingPoint)).Resolve();
            this.ResumeMethod = module.ImportReference(providerType.Methods.First(
                m => m.Name is nameof(SchedulingPoint.ResumeDeferred)));
            base.VisitModule(module);
        }

        /// <inheritdoc/>
        protected override Instruction VisitInstruction(Instruction instruction)
        {
            if (this.Method is null || instruction.Next is null ||
                !(instruction.OpCode == OpCodes.Call || instruction.OpCode == OpCodes.Callvirt) ||
                !(instruction.Operand is MethodReference methodReference) ||
                (instruction.Previous != null && instruction.Previous.OpCode == OpCodes.Tail))
            {
                return instruction;
            }

            try
            {
                if (this.IsEligible(methodReference))
                {
                    this.LogWriter.LogDebug("............. [+] resume deferred scheduling point after invoking '{0}'",
                        methodReference.FullName);
                    this.Processor.InsertAfter(instruction, Instruction.Create(OpCodes.Call, this.ResumeMethod));
                    this.IsMethodBodyModified = true;
                }
            }
            catch (AssemblyResolutionException)
            {
                // Skip this instruction, we are only interested in methods that can be resolved.
            }

            return instruction;
        }

        /// <summary>
        /// Checks if the specified method is in code that is not rewritten and may post a callback.
        /// </summary>
        private bool IsEligible(MethodReference method)
        {
            TypeReference declaringType = method.DeclaringType;
            if (!this.IsForeignType(declaringType) || method.Name.StartsWith("get_"))
            {
                return false;
            }

            TypeDefinition resolvedType = declaringType.Resolve();
            if (resolvedType is null || resolvedType.IsPrimitive || resolvedType.IsEnum ||
                SkippedTypes.Contains(resolvedType.FullName) || IsDelegateType(resolvedType))
            {
                return false;
            }

            // Calls that return a task are intercepted by the inter-assembly invocation pass.
            TypeDefinition returnType = method.ReturnType.Resolve();
            return !(returnType != null && returnType.Namespace is "System.Threading.Tasks" &&
                (returnType.Name is "Task" || returnType.Name is "Task`1" ||
                returnType.Name is "ValueTask" || returnType.Name is "ValueTask`1"));
        }

        /// <summary>
        /// Checks if the specified type is a delegate type: invoking a delegate runs rewritten
        /// code, or code whose own calls are checked.
        /// </summary>
        private static bool IsDelegateType(TypeDefinition type) =>
            type.BaseType?.FullName is "System.MulticastDelegate" || type.FullName is "System.Delegate";
    }
}
