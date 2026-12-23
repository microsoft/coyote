// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#if NET
using System;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Microsoft.Coyote.Specifications;
using Xunit;
using Xunit.Abstractions;

namespace Microsoft.Coyote.BugFinding.Tests
{
    /// <summary>
    /// Tests AsTask on a value task backed by an IValueTaskSource (a channel): the task must be
    /// controlled, so that waiting on it is not mistaken for a deadlock.
    /// </summary>
    public class ValueTaskSourceAsTaskTests : BaseBugFindingTest
    {
        public ValueTaskSourceAsTaskTests(ITestOutputHelper output)
            : base(output)
        {
        }

        [Fact(Timeout = 10000)]
        public void TestWhenAnyOverChannelWaits()
        {
            this.Test(async () =>
            {
                var left = Channel.CreateUnbounded<int>();
                var right = Channel.CreateUnbounded<int>();
                Task writer = Task.Run(async () =>
                {
                    await Task.Yield();
                    left.Writer.TryWrite(1);
                    right.Writer.TryWrite(2);
                });

                // Waits on both channels at once, as a zip of two channels does.
                Task<bool> waitLeft = left.Reader.WaitToReadAsync().AsTask();
                Task<bool> waitRight = right.Reader.WaitToReadAsync().AsTask();
                Task<bool> first = await Task.WhenAny(waitLeft, waitRight);
                Specification.Assert(await first, "The first wait ended without an item.");
                Specification.Assert(await waitLeft && await waitRight, "A wait ended without an item.");
                await writer;
            },
            configuration: this.GetConfiguration().WithTestingIterations(1000));
        }

        [Fact(Timeout = 10000)]
        public void TestNonGenericAsTaskOverChannelWrite()
        {
            this.Test(async () =>
            {
                var channel = Channel.CreateBounded<int>(1);
                channel.Writer.TryWrite(1);

                // The channel is full: this write waits until the reader below makes room.
                Task write = channel.Writer.WriteAsync(2).AsTask();
                Task<int> reader = Task.Run(async () => await channel.Reader.ReadAsync());
                await write;
                int item = await reader;
                Specification.Assert(item is 1, "Read {0} instead of 1.", item);
            },
            configuration: this.GetConfiguration().WithTestingIterations(1000));
        }

        [Fact(Timeout = 10000)]
        public void TestRaceAfterWhenAnyOverChannelWaits()
        {
            this.TestWithError(async () =>
            {
                var left = Channel.CreateUnbounded<int>();
                var right = Channel.CreateUnbounded<int>();
                int value = 0;

                async Task Increment(Channel<int> channel)
                {
                    await Task.Yield();
                    int read = value;
                    channel.Writer.TryWrite(1);
                    await Task.Yield();
                    value = read + 1;
                }

                Task first = Task.Run(() => Increment(left));
                Task second = Task.Run(() => Increment(right));
                await Task.WhenAll(left.Reader.WaitToReadAsync().AsTask(), right.Reader.WaitToReadAsync().AsTask());
                await Task.WhenAll(first, second);
                Specification.Assert(value is 2, "Value is {0} instead of 2.", value);
            },
            configuration: this.GetConfiguration().WithTestingIterations(1000),
            expectedError: "Value is 1 instead of 2.",
            replay: true);
        }

        [Theory(Timeout = 10000)]
        [InlineData(ValueTaskSourceStatus.Faulted, true, TaskStatus.Faulted, false)]
        [InlineData(ValueTaskSourceStatus.Faulted, false, TaskStatus.Faulted, false)]
        [InlineData(ValueTaskSourceStatus.Canceled, true, TaskStatus.Canceled, false)]
        [InlineData(ValueTaskSourceStatus.Canceled, false, TaskStatus.Canceled, false)]
        [InlineData(ValueTaskSourceStatus.Faulted, true, TaskStatus.Faulted, true)]
        [InlineData(ValueTaskSourceStatus.Faulted, false, TaskStatus.Faulted, true)]
        [InlineData(ValueTaskSourceStatus.Canceled, true, TaskStatus.Canceled, true)]
        [InlineData(ValueTaskSourceStatus.Canceled, false, TaskStatus.Canceled, true)]
        public void TestAsTaskTakesItsStatusFromTheSource(ValueTaskSourceStatus status,
            bool throwsCanceledException, TaskStatus expected, bool isGeneric)
        {
            this.Test(async () =>
            {
                // As the BCL: the status the source reports decides whether the task is canceled
                // or faulted, not the type of the exception it throws.
                var source = new StatusSource();
                Task task = isGeneric ? source.GenericTask.AsTask() : source.Task.AsTask();
                Exception error = throwsCanceledException ?
                    new OperationCanceledException() : new InvalidOperationException();
                Task completer = Task.Run(async () =>
                {
                    await Task.Yield();
                    source.Complete(status, error);
                });

                await completer;
                Exception thrown = null;
                try
                {
                    await task;
                }
                catch (Exception ex)
                {
                    thrown = ex;
                }

                Specification.Assert(task.Status == expected, "The task is {0} instead of {1}.", task.Status, expected);
                if (status is ValueTaskSourceStatus.Canceled && !throwsCanceledException)
                {
                    // As the BCL: canceled with a canceled token.
                    Specification.Assert(thrown is OperationCanceledException oce && oce.CancellationToken.IsCancellationRequested,
                        "The task threw {0} instead of a cancellation with a canceled token.", thrown);
                }
                else
                {
                    // As the BCL: awaiting the task rethrows the exception of the source, even when
                    // the task is canceled.
                    Specification.Assert(ReferenceEquals(thrown, error), "The task threw {0} instead of {1}.", thrown, error);
                }
            },
            configuration: this.GetConfiguration().WithTestingIterations(100));
        }

        /// <summary>
        /// A source that reports the status it is given, whatever exception it throws.
        /// </summary>
        private sealed class StatusSource : IValueTaskSource, IValueTaskSource<int>
        {
            private ManualResetValueTaskSourceCore<int> core = new ManualResetValueTaskSourceCore<int>
            {
                RunContinuationsAsynchronously = true
            };

            private ValueTaskSourceStatus status;

            internal ValueTask Task => new ValueTask(this, this.core.Version);

            internal ValueTask<int> GenericTask => new ValueTask<int>(this, this.core.Version);

            internal void Complete(ValueTaskSourceStatus status, Exception error)
            {
                this.status = status;
                this.core.SetException(error);
            }

            public ValueTaskSourceStatus GetStatus(short token) =>
                this.core.GetStatus(token) is ValueTaskSourceStatus.Pending ? ValueTaskSourceStatus.Pending : this.status;

            public int GetResult(short token) => this.core.GetResult(token);

            void IValueTaskSource.GetResult(short token) => this.core.GetResult(token);

            public void OnCompleted(Action<object> continuation, object state, short token,
                ValueTaskSourceOnCompletedFlags flags) =>
                this.core.OnCompleted(continuation, state, token, flags);
        }
    }
}
#endif
