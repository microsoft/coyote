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

        private static string GetDelayParamName(Func<Task> delay)
        {
            try
            {
                delay();
                return null;
            }
            catch (ArgumentOutOfRangeException ex)
            {
                return ex.ParamName;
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
        public void TestInvalidDelayWithCanceledTokenThrows()
        {
            this.Test(() =>
            {
                using var cts = new CancellationTokenSource();
                cts.Cancel();

                // As Task.Delay, which validates the delay before it checks its token.
                Specification.Assert(GetDelayParamName(() => Task.Delay(-2, cts.Token)) is "millisecondsDelay",
                    "An invalid delay in milliseconds was not rejected.");
                Specification.Assert(GetDelayParamName(() => Task.Delay(TimeSpan.FromMilliseconds(-2), cts.Token)) is "delay",
                    "An invalid delay was not rejected.");
            },
            configuration: this.GetConfiguration().WithTestingIterations(10));
        }

        [Fact(Timeout = 10000)]
        public void TestSubMillisecondDelayCompletesAtOnce()
        {
            this.Test(() =>
            {
                // As Task.Delay, which takes the delay in whole milliseconds.
                Task delay = Task.Delay(TimeSpan.FromTicks(5000));
                Specification.Assert(delay.IsCompleted, "A delay of less than one millisecond is pending.");
            },
            configuration: this.GetConfiguration().WithTestingIterations(10));
        }

        [Fact(Timeout = 10000)]
        public void TestNegativeSubMillisecondDelayIsInfinite()
        {
            this.Test(async () =>
            {
                // As Task.Delay, which truncates the delay to -1 millisecond, the infinite timeout.
                using var cts = new CancellationTokenSource();
                Task delay = Task.Delay(TimeSpan.FromTicks(-15000), cts.Token);
                Task work = Task.Run(async () =>
                {
                    await Task.Yield();
                    await Task.Delay(1);
                });

                await work;
                Specification.Assert(!delay.IsCompleted, "The infinite delay ended without being canceled.");
                cts.Cancel();
                bool canceled = await IsCanceledAsync(delay);
                Specification.Assert(canceled, "The infinite delay was not canceled.");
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
        public void TestDelayWithCancelableTokenThatIsNeverCanceled()
        {
            this.Test(async () =>
            {
                using var cts = new CancellationTokenSource();
                bool canceled = await IsCanceledAsync(Task.Delay(10, cts.Token));
                Specification.Assert(!canceled, "The delay was canceled, but nobody canceled it.");
            },
            configuration: this.GetConfiguration().WithTestingIterations(100));
        }

        [Fact(Timeout = 10000)]
        public void TestDelayIsCompletedAsSoonAsItsTokenIsCanceled()
        {
            this.Test(async () =>
            {
                using var cts = new CancellationTokenSource();
                Task delay = Task.Delay(10, cts.Token);
                Task work = Task.Run(async () => await Task.Yield());
                await work;
                cts.Cancel();

                // As with a real delay: once Cancel returns, the delay has either fired or is canceled.
                Specification.Assert(delay.IsCompleted, "The delay is still pending after its token was canceled.");
                await IsCanceledAsync(delay);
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
