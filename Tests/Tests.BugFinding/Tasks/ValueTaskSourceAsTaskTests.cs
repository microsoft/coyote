// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Threading.Channels;
using System.Threading.Tasks;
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
    }
}
