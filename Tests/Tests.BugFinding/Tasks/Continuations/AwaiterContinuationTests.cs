// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Coyote.Specifications;
using Xunit;
using Xunit.Abstractions;

namespace Microsoft.Coyote.BugFinding.Tests
{
    /// <summary>
    /// Tests continuations registered directly on an awaiter (rather than by an async method)
    /// that are still pending, or still running, when the test iteration ends. Lock access race
    /// checking makes their lock a scheduling point, where the end of the iteration finds them.
    /// </summary>
    public class AwaiterContinuationTests : BaseBugFindingTest
    {
        private readonly object SyncObject = new object();

        public AwaiterContinuationTests(ITestOutputHelper output)
            : base(output)
        {
        }

        private Task RunWithPendingContinuation(bool configureAwait)
        {
            Task task = Task.Run(async () =>
            {
                await Task.Yield();
                lock (this.SyncObject)
                {
                }
            });

            void Continuation()
            {
                lock (this.SyncObject)
                {
                }
            }

            if (configureAwait)
            {
                task.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(Continuation);
            }
            else
            {
                task.GetAwaiter().UnsafeOnCompleted(Continuation);
            }

            return task;
        }

        [Fact(Timeout = 5000)]
        public void TestPendingAwaiterContinuationAtIterationEnd()
        {
            this.Test(async () =>
            {
                await this.RunWithPendingContinuation(configureAwait: false);
            },
            configuration: this.GetConfiguration().WithLockAccessRaceCheckingEnabled(true).WithTestingIterations(100));
        }

        [Fact(Timeout = 5000)]
        public void TestPendingConfiguredAwaiterContinuationAtIterationEnd()
        {
            this.Test(async () =>
            {
                await this.RunWithPendingContinuation(configureAwait: true);
            },
            configuration: this.GetConfiguration().WithLockAccessRaceCheckingEnabled(true).WithTestingIterations(100));
        }

        private async Task WaitThenLockAsync(Task task, bool configureAwait, StrongBox<bool> resumed)
        {
            if (configureAwait)
            {
                await task.ConfigureAwait(false);
            }
            else
            {
                await task;
            }

            resumed.Value = true;
            lock (this.SyncObject)
            {
            }
        }

        /// <summary>
        /// Ends iterations, by bounding the scheduling steps, while an async method is suspended at an
        /// await, so its compiler-generated continuation is still pending, or already scheduled once the
        /// awaited task completed. The bound goes from 1 to 8 steps, because where the program stands at
        /// a given bound depends on the target framework. The test host must not crash, every iteration
        /// must run, and the continuation of an iteration that ended must not resume afterwards (where it
        /// would take a lock whose runtime state is gone).
        /// </summary>
        private void RunWithSuspendedAwait(bool configureAwait)
        {
            const uint IterationsPerBound = 50;
            for (uint steps = 1; steps <= 8; steps++)
            {
                uint iterations = 0;
                var suspended = new List<StrongBox<bool>>();
                StrongBox<bool> resumed = null;
                this.RunSystematicTest(async () =>
                {
                    resumed = new StrongBox<bool>(false);
                    Task task = Task.Run(async () =>
                    {
                        await Task.Yield();
                        lock (this.SyncObject)
                        {
                        }
                    });

                    Task waiter = this.WaitThenLockAsync(task, configureAwait, resumed);
                    await task;
                    await waiter;
                },
                configuration: this.GetConfiguration().WithLockAccessRaceCheckingEnabled(true)
                    .WithMaxSchedulingSteps(steps, steps).WithTestingIterations(IterationsPerBound),
                endIterationCallBack: _ =>
                {
                    iterations++;
                    if (!resumed.Value)
                    {
                        suspended.Add(resumed);
                    }
                });

                // Give a continuation that escaped its iteration time to run.
                Thread.Sleep(100);
                Assert.Equal(IterationsPerBound, iterations);
                Assert.False(suspended.Exists(box => box.Value),
                    $"An async method resumed after its iteration ended, with {steps} scheduling steps.");
                if (steps is 1)
                {
                    Assert.True(suspended.Count is (int)IterationsPerBound,
                        "The async method resumed within a single scheduling step.");
                }
            }
        }

        [Fact(Timeout = 30000)]
        public void TestSuspendedAwaitAtIterationEnd()
        {
            this.RunWithSuspendedAwait(configureAwait: false);
        }

        [Fact(Timeout = 30000)]
        public void TestSuspendedConfiguredAwaitAtIterationEnd()
        {
            this.RunWithSuspendedAwait(configureAwait: true);
        }

        [Fact(Timeout = 5000)]
        public void TestAssertionFailureWithPendingAwaiterContinuation()
        {
            this.TestWithError(async () =>
            {
                await this.RunWithPendingContinuation(configureAwait: true);
                Specification.Assert(false, "Reached test assertion.");
            },
            configuration: this.GetConfiguration().WithLockAccessRaceCheckingEnabled(true).WithTestingIterations(100),
            expectedError: "Reached test assertion.",
            replay: true);
        }
    }
}
