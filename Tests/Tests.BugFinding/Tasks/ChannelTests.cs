// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#if NET
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Coyote.Specifications;
using Xunit;
using Xunit.Abstractions;

namespace Microsoft.Coyote.BugFinding.Tests
{
    /// <summary>
    /// Tests System.Threading.Channels, which Coyote does not rewrite: a channel completes a
    /// waiting reader or writer while it holds its own lock, by posting the continuation to the
    /// controlled synchronization context.
    /// </summary>
    public class ChannelTests : BaseBugFindingTest
    {
        public ChannelTests(ITestOutputHelper output)
            : base(output)
        {
        }

        [Fact(Timeout = 10000)]
        public void TestBoundedChannelWithConcurrentWriter()
        {
            this.Test(async () =>
            {
                var channel = Channel.CreateBounded<int>(1);
                Task writer = Task.Run(async () =>
                {
                    await channel.Writer.WriteAsync(1);
                    await channel.Writer.WriteAsync(2);
                    await channel.Writer.WriteAsync(3);
                });

                int first = await channel.Reader.ReadAsync();
                int second = await channel.Reader.ReadAsync();
                int third = await channel.Reader.ReadAsync();
                await writer;
                Specification.Assert(first is 1 && second is 2 && third is 3, "Items out of order.");
            },
            configuration: this.GetConfiguration().WithTestingIterations(1000));
        }

        [Fact(Timeout = 10000)]
        public void TestUnboundedChannelWithConcurrentReader()
        {
            this.Test(async () =>
            {
                var channel = Channel.CreateUnbounded<int>();
                Task<int> reader = Task.Run(async () =>
                {
                    int first = await channel.Reader.ReadAsync();
                    int second = await channel.Reader.ReadAsync();
                    return first + second;
                });

                await channel.Writer.WriteAsync(1);
                await Task.Yield();
                await channel.Writer.WriteAsync(2);
                int total = await reader;
                Specification.Assert(total is 3, "Sum is {0} instead of 3.", total);
            },
            configuration: this.GetConfiguration().WithTestingIterations(1000));
        }

        [Fact(Timeout = 10000)]
        public void TestRaceBetweenChannelConsumers()
        {
            this.TestWithError(async () =>
            {
                var channel = Channel.CreateBounded<int>(1);
                int value = 0;

                async Task Consume()
                {
                    await channel.Reader.ReadAsync();

                    // Read, wait for the next item, then write: a lost update.
                    int read = value;
                    await Task.Yield();
                    value = read + 1;
                }

                Task first = Task.Run(Consume);
                Task second = Task.Run(Consume);
                await channel.Writer.WriteAsync(1);
                await channel.Writer.WriteAsync(2);
                await Task.WhenAll(first, second);
                Specification.Assert(value is 2, "Value is {0} instead of 2.", value);
            },
            configuration: this.GetConfiguration().WithTestingIterations(1000),
            expectedError: "Value is 1 instead of 2.",
            replay: true);
        }

        [Fact(Timeout = 10000)]
        public void TestRaceBetweenPostedContinuationAndNextStatement()
        {
            this.TestWithError(async () =>
            {
                var source = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                int state = 0;
                Task task = Task.Run(async () =>
                {
                    await source.Task;
                    Specification.Assert(state is 1, "The continuation ran before the next statement.");
                });

                // Posts the continuation: the scheduling point it defers is taken on return.
                source.SetResult(true);
                state = 1;
                await task;
            },
            configuration: this.GetConfiguration().WithTestingIterations(1000),
            expectedError: "The continuation ran before the next statement.",
            replay: true);
        }

        [Fact(Timeout = 10000)]
        public void TestRaceBetweenChannelReaderAndWriterAfterWrite()
        {
            this.TestWithError(async () =>
            {
                var channel = Channel.CreateUnbounded<int>();
                int state = 0;
                Task reader = Task.Run(async () =>
                {
                    await channel.Reader.ReadAsync();
                    Specification.Assert(state is 1, "The reader ran before the writer's next statement.");
                });

                // Completes the waiting reader under the channel's lock, by posting its continuation.
                await channel.Writer.WriteAsync(1);
                state = 1;
                await reader;
            },
            configuration: this.GetConfiguration().WithTestingIterations(1000),
            expectedError: "The reader ran before the writer's next statement.",
            replay: true);
        }

        [Fact(Timeout = 10000)]
        public void TestRaceBetweenChannelReaderAndWriterAfterTryWrite()
        {
            this.TestWithError(async () =>
            {
                var channel = Channel.CreateBounded<int>(1);
                int state = 0;
                Task reader = Task.Run(async () =>
                {
                    await channel.Reader.ReadAsync();
                    Specification.Assert(state is 1, "The reader ran before the writer's next statement.");
                });

                // A call that returns no task: the deferred scheduling point is taken on its return.
                while (!channel.Writer.TryWrite(1))
                {
                    await Task.Yield();
                }

                state = 1;
                await reader;
            },
            configuration: this.GetConfiguration().WithTestingIterations(1000),
            expectedError: "The reader ran before the writer's next statement.",
            replay: true);
        }
    }
}
#endif
