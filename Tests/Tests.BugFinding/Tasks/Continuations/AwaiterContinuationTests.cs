// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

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
