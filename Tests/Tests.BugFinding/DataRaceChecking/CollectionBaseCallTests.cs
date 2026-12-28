// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

#pragma warning disable SYSLIB0050 // Formatter-based serialization types are obsolete.
#pragma warning disable SYSLIB0051 // Formatter-based serialization members are obsolete.
#pragma warning disable CS0672 // Member overrides obsolete member.
namespace Microsoft.Coyote.BugFinding.Tests.DataRaceChecking
{
    /// <summary>
    /// Tests that overrides forwarding to the base serialization methods of a dictionary or hash set do not
    /// re-enter themselves, while ordinary calls are still checked for data races.
    /// </summary>
    public class CollectionBaseCallTests : BaseBugFindingTest
    {
        public CollectionBaseCallTests(ITestOutputHelper output)
            : base(output)
        {
        }

        [Fact(Timeout = 10000)]
        public void TestDictionaryGetObjectDataBaseCall()
        {
            this.Test(() =>
            {
                var forwarding = new ForwardingDictionary();
                Dictionary<int, int> dictionary = forwarding;
                dictionary.GetObjectData(CreateInfo(typeof(Dictionary<int, int>)), default);
                Assert.Equal(1, forwarding.GetObjectDataCalls);
            },
            configuration: this.GetConfiguration().WithTestingIterations(10));
        }

        [Fact(Timeout = 10000)]
        public void TestDictionaryOnDeserializationBaseCall()
        {
            this.Test(() =>
            {
                var forwarding = new ForwardingDictionary();
                Dictionary<int, int> dictionary = forwarding;
                dictionary.OnDeserialization(null);
                Assert.Equal(1, forwarding.OnDeserializationCalls);
            },
            configuration: this.GetConfiguration().WithTestingIterations(10));
        }

        [Fact(Timeout = 10000)]
        public void TestHashSetGetObjectDataBaseCall()
        {
            this.Test(() =>
            {
                var forwarding = new ForwardingHashSet();
                HashSet<int> set = forwarding;
                set.GetObjectData(CreateInfo(typeof(HashSet<int>)), default);
                Assert.Equal(1, forwarding.GetObjectDataCalls);
            },
            configuration: this.GetConfiguration().WithTestingIterations(10));
        }

        [Fact(Timeout = 10000)]
        public void TestHashSetOnDeserializationBaseCall()
        {
            this.Test(() =>
            {
                var forwarding = new ForwardingHashSet();
                HashSet<int> set = forwarding;
                set.OnDeserialization(null);
                Assert.Equal(1, forwarding.OnDeserializationCalls);
            },
            configuration: this.GetConfiguration().WithTestingIterations(10));
        }

        [Fact(Timeout = 10000)]
        public void TestDictionarySerializationCallsAreChecked()
        {
            this.TestWithError(async () =>
            {
                var dictionary = new Dictionary<int, int>();
                Task t1 = Task.Run(() => dictionary.GetObjectData(CreateInfo(typeof(Dictionary<int, int>)), default));
                Task t2 = Task.Run(() => dictionary.OnDeserialization(null));
                await Task.WhenAll(t1, t2);
            },
            configuration: this.GetConfiguration().WithTestingIterations(100),
            expectedError: $"Found write/write data race on '{typeof(Dictionary<int, int>)}'.",
            replay: true);
        }

        [Fact(Timeout = 10000)]
        public void TestHashSetGetObjectDataIsChecked()
        {
            this.TestWithError(async () =>
            {
                var set = new HashSet<int>();
                Task t1 = Task.Run(() => set.GetObjectData(CreateInfo(typeof(HashSet<int>)), default));
                Task t2 = Task.Run(() => set.Add(1));
                await Task.WhenAll(t1, t2);
            },
            configuration: this.GetConfiguration().WithTestingIterations(100),
            expectedError: $"Found read/write data race on '{typeof(HashSet<int>)}'.",
            replay: true);
        }

        [Fact(Timeout = 10000)]
        public void TestHashSetOnDeserializationIsChecked()
        {
            this.TestWithError(async () =>
            {
                var set = new HashSet<int>();
                Task t1 = Task.Run(() => set.OnDeserialization(null));
                Task t2 = Task.Run(() => set.Add(1));
                await Task.WhenAll(t1, t2);
            },
            configuration: this.GetConfiguration().WithTestingIterations(100),
            expectedError: $"Found read/write data race on '{typeof(HashSet<int>)}'.",
            replay: true);
        }

        private static SerializationInfo CreateInfo(System.Type type) =>
            new SerializationInfo(type, new FormatterConverter());

        private sealed class ForwardingDictionary : Dictionary<int, int>
        {
            internal int GetObjectDataCalls { get; private set; }

            internal int OnDeserializationCalls { get; private set; }

            public override void GetObjectData(SerializationInfo info, StreamingContext context)
            {
                this.GetObjectDataCalls++;
                base.GetObjectData(info, context);
            }

            public override void OnDeserialization(object sender)
            {
                this.OnDeserializationCalls++;
                base.OnDeserialization(sender);
            }
        }

        private sealed class ForwardingHashSet : HashSet<int>
        {
            internal int GetObjectDataCalls { get; private set; }

            internal int OnDeserializationCalls { get; private set; }

            public override void GetObjectData(SerializationInfo info, StreamingContext context)
            {
                this.GetObjectDataCalls++;
                base.GetObjectData(info, context);
            }

            public override void OnDeserialization(object sender)
            {
                this.OnDeserializationCalls++;
                base.OnDeserialization(sender);
            }
        }
    }
}
#pragma warning restore CS0672 // Member overrides obsolete member.
#pragma warning restore SYSLIB0051 // Formatter-based serialization members are obsolete.
#pragma warning restore SYSLIB0050 // Formatter-based serialization types are obsolete.
