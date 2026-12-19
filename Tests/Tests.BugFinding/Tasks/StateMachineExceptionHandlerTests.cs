// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.Coyote.Specifications;
using Xunit;
using Xunit.Abstractions;

namespace Microsoft.Coyote.BugFinding.Tests
{
    /// <summary>
    /// Tests async state machines whose outermost exception handler does not call
    /// <c>SetException</c> itself, as F# compiles <c>task { }</c>: the handler stores the
    /// exception in a local, and the code after the handler passes it to the builder.
    /// </summary>
    public class StateMachineExceptionHandlerTests : BaseBugFindingTest
    {
        public StateMachineExceptionHandlerTests(ITestOutputHelper output)
            : base(output)
        {
        }

        /// <summary>
        /// An async state machine laid out like the one F# generates for <c>task { }</c>: it
        /// awaits a task, then runs a body.
        /// </summary>
        private struct DeferredSetExceptionStateMachine : IAsyncStateMachine
        {
            internal AsyncTaskMethodBuilder Builder;
            internal Task Awaited;
            internal Action Body;
            private int State;
            private TaskAwaiter Awaiter;

            public void MoveNext()
            {
                Exception error = null;
                try
                {
                    if (this.State is 0)
                    {
                        this.Awaiter = this.Awaited.GetAwaiter();
                        if (!this.Awaiter.IsCompleted)
                        {
                            this.State = 1;
                            this.Builder.AwaitUnsafeOnCompleted(ref this.Awaiter, ref this);
                            return;
                        }
                    }

                    this.Awaiter.GetResult();
                    this.Body();
                    this.Builder.SetResult();
                }
                catch (Exception ex)
                {
                    error = ex;
                }

                if (error != null)
                {
                    this.Builder.SetException(error);
                }
            }

            public void SetStateMachine(IAsyncStateMachine stateMachine) =>
                this.Builder.SetStateMachine(stateMachine);
        }

        /// <summary>
        /// Runs body in a <see cref="DeferredSetExceptionStateMachine"/> once awaited completes.
        /// </summary>
        private static Task RunAfter(Task awaited, Action body)
        {
            var stateMachine = new DeferredSetExceptionStateMachine
            {
                Builder = AsyncTaskMethodBuilder.Create(),
                Awaited = awaited,
                Body = body
            };

            stateMachine.Builder.Start(ref stateMachine);
            return stateMachine.Builder.Task;
        }

        /// <summary>
        /// A task that completes on another controlled operation, so the continuation of the
        /// state machine runs inline on that operation when it completes.
        /// </summary>
        private static Task CompleteLater() => Task.Run(async () => await Task.Yield());

        [Fact(Timeout = 5000)]
        public void TestDeferredSetExceptionStateMachine()
        {
            this.Test(async () =>
            {
                int value = 0;
                await RunAfter(CompleteLater(), () => value = 1);
                Specification.Assert(value is 1, "Value is {0} instead of 1.", value);
            },
            configuration: this.GetConfiguration().WithTestingIterations(10));
        }

        [Fact(Timeout = 5000)]
        public void TestAssertionFailureInDeferredSetExceptionStateMachine()
        {
            this.TestWithError(async () =>
            {
                await RunAfter(CompleteLater(), () => Specification.Assert(false, "Reached test assertion."));
            },
            configuration: this.GetConfiguration().WithTestingIterations(10),
            expectedError: "Reached test assertion.",
            replay: true);
        }

        [Fact(Timeout = 5000)]
        public void TestRaceInDeferredSetExceptionStateMachines()
        {
            this.TestWithError(async () =>
            {
                int value = 0;
                Task Increment()
                {
                    // Read before the state machine awaits, write after: a lost update.
                    int read = value;
                    return RunAfter(CompleteLater(), () => value = read + 1);
                }

                Task first = Task.Run(Increment);
                Task second = Task.Run(Increment);

                // The assertion runs inside such a state machine too, so reporting the race
                // goes through its exception handler.
                await RunAfter(Task.WhenAll(first, second),
                    () => Specification.Assert(value is 2, "Value is {0} instead of 2.", value));
            },
            configuration: this.GetConfiguration().WithTestingIterations(100),
            expectedError: "Value is 1 instead of 2.",
            replay: true);
        }
    }
}
