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
    }
}
#endif
