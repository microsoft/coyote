// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Coyote.Specifications;
using Xunit;
using Xunit.Abstractions;

namespace Microsoft.Coyote.BugFinding.Tests
{
    /// <summary>
    /// Tests that a controlled Task.Delay ends canceled when its token is canceled, as in a real run.
    /// </summary>
    public class TaskDelayCancellationTests : BaseBugFindingTest
    {
        public TaskDelayCancellationTests(ITestOutputHelper output)
            : base(output)
        {
        }

        private static async Task<bool> IsCanceledAsync(Task delay)
        {
            try
            {
                await delay;
                return false;
            }
            catch (OperationCanceledException)
            {
                return true;
            }
        }

        [Fact(Timeout = 10000)]
        public void TestDelayWithCanceledToken()
        {
            this.Test(async () =>
            {
                using var cts = new CancellationTokenSource();
                cts.Cancel();
                bool canceled = await IsCanceledAsync(Task.Delay(10, cts.Token));
                Specification.Assert(canceled, "The delay was not canceled.");
            },
            configuration: this.GetConfiguration().WithTestingIterations(100));
        }

        [Fact(Timeout = 10000)]
        public void TestZeroDelayWithCanceledToken()
        {
            this.Test(async () =>
            {
                using var cts = new CancellationTokenSource();
                cts.Cancel();
                bool canceled = await IsCanceledAsync(Task.Delay(0, cts.Token));
                Specification.Assert(canceled, "The delay was not canceled.");
            },
            configuration: this.GetConfiguration().WithTestingIterations(100));
        }

        [Fact(Timeout = 10000)]
        public void TestInfiniteDelayCanceledByAnotherTask()
        {
            this.Test(async () =>
            {
                using var cts = new CancellationTokenSource();
                Task delay = Task.Delay(Timeout.Infinite, cts.Token);
                Task canceller = Task.Run(async () =>
                {
                    await Task.Delay(1);
                    cts.Cancel();
                });

                bool canceled = await IsCanceledAsync(delay);
                await canceller;
                Specification.Assert(canceled, "The infinite delay ended without being canceled.");
            },
            configuration: this.GetConfiguration().WithTestingIterations(100));
        }

        [Fact(Timeout = 10000)]
        public void TestDelayCanceledBeforeItFires()
        {
            this.Test(async () =>
            {
                using var cts = new CancellationTokenSource();
                bool cancelRequested = false;
                Task delay = Task.Delay(10, cts.Token);
                Task canceller = Task.Run(() =>
                {
                    cts.Cancel();
                    cancelRequested = true;
                });

                bool canceled = await IsCanceledAsync(delay);
                await canceller;

                // Either the delay fired first, or it was canceled: never canceled without a cancel.
                Specification.Assert(!canceled || cancelRequested, "The delay was canceled, but nobody canceled it.");
            },
            configuration: this.GetConfiguration().WithTestingIterations(100));
        }

        [Fact(Timeout = 10000)]
        public void TestDelayCanBeCanceledBeforeItFires()
        {
            this.TestWithError(async () =>
            {
                using var cts = new CancellationTokenSource();
                Task delay = Task.Delay(10, cts.Token);
                Task canceller = Task.Run(() => cts.Cancel());
                bool canceled = await IsCanceledAsync(delay);
                await canceller;
                Specification.Assert(!canceled, "The delay was canceled.");
            },
            configuration: this.GetConfiguration().WithTestingIterations(100),
            expectedError: "The delay was canceled.",
            replay: true);
        }

        [Fact(Timeout = 10000)]
        public void TestWhenAnyWorkAndDelayThenCancelDelay()
        {
            this.Test(async () =>
            {
                using var timer = new CancellationTokenSource();
                Task delay = Task.Delay(30, timer.Token);
                Task work = Task.Run(async () => await Task.Yield());
                Task first = await Task.WhenAny(work, delay);
                if (first == work)
                {
                    timer.Cancel();
                }

                await work;
            },
            configuration: this.GetConfiguration().WithTestingIterations(100));
        }

        [Fact(Timeout = 10000)]
        public void TestWhenAnyCompletedWorkAndDelay()
        {
            this.Test(async () =>
            {
                using var timer = new CancellationTokenSource();
                Task delay = Task.Delay(30, timer.Token);
                Task first = await Task.WhenAny(Task.CompletedTask, delay);
                timer.Cancel();
            },
            configuration: this.GetConfiguration().WithTestingIterations(100));
        }
    }
}
