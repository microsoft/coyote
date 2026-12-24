// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace Microsoft.Coyote.BugFinding.Tests
{
    /// <summary>
    /// Tests that overrides forwarding to the base WaitHandle methods do not re-enter themselves, and that an
    /// ordinary wait is still controlled.
    /// </summary>
    public class WaitHandleBaseCallTests : BaseBugFindingTest
    {
        public WaitHandleBaseCallTests(ITestOutputHelper output)
            : base(output)
        {
        }

        [Fact(Timeout = 10000)]
        public void TestWaitOneBaseCall() => this.TestWaitOne(0, handle => new Func<bool>(handle.WaitOne)());

        [Fact(Timeout = 10000)]
        public void TestWaitOneMillisecondsBaseCall() =>
            this.TestWaitOne(1, handle => new Func<int, bool>(handle.WaitOne)(0));

        [Fact(Timeout = 10000)]
        public void TestWaitOneTimeSpanBaseCall() =>
            this.TestWaitOne(2, handle => new Func<TimeSpan, bool>(handle.WaitOne)(TimeSpan.Zero));

        [Fact(Timeout = 10000)]
        public void TestWaitOneMillisecondsContextBaseCall() =>
            this.TestWaitOne(3, handle => new Func<int, bool, bool>(handle.WaitOne)(0, false));

        [Fact(Timeout = 10000)]
        public void TestWaitOneTimeSpanContextBaseCall() =>
            this.TestWaitOne(4, handle => new Func<TimeSpan, bool, bool>(handle.WaitOne)(TimeSpan.Zero, false));

        [Fact(Timeout = 10000)]
        public void TestCloseBaseCall()
        {
            this.Test(async () =>
            {
                var handle = new ForwardingEvent();
                WaitHandle waitHandle = handle;
                waitHandle.Close();
                Assert.Equal(1, handle.CloseCalls);
                await WaitForSetterAsync();
            },
            configuration: this.GetConfiguration().WithTestingIterations(10));
        }

        /// <summary>
        /// Waits on a signaled forwarding handle through a delegate, which selects the override. On this handle,
        /// rewritten direct calls would all fall back to WaitOne(int, bool).
        /// </summary>
        private void TestWaitOne(int overload, Func<WaitHandle, bool> wait)
        {
            this.Test(async () =>
            {
                using var handle = new ForwardingEvent();
                Assert.True(wait(handle), $"WaitOne overload {overload} returned false.");
                Assert.All(handle.WaitCalls, calls => Assert.InRange(calls, 0, 1));
                Assert.Equal(1, handle.WaitCalls[overload]);
                await WaitForSetterAsync();
            },
            configuration: this.GetConfiguration().WithTestingIterations(10));
        }

        /// <summary>
        /// An ordinary wait beside the base call, on an event that another task sets.
        /// </summary>
        private static async Task WaitForSetterAsync()
        {
            using var signal = new ManualResetEvent(false);
            Task setter = Task.Run(() => signal.Set());
            Assert.True(signal.WaitOne());
            await setter;
        }

        private sealed class ForwardingEvent : EventWaitHandle
        {
            internal ForwardingEvent()
                : base(true, EventResetMode.ManualReset)
            {
            }

            internal int[] WaitCalls { get; } = new int[5];

            internal int CloseCalls { get; private set; }

            public override bool WaitOne()
            {
                this.WaitCalls[0]++;
                return base.WaitOne();
            }

            public override bool WaitOne(int millisecondsTimeout)
            {
                this.WaitCalls[1]++;
                return base.WaitOne(millisecondsTimeout);
            }

            public override bool WaitOne(TimeSpan timeout)
            {
                this.WaitCalls[2]++;
                return base.WaitOne(timeout);
            }

            public override bool WaitOne(int millisecondsTimeout, bool exitContext)
            {
                this.WaitCalls[3]++;
                return base.WaitOne(millisecondsTimeout, exitContext);
            }

            public override bool WaitOne(TimeSpan timeout, bool exitContext)
            {
                this.WaitCalls[4]++;
                return base.WaitOne(timeout, exitContext);
            }

            public override void Close()
            {
                this.CloseCalls++;
                base.Close();
            }
        }
    }
}
